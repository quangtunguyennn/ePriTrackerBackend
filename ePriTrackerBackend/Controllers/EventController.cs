using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Services.Suggestions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ePriTrackerBackend.Extensions;
using System.Security.Claims;

namespace ePriTrackerBackend.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class EventController : ControllerBase
    {
        private readonly IEventService _eventService;
        private readonly IProductTrackingService _tracking;

        public EventController(IEventService eventService, IProductTrackingService tracking)
        {
            _eventService = eventService;
            _tracking = tracking;
        }

        // =======================================================
        // PART 1: ADMIN EVENT MANAGEMENT API
        // =======================================================

        [HttpGet("crawlPreview")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CrawlPreviewEvents()
        {
            try
            {
                return Ok(await _eventService.GetPreviewAsync());
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        [HttpPost("postEvent")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PostEvent([FromBody] Event tikiEvent)
        {
            try
            {
                var result = await _eventService.PublishAsync(tikiEvent);
                string message = result == PublishEventResult.Created
                    ? "Event published successfully!"
                    : "This event already exists; its visibility has been updated!";

                // Scrape now so the Admin knows whether the event has products (coupon pages / sales not open yet would look empty to users)
                int? productCount = await _eventService.CheckLiveProductCountAsync(tikiEvent.EventId);
                string note = productCount switch
                {
                    null => " Loading products from Tiki, check the product count again in a few minutes.",
                    0 => " Note: no products could be read from this page yet (it may be a coupon page or the sale has not started).",
                    _ => $" ({productCount} products)"
                };

                return Ok(new { message = message + note, productCount });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        // The Admin gets ALL events (hidden and visible) to manage them
        [HttpGet("getAllEventsAdmin")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> GetAllEventsAdmin()
        {
            return Ok(await _eventService.GetAllForAdminAsync());
        }

        // Toggle IsPublished (soft delete / unpublish / republish)
        [HttpPut("togglePublish/{eventId}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> TogglePublish(Guid eventId)
        {
            var isPublished = await _eventService.TogglePublishAsync(eventId);
            if (isPublished == null) return NotFound(new { message = "Event not found." });

            return Ok(new { message = isPublished.Value ? "Event republished!" : "Event unpublished successfully!" });
        }

        // =======================================================
        // PART 2: DISPLAY API FOR USERS AND ADMINS
        // =======================================================

        [HttpGet("getPublishedEvents")]
        [AllowAnonymous] // Visitors can view events; tracking (trackDeal) requires sign-in
        public async Task<IActionResult> GetPublishedEvents()
        {
            return Ok(await _eventService.GetPublishedAsync());
        }

        [HttpGet("getPublishedEvents/paged")]
        [AllowAnonymous]
        [ProducesResponseType(typeof(PagedResponse<PublishedEventResponse>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetPublishedEventsPaged(
            [FromQuery] string search = null,
            [FromQuery] string page = "1",
            [FromQuery] string pageSize = "20")
        {
            if (!PaginationQuery.TryParse(page, pageSize, out var pageNumber, out var size, out var message))
                return BadRequest(new { message });

            IEnumerable<Event> events = await _eventService.GetPublishedAsync();
            if (!string.IsNullOrWhiteSpace(search))
            {
                var normalizedSearch = VietnameseText.RemoveDiacritics(search.Trim());
                events = events.Where(evt => normalizedSearch.Length > 0
                    && evt.Title != null
                    && VietnameseText.RemoveDiacritics(evt.Title)
                        .Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));
            }

            var ordered = events
                .OrderByDescending(evt => evt.CreatedAt)
                .ThenBy(evt => evt.EventId)
                .ToList();
            var total = ordered.Count;
            var offset = (long)(pageNumber - 1) * size;
            var items = offset > int.MaxValue
                ? new List<PublishedEventResponse>()
                : ordered.Skip((int)offset).Take(size).Select(ToPublishedEventResponse).ToList();

            return Ok(new PagedResponse<PublishedEventResponse>(items, pageNumber, size, total));
        }

        [HttpGet("{eventId:guid}")]
        [AllowAnonymous]
        [ProducesResponseType(typeof(PublishedEventResponse), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> GetPublishedEvent(Guid eventId)
        {
            var evt = await _eventService.GetPublishedByIdAsync(eventId);
            return evt == null ? NotFound(new { message = "Event not found." }) : Ok(ToPublishedEventResponse(evt));
        }

        [HttpGet("getLiveEventProducts/{eventId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetLiveEventProducts(Guid eventId)
        {
            try
            {
                // Visitors only read the cache (never trigger scraping); signed-in users keep the original behaviour
                bool isSignedIn = User.Identity?.IsAuthenticated == true;
                var result = await _eventService.GetLiveProductsAsync(eventId, allowScrape: isSignedIn);

                return result.Status switch
                {
                    LiveProductsStatus.EventNotFound => NotFound(new { message = "Event not found." }),
                    LiveProductsStatus.NoProducts => BadRequest(new { message = "This event has ended on the platform or has no products." }),
                    LiveProductsStatus.StillLoading => StatusCode(StatusCodes.Status503ServiceUnavailable,
                        new { message = "This event's products are still loading from the platform. Please try again in a few minutes." }),
                    _ => Ok(result.Products)
                };
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        [HttpGet("getLiveEventProducts/{eventId:guid}/paged")]
        [AllowAnonymous]
        [ProducesResponseType(typeof(PagedResponse<LiveEventProductDTO>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(object), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(object), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> GetLiveEventProductsPaged(
            Guid eventId,
            [FromQuery] string search = null,
            [FromQuery] string page = "1",
            [FromQuery] string pageSize = "20")
        {
            if (!PaginationQuery.TryParse(page, pageSize, out var pageNumber, out var size, out var message))
                return BadRequest(new { message });

            if (await _eventService.GetPublishedByIdAsync(eventId) == null)
                return NotFound(new { message = "Event not found." });

            try
            {
                bool isSignedIn = User.Identity?.IsAuthenticated == true;
                var result = await _eventService.GetLiveProductsAsync(eventId, allowScrape: isSignedIn);

                if (result.Status == LiveProductsStatus.StillLoading)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable,
                        new { message = "This event's products are still loading from the platform. Please try again in a few minutes." });
                }

                if (result.Status == LiveProductsStatus.EventNotFound)
                    return NotFound(new { message = "Event not found." });

                IEnumerable<LiveEventProductDTO> products = result.Status == LiveProductsStatus.NoProducts
                    ? Enumerable.Empty<LiveEventProductDTO>()
                    : result.Products;

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var normalizedSearch = VietnameseText.RemoveDiacritics(search.Trim());
                    products = products.Where(product => normalizedSearch.Length > 0
                        && product.ProductName != null
                        && VietnameseText.RemoveDiacritics(product.ProductName)
                            .Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));
                }

                var ordered = products
                    .OrderBy(product => product.ProductName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(product => product.ProductId, StringComparer.Ordinal)
                    .ToList();
                var total = ordered.Count;
                var offset = (long)(pageNumber - 1) * size;
                var items = offset > int.MaxValue
                    ? new List<LiveEventProductDTO>()
                    : ordered.Skip((int)offset).Take(size).ToList();

                return Ok(new PagedResponse<LiveEventProductDTO>(items, pageNumber, size, total));
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        [HttpPost("trackDeal")]
        [EnableRateLimiting(TrackRateLimit.PolicyName)] // 10 a minute per user
        [Authorize(Roles = "User")]
        public async Task<IActionResult> TrackDeal([FromBody] TrackDealDto request)
        {
            try
            {
                // Get the signed-in user from the token
                var userId = Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value);

                var result = await _tracking.TrackDealAsync(userId, request);

                if (result == TrackDealResult.AlreadyTracking)
                    return BadRequest(new { message = "You are already tracking this product!" });

                return Ok(new { message = "Added to your tracking list!" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        [HttpDelete("deleteEvent/{eventId}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteEvent(Guid eventId)
        {
            try
            {
                if (!await _eventService.DeleteAsync(eventId))
                    return NotFound(new { message = "Event not found." });

                return Ok(new { message = "Event deleted successfully." });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ClientErrors.MessageFor(ex, HttpContext) });
            }
        }

        private static PublishedEventResponse ToPublishedEventResponse(Event evt)
            => new PublishedEventResponse(
                evt.EventId,
                evt.Title,
                evt.Platform,
                evt.ImageUrl,
                evt.EventLink,
                evt.PreviewImageUrls == null ? Array.Empty<string>() : evt.PreviewImageUrls,
                evt.EndsAt,
                evt.EndsAtIsExact);
    }
}
