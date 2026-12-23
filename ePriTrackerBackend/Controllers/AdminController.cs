using ePriTrackerBackend.Services.Admin;
using ePriTrackerBackend.Services.Monitoring;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ePriTrackerBackend.Controllers
{
    /// <summary>Admin page API (statistics, scraping monitoring, auto-published events). Admin only.</summary>
    [ApiController]
    [Route("api/admin")]
    [Authorize(Roles = "Admin")]
    public class AdminController : ControllerBase
    {
        private readonly IAdminMonitoringService _monitoring;
        private readonly IAdminStatsService _stats;
        private readonly IAdminEventService _events;

        public AdminController(IAdminMonitoringService monitoring, IAdminStatsService stats, IAdminEventService events)
        {
            _monitoring = monitoring ?? throw new ArgumentNullException(nameof(monitoring));
            _stats = stats ?? throw new ArgumentNullException(nameof(stats));
            _events = events ?? throw new ArgumentNullException(nameof(events));
        }

        public class SetHiddenRequest
        {
            public bool Hidden { get; set; }
        }

        // GET /api/admin/events/auto – events of auto-publishing platforms + latest sync result
        [HttpGet("events/auto")]
        public async Task<IActionResult> GetAutoEvents()
            => Ok(await _events.GetAutoEventsAsync());

        // POST /api/admin/events/auto/{platform}/sync – sync one platform now
        [HttpPost("events/auto/{platform}/sync")]
        public async Task<IActionResult> SyncNow(string platform, CancellationToken cancellationToken)
        {
            var result = await _events.SyncNowAsync(platform, cancellationToken);
            return result == null
                ? NotFound(new { message = "This platform does not publish events automatically." })
                : Ok(result);
        }

        // PUT /api/admin/events/auto/{eventId}/hidden – hide / show an auto-published event
        [HttpPut("events/auto/{eventId:guid}/hidden")]
        public async Task<IActionResult> SetHidden(Guid eventId, [FromBody] SetHiddenRequest request)
        {
            var result = await _events.SetHiddenAsync(eventId, request?.Hidden ?? false);
            return result == null
                ? NotFound(new { message = "Auto-published event not found." })
                : Ok(result);
        }

        // GET /api/admin/stats
        [HttpGet("stats")]
        public async Task<IActionResult> GetStats(CancellationToken cancellationToken)
            => Ok(await _stats.GetStatsAsync(cancellationToken));

        // GET /api/admin/monitoring
        [HttpGet("monitoring")]
        public async Task<IActionResult> GetMonitoring(CancellationToken cancellationToken)
            => Ok(await _monitoring.GetMonitoringAsync(cancellationToken));

        // GET /api/admin/monitoring/golden-signals – latency, traffic, errors and saturation of the last 60 minutes (in memory, no database query)
        [HttpGet("monitoring/golden-signals")]
        public IActionResult GetGoldenSignals([FromServices] IGoldenSignalsService goldenSignals)
            => Ok(goldenSignals.GetSnapshot());
    }
}
