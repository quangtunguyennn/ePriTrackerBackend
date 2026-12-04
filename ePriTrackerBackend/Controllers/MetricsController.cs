using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ePriTrackerBackend.Controllers
{
    [ApiController]
    [Route("api/admin/metrics")] // API route
    public class MetricsController : ControllerBase
    {
        private readonly IScraperMetricsReader _metrics;

        // Inject IScraperMetricsReader into the controller (read access to the figures is enough)
        public MetricsController(IScraperMetricsReader metrics)
        {
            _metrics = metrics;
        }

        // Endpoint GET: /api/admin/metrics/scraper
        [HttpGet("scraper")]
        [Authorize(Roles = "Admin")]
        public IActionResult GetScraperMetrics()
        {
            // Return the metrics JSON as is
            return Ok(_metrics.GetMetrics());
        }
    }
}
