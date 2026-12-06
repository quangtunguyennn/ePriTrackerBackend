using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Services;
using ePriTrackerBackend.Services.Products;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ePriTrackerBackend.Controllers
{
    [ApiController]
    [Route("api/products/{productId:guid}/price-history")]
    [Authorize(Roles = "User, Admin")]
    public class PriceHistoryController : ControllerBase
    {
        private readonly IPriceHistoryService _service;
        private readonly IProductTrackingService _tracking;

        public PriceHistoryController(IPriceHistoryService service, IProductTrackingService tracking)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _tracking = tracking ?? throw new ArgumentNullException(nameof(tracking));
        }

        /// <summary>
        /// GET api/products/{id}/price-history?days=30 (days=0: everything).
        /// Same access rule as the other product endpoints: only users tracking the product (Admins: every product);
        /// otherwise 404, so the existence of a product is not revealed.
        /// </summary>
        [HttpGet]
        [ProducesResponseType(typeof(PriceHistoryDTO), StatusCodes.Status200OK)]
        public async Task<IActionResult> Get(Guid productId, [FromQuery] int days = 30, CancellationToken cancellationToken = default)
        {
            var userEmail = User?.Identity?.Name;
            if (string.IsNullOrEmpty(userEmail)) return Unauthorized();
            if (!await _tracking.CanAccessProductAsync(productId, userEmail, User.IsInRole("Admin")))
                return NotFound(new { message = "Product not found." });

            days = Math.Clamp(days, 0, 1095);

            var result = await _service.GetAsync(productId, days, cancellationToken);
            return result == null ? NotFound(new { message = "Product not found." }) : Ok(result);
        }
    }
}
