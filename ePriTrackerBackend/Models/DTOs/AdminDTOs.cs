using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>GET /api/admin/monitoring – scraping health.</summary>
    public class AdminMonitoringDTO
    {
        public DateTimeOffset GeneratedAt { get; set; }

        /// <summary>Per-platform figures counted from this moment (server start) – kept in memory.</summary>
        public DateTimeOffset MetricsSince { get; set; }

        public List<PlatformMonitoringDTO> Platforms { get; set; } = new();

        /// <summary>Hybrid scraping: requests completed by HttpClient / needing Playwright / failed (same figures as /api/admin/metrics/scraper).</summary>
        public FetchStrategySummary FetchStrategies { get; set; }

        public List<RecurringJobStatusDTO> Jobs { get; set; } = new();
        public JobCountsDTO JobCounts { get; set; }

        /// <summary>Job status could not be read (e.g. Hangfire not ready) – other sections are still returned normally.</summary>
        public string JobsError { get; set; }

        public List<ScrapeErrorEntry> RecentErrors { get; set; } = new();
    }

    public class PlatformMonitoringDTO
    {
        public string Platform { get; set; }

        /// <summary>Products that someone is tracking.</summary>
        public int TrackedProducts { get; set; }

        /// <summary>Past their crawl time (NextCrawlAt) for too long without being crawled.</summary>
        public int OverdueProducts { get; set; }

        /// <summary>Not scraped successfully for a long time (last successful fetch more than 2 days ago) – an unchanged price does not count.</summary>
        public int StaleProducts { get; set; }

        public int OutOfStockProducts { get; set; }

        /// <summary>Removed by the platform (crawling stopped) – not counted as overdue / stale.</summary>
        public int DelistedProducts { get; set; }

        /// <summary>The price job pauses this platform until this time because it is blocking (repeated 403/429); null = normal.</summary>
        public DateTimeOffset? PausedUntil { get; set; }

        /// <summary>Recent consecutive 403/429 responses from the platform (0 = not blocked).</summary>
        public int ConsecutiveBlocks { get; set; }

        public List<PlatformOperationStats> Operations { get; set; } = new();

        /// <summary>HttpClient requests actually sent to the platform since the server started, and how it answered.</summary>
        public ePriTrackerBackend.Scraping.Core.PlatformTrafficStats Traffic { get; set; }
    }

    public class RecurringJobStatusDTO
    {
        public string Id { get; set; }
        public string Cron { get; set; }
        public DateTimeOffset? LastExecution { get; set; }

        /// <summary>Status of the latest Hangfire run: Succeeded / Failed / Processing / …</summary>
        public string LastState { get; set; }

        public DateTimeOffset? NextExecution { get; set; }
        public string Error { get; set; }
    }

    public class JobCountsDTO
    {
        public long Succeeded { get; set; }
        public long Failed { get; set; }
        public long Processing { get; set; }
        public long Enqueued { get; set; }
        public long Scheduled { get; set; }
    }

    /// <summary>GET /api/admin/stats – system usage.</summary>
    public class AdminStatsDTO
    {
        public DateTimeOffset GeneratedAt { get; set; }
        public int TotalUsers { get; set; }
        public int NewUsersLast7Days { get; set; }

        /// <summary>Products tracked by at least one user.</summary>
        public int TrackedProducts { get; set; }

        /// <summary>Every product in the DB (including ones nobody tracks any more).</summary>
        public int TotalProducts { get; set; }

        /// <summary>Total tracking entries (one user tracking one product = 1).</summary>
        public int TrackingEntries { get; set; }

        public int OutOfStockProducts { get; set; }
        public int TotalNotifications { get; set; }
        public int NotificationsLast7Days { get; set; }

        public List<PlatformCountDTO> ProductsByPlatform { get; set; } = new();

        /// <summary>The last <see cref="AdminStatsDays"/> days in Vietnam time, oldest first.</summary>
        public List<DailyStatsDTO> Daily { get; set; } = new();

        public List<TopProductDTO> TopTracked { get; set; } = new();
        public List<TopProductDTO> TopPriceDrops { get; set; } = new();

        public const int AdminStatsDays = 30;
    }

    public class PlatformCountDTO
    {
        public string Platform { get; set; }
        public int Products { get; set; }
    }

    public class DailyStatsDTO
    {
        /// <summary>yyyy-MM-dd (Vietnam time).</summary>
        public string Date { get; set; }
        public int NewProducts { get; set; }
        public int NewUsers { get; set; }
        public int Notifications { get; set; }
    }

    public class TopProductDTO
    {
        public Guid ProductId { get; set; }
        public string ProductName { get; set; }
        public string ProductLink { get; set; }
        public string ImageURL { get; set; }
        public string Platform { get; set; }
        public int Trackers { get; set; }
        public decimal? LatestPrice { get; set; }

        /// <summary>Only in the price drop list: the price 7 days ago and the drop percentage.</summary>
        public decimal? OldPrice { get; set; }
        public double? DropPercent { get; set; }
    }

    /// <summary>GET /api/admin/events/auto – one auto-publishing platform.</summary>
    public class AutoEventPlatformDTO
    {
        public string Platform { get; set; }
        public ePriTrackerBackend.Services.Events.AutoEventSyncStatus LastSync { get; set; }
        public List<AdminAutoEventDTO> Events { get; set; } = new();
    }

    public class AdminAutoEventDTO
    {
        public Guid EventId { get; set; }
        public string Title { get; set; }
        public string EventLink { get; set; }
        public string ImageUrl { get; set; }
        public List<string> PreviewImageUrls { get; set; }
        public DateTimeOffset? EndsAt { get; set; }
        public bool EndsAtIsExact { get; set; }
        public bool IsPublished { get; set; }
        public bool IsHiddenByAdmin { get; set; }
        public DateTime CreatedAt { get; set; }

        /// <summary>Number of cached products (null = cache expired / server just started).</summary>
        public int? ProductCount { get; set; }
    }
}
