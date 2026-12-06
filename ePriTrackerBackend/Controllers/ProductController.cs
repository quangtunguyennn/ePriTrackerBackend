using System.Security.Claims;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Services.Suggestions;
using ePriTrackerBackend.Services.YouTube;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ePriTrackerBackend.Extensions;

namespace ePriTrackerBackend.Controllers
{
    [Route("api/[controller]")] // Route: /api/Product
    [ApiController]
    public class ProductController : ControllerBase
    {
        private readonly IProductTrackingService _tracking;
        private readonly ISuggestionService _suggestions;
        private readonly IYouTubeService _youTubeService;
        private readonly TrackRequestQueue _trackQueue;

        public const string QueuedMessage = "We're getting this product from the store. It will appear in your list shortly – you'll get a notification.";
        public const string TooManyPendingMessage = "You already have many products being added. Please wait for them to finish.";

        public ProductController(
            IProductTrackingService tracking,
            ISuggestionService suggestions,
            IYouTubeService youTubeService,
            TrackRequestQueue trackQueue)
        {
            _tracking = tracking;
            _suggestions = suggestions;
            _youTubeService = youTubeService;
            _trackQueue = trackQueue;
        }
        // Request body for adding a product
        public class AddProductRequest
        {
            public string ProductLink { get; set; }
            public decimal? TargetPrice { get; set; }
        }

        // Add a product to the user's tracking list.
        // Product already in the database → added now, 200. New link (or product flagged as removed) → the platform must be read first:
        // queued, 202 { message, status: "queued" }, and a bell notification follows when it is added or fails.
        [HttpPost("/api/product/add")]
        [EnableRateLimiting(TrackRateLimit.PolicyName)] // 10 a minute per user
        [Authorize(Roles = "User")]
        public async Task<IActionResult> AddProduct([FromBody] AddProductRequest request)
        {
            try
            {
                var userEmail = User?.Identity?.Name;
                if (string.IsNullOrEmpty(userEmail)) return Unauthorized();

                var check = await _tracking.CheckAddProductAsync(request?.ProductLink); // invalid link → error at once, as before
                if (!check.NeedsFetch)
                {
                    await _tracking.AddProductAsync(request.ProductLink, userEmail, request.TargetPrice);
                    return Ok(new { message = "Product added to your tracking list!" });
                }

                if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
                var queued = _trackQueue.TryEnqueue(new TrackRequest(userId, userEmail, request.ProductLink, check.NormalizedLink, request.TargetPrice));
                if (queued == TrackEnqueueResult.TooManyPending)
                    return StatusCode(StatusCodes.Status429TooManyRequests, new { message = TooManyPendingMessage });

                return Accepted(new { message = QueuedMessage, status = "queued" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        // Endpoint: GET /api/product/all?search=...
        [HttpGet("/api/product/all")]
        [Authorize(Roles = "User")]
        public async Task<IActionResult> GetAll([FromQuery] string search = null)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();

            var products = await _tracking.GetTrackedProductsAsync(userEmail, search);
            return Ok(products);
        }

        [HttpGet("/api/product/all/paged")]
        [Authorize(Roles = "User")]
        [ProducesResponseType(typeof(PagedTrackedProductsResponse), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetAllPaged(
            [FromQuery] string search = null,
            [FromQuery] string store = "all",
            [FromQuery] string priceStatus = "all",
            [FromQuery] string availability = "all",
            [FromQuery] string sort = "default",
            [FromQuery] string page = "1",
            [FromQuery] string pageSize = "20")
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();
            if (!PaginationQuery.TryParse(page, pageSize, out var pageNumber, out var size, out var message))
                return BadRequest(new { message });
            if (!IsOneOf(store, "all", "Tiki", "CellphoneS", "HACOM", "GearVN"))
                return BadRequest(new { message = "store must be all, Tiki, CellphoneS, HACOM, or GearVN." });
            if (!IsOneOf(priceStatus, "all", "target-reached", "below-initial", "above-initial", "target-set", "target-unset"))
                return BadRequest(new { message = "priceStatus is not supported." });
            if (!IsOneOf(availability, "all", "in-stock", "out-of-stock", "delisted"))
                return BadRequest(new { message = "availability is not supported." });
            if (!IsOneOf(sort, "default", "price-asc", "price-desc", "updated", "biggest-drop"))
                return BadRequest(new { message = "sort is not supported." });

            var products = await _tracking.GetTrackedProductsPageAsync(
                userEmail, search, store, priceStatus, availability, sort, pageNumber, size);
            return Ok(products);
        }

        // Endpoint: GET /product?id=...
        [HttpGet("/product")]
        [Authorize(Roles = "User, Admin")]
        public async Task<ActionResult<TrackedProductDTO>> GetById([FromQuery] Guid id)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();
            if (!await CanAccessAsync(id, userEmail)) return ProductNotFound();

            // Include the initial price of the CURRENT viewer (Item table)
            var product = await _tracking.GetTrackedProductAsync(id, userEmail);

            if (product == null) return NotFound(new { message = "Product not found." });

            return product;
        }

        // Endpoint: GET /api/product/suggestion/{productId}
        [Authorize(Roles = "User")]
        [HttpGet("/api/product/suggestion/{productId}")]
        public async Task<IActionResult> GetAllBetterProducts(Guid productId)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();
            if (!await CanAccessAsync(productId, userEmail)) return ProductNotFound();
            try
            {
                var result = await _suggestions.GetSuggestionsAsync(productId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        // Endpoint: DELETE /api/product/delete?id=...
        [Authorize(Roles = "User")]
        [HttpDelete("/api/product/delete")]
        public async Task<IActionResult> DeleteProduct([FromQuery] Guid id)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();

            try
            {
                bool isDeleted = await _tracking.UntrackProductAsync(id, userEmail);

                if (!isDeleted)
                {
                    return BadRequest("delete error");
                }

                return Ok(new { message = "Delete successfully" });
            }
            catch (Exception ex)
            {
                // Business errors (e.g. "product does not exist")
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        [Authorize(Roles = "User")]
        [HttpGet("/api/product/refresh-suggestions")]
        public async Task<IActionResult> RefreshSuggestions(Guid productId)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();
            if (!await CanAccessAsync(productId, userEmail)) return ProductNotFound();

            var suggestions = await _suggestions.RefreshSuggestionsAsync(productId);
            return Ok(suggestions);
        }

        // Endpoint: GET /api/product/{productId}/reviews
        [Authorize(Roles = "User, Admin")]
        [HttpGet("/api/product/{productId}/reviews")]
      
        public async Task<IActionResult> GetProductReviews(Guid productId)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();

            if (!await CanAccessAsync(productId, userEmail)) return ProductNotFound();

            try
            {
                var product = await _tracking.GetProductAsync(productId);
                if (product == null) return ProductNotFound();

                // Exactly 3 review videos
                var videos = await _youTubeService.GetReviewVideosAsync(product.ProductName, 3);

                return Ok(videos);
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        // Return 404 (not 403) so we do not reveal whether the product exists
        private Task<bool> CanAccessAsync(Guid productId, string userEmail)
            => _tracking.CanAccessProductAsync(productId, userEmail, User.IsInRole("Admin"));

        private NotFoundObjectResult ProductNotFound() => NotFound(new { message = "Product not found." });

        private static bool IsOneOf(string value, params string[] allowed)
            => allowed.Any(option => string.Equals(option, value, StringComparison.OrdinalIgnoreCase));
    }
}
