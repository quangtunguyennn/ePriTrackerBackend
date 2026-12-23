using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;

namespace ePriTrackerBackend.Services.Admin
{
    /// <summary>"Scraping monitor" tab of the Admin page: per-platform scraping figures, background jobs, data health, recent errors.</summary>
    public interface IAdminMonitoringService
    {
        Task<AdminMonitoringDTO> GetMonitoringAsync(CancellationToken cancellationToken = default);
    }

    public class AdminMonitoringService : IAdminMonitoringService
    {
        /// <summary>Past the crawl time by more than this without being crawled → "overdue" (the job runs every minute, at most 50 products per run).</summary>
        public static readonly TimeSpan OverdueAfter = TimeSpan.FromMinutes(15);

        /// <summary>
        /// No data fetched from the platform for longer than this → "not scraped for a long time" (every tracked product is checked at
        /// least once a day – the slowest once a night, at most 30 hours apart, see CrawlSchedule – so 2 days leaves room for a pause
        /// after the platform blocked us).
        /// Based on LastCheckedAt (last successful scrape), not LastUpdatedAt (last PRICE CHANGE – a price staying the same for long is normal).
        /// </summary>
        public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(2);

        public const string UnknownPlatform = "Other";

        private readonly IAdminRepository _admin;
        private readonly IScraperMetricsReader _metrics;
        private readonly IJobStatusReader _jobs;
        private readonly IPlatformScraperResolver _resolver;
        private readonly IEnumerable<IPlatformScraper> _platforms;
        private readonly TimeProvider _time;
        private readonly ILogger<AdminMonitoringService> _logger;
        private readonly IPlatformBlockTracker _blocks;
        private readonly IPlatformTrafficCounter _traffic;

        public AdminMonitoringService(
            IAdminRepository admin,
            IScraperMetricsReader metrics,
            IJobStatusReader jobs,
            IPlatformScraperResolver resolver,
            IEnumerable<IPlatformScraper> platforms,
            ILogger<AdminMonitoringService> logger,
            TimeProvider timeProvider = null,
            IPlatformBlockTracker blockTracker = null,
            IPlatformTrafficCounter traffic = null)
        {
            _blocks = blockTracker;
            _traffic = traffic;
            _admin = admin ?? throw new ArgumentNullException(nameof(admin));
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
            _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            _platforms = platforms ?? throw new ArgumentNullException(nameof(platforms));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        public async Task<AdminMonitoringDTO> GetMonitoringAsync(CancellationToken cancellationToken = default)
        {
            var now = _time.GetUtcNow();
            var snapshot = _metrics.GetSnapshot();

            // Data health: only products that are still tracked (the price job only crawls these)
            var tracked = (await _admin.GetProductRowsAsync(cancellationToken))
                .Where(p => p.ActiveTrackersCount > 0)
                .GroupBy(p => PlatformOf(p.ProductLink))
                .ToDictionary(g => g.Key, g => g.ToList());

            // Every registered platform + platforms appearing in the figures/data (e.g. old links of a platform no longer supported)
            var platformNames = _platforms.Select(p => p.Platform)
                .Concat(snapshot.Operations.Select(o => o.Platform))
                .Concat(tracked.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new AdminMonitoringDTO
            {
                GeneratedAt = now,
                MetricsSince = snapshot.StartedAt,
                RecentErrors = snapshot.RecentErrors.ToList(),
                FetchStrategies = _metrics.GetStrategySummary(),
                Platforms = platformNames.Select(name =>
                {
                    var products = tracked.GetValueOrDefault(name) ?? new List<AdminProductRow>();
                    var crawled = products.Where(p => !p.IsDelisted).ToList(); // removed products are no longer crawled → not "overdue"
                    var block = _blocks?.GetStatus(name);
                    return new PlatformMonitoringDTO
                    {
                        Platform = name,
                        TrackedProducts = products.Count,
                        OverdueProducts = crawled.Count(p => p.NextCrawlAt.HasValue && now - p.NextCrawlAt.Value > OverdueAfter),
                        StaleProducts = crawled.Count(p => (p.LastCheckedAt ?? p.LastUpdatedAt) is not DateTimeOffset checkedAt || now - checkedAt > StaleAfter),
                        OutOfStockProducts = crawled.Count(p => !p.IsInStock),
                        DelistedProducts = products.Count(p => p.IsDelisted),
                        PausedUntil = block?.PausedUntil,
                        ConsecutiveBlocks = block?.ConsecutiveBlocks ?? 0,
                        Operations = snapshot.Operations.Where(o => string.Equals(o.Platform, name, StringComparison.OrdinalIgnoreCase)).ToList(),
                        Traffic = _traffic?.Get(name) ?? new PlatformTrafficStats()
                    };
                }).ToList()
            };

            try
            {
                result.Jobs = _jobs.GetRecurringJobs().ToList();
                result.JobCounts = _jobs.GetJobCounts();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the Hangfire job status.");
                result.JobsError = "Could not read Hangfire job status: " + ex.Message;
            }

            return result;
        }

        private string PlatformOf(string link)
            => !string.IsNullOrWhiteSpace(link) && _resolver.TryResolve(link, out var scraper) ? scraper.Platform : UnknownPlatform;
    }
}
