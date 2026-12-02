using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Services.Suggestions;
using ePriTrackerBackend.Services.YouTube;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ePriTrackerBackend.Controllers
{
    [Route("api/[controller]")] // Route sẽ là: /api/Product
    [ApiController]
    public class ProductController : ControllerBase
    {
        private readonly IProductTrackingService _tracking;
        private readonly ISuggestionService _suggestions;
        private readonly IYouTubeService _youTubeService; 
        public ProductController(
            IProductTrackingService tracking,
            ISuggestionService suggestions,
            IYouTubeService youTubeService)
        {
            _tracking = tracking;
            _suggestions = suggestions;
            _youTubeService = youTubeService;
        }
        // Thêm class request này vào trong ProductController (hoặc để ra file riêng trong thư mục DTOs)
        public class AddProductRequest
        {
            public string ProductLink { get; set; }
            public decimal? TargetPrice { get; set; }
        }

        // Cập nhật lại hàm AddProduct
        [HttpPost("/api/product/add")]
        [Authorize(Roles = "User")]
        public async Task<IActionResult> AddProduct([FromBody] AddProductRequest request)
        {
            try
            {
                var userEmail = User?.Identity?.Name;
                if (string.IsNullOrEmpty(userEmail)) return Unauthorized();

                // Truyền thêm request.TargetPrice vào hàm AddProductAsync
                await _tracking.AddProductAsync(request.ProductLink, userEmail, request.TargetPrice);

                return Ok(new { message = "Product added to your tracking list!" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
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

            // Kèm giá ban đầu của CHÍNH người đang xem (bảng Item)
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
                return BadRequest(new { message = ex.Message });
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
                // Bắt lỗi nghiệp vụ (như "Sản phẩm không tồn tại")
                return BadRequest(new { message = ex.Message });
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

                // Lấy đúng 3 video review
                var videos = await _youTubeService.GetReviewVideosAsync(product.ProductName, 3);

                return Ok(videos);
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        // Trả 404 (không phải 403) để không lộ việc sản phẩm có tồn tại hay không
        private Task<bool> CanAccessAsync(Guid productId, string userEmail)
            => _tracking.CanAccessProductAsync(productId, userEmail, User.IsInRole("Admin"));

        private NotFoundObjectResult ProductNotFound() => NotFound(new { message = "Product not found." });

        private static bool IsOneOf(string value, params string[] allowed)
            => allowed.Any(option => string.Equals(option, value, StringComparison.OrdinalIgnoreCase));
    }
}
