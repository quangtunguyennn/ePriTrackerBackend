namespace ePriTrackerBackend.Scraping.Abstractions
{
    /// <summary>
    /// Records the outcome of every data fetch from a platform (hybrid scraping telemetry).
    /// </summary>
    public interface IScraperMetrics
    {
        /// <param name="strategyName">Name of the strategy that succeeded, see <see cref="FetchStrategyNames"/>.</param>
        void RecordSuccess(string strategyName);

        /// <summary>Every strategy failed.</summary>
        void RecordFailure();

        /// <summary>
        /// Detailed per-platform, per-operation figures for the Admin monitoring page. Independent of the two legacy counters above
        /// (kept so /api/admin/metrics/scraper still returns the same numbers as before).
        /// </summary>
        void Record(ScrapeRecord record);
    }

    /// <summary>
    /// Reads telemetry figures (separate from the writer side – ISP).
    /// </summary>
    public interface IScraperMetricsReader
    {
        object GetMetrics();

        /// <summary>
        /// Total successful fetches per strategy (HttpClient / Playwright) and the number of failures –
        /// the same counters as <see cref="GetMetrics"/> (product pages through HybridFetcher plus Tiki event page scans).
        /// </summary>
        FetchStrategySummary GetStrategySummary();

        /// <summary>Figures per platform and operation plus the latest errors (in memory only – reset when the server restarts).</summary>
        ScraperMetricsSnapshot GetSnapshot();
    }

    /// <summary>Kind of platform operation, used to group statistics.</summary>
    public static class ScrapeOperations
    {
        /// <summary>Fetch one product page (adding a product, single fetch in the price job).</summary>
        public const string Product = "Product";

        /// <summary>Search on the platform (product suggestions).</summary>
        public const string Search = "Search";

        /// <summary>Batch price lookup (price job).</summary>
        public const string BatchPrice = "BatchPrice";

        /// <summary>Read events or event products.</summary>
        public const string Events = "Events";
    }

    /// <summary>One call to a platform.</summary>
    public sealed record ScrapeRecord
    {
        public string Platform { get; init; }
        public string Operation { get; init; }
        public bool Success { get; init; }

        /// <summary>Strategy that returned the data (if any), e.g. HttpClient / Playwright.</summary>
        public string Strategy { get; init; }

        /// <summary>The first strategy failed and a fallback strategy was used.</summary>
        public bool UsedFallback { get; init; }

        public TimeSpan Duration { get; init; }

        /// <summary>Link / keyword / short description of what was fetched – shown next to errors so the Admin knows where they happened.</summary>
        public string Target { get; init; }

        public string Error { get; init; }
    }

    /// <summary>Hybrid scraping: how many requests finished with HttpClient, how many needed Playwright, and how many failed.</summary>
    public sealed class FetchStrategySummary
    {
        public int HttpClientSuccess { get; init; }
        public int PlaywrightSuccess { get; init; }
        public int Failed { get; init; }
        public int TotalRequests => HttpClientSuccess + PlaywrightSuccess + Failed;

        /// <summary>Percentage of requests completed by HttpClient (2 decimals; 0 when there are no requests yet).</summary>
        public double HttpClientRate => TotalRequests > 0 ? Math.Round((double)HttpClientSuccess / TotalRequests * 100, 2) : 0;
    }

    public sealed class ScraperMetricsSnapshot
    {
        /// <summary>When counting started (server start).</summary>
        public DateTimeOffset StartedAt { get; init; }

        public IReadOnlyList<PlatformOperationStats> Operations { get; init; } = Array.Empty<PlatformOperationStats>();

        /// <summary>Newest first.</summary>
        public IReadOnlyList<ScrapeErrorEntry> RecentErrors { get; init; } = Array.Empty<ScrapeErrorEntry>();
    }

    public sealed class PlatformOperationStats
    {
        public string Platform { get; init; }
        public string Operation { get; init; }
        public int Requests { get; init; }
        public int Successes { get; init; }
        public int Failures { get; init; }

        /// <summary>Succeeded, but only after falling back to another strategy (e.g. Tiki: Playwright).</summary>
        public int FallbackSuccesses { get; init; }

        public double AverageDurationMs { get; init; }
        public DateTimeOffset? LastSuccessAt { get; init; }
        public DateTimeOffset? LastFailureAt { get; init; }
    }

    public sealed class ScrapeErrorEntry
    {
        public DateTimeOffset At { get; init; }
        public string Platform { get; init; }
        public string Operation { get; init; }
        public string Target { get; init; }
        public string Error { get; init; }
    }

    /// <summary>Records nothing – for places that do not need telemetry (tests, manual construction).</summary>
    public sealed class NullScraperMetrics : IScraperMetrics
    {
        public static readonly NullScraperMetrics Instance = new();
        private NullScraperMetrics() { }
        public void RecordSuccess(string strategyName) { }
        public void RecordFailure() { }
        public void Record(ScrapeRecord record) { }
    }
}
