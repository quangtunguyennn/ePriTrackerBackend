namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>
    /// Thresholds of the golden-signal lights on the Admin page (green / amber / red). The defaults are here; any value can be
    /// overridden from an optional "GoldenSignals" config section, e.g. the environment variable GoldenSignals__LatencyWarnMs=1000.
    /// A value is amber from its warning threshold and red from its critical threshold (inclusive).
    /// </summary>
    public sealed class GoldenSignalsOptions
    {
        public const string SectionName = "GoldenSignals";

        /// <summary>Signals are judged on the last few minutes: long enough to ignore one odd request, short enough to show a problem quickly.</summary>
        public int WindowMinutes { get; set; } = 5;

        /// <summary>How often CPU, memory and the thread pool are read.</summary>
        public int SampleIntervalSeconds { get; set; } = 15;

        // ---- Latency: p95 of successful API requests ----
        public double LatencyWarnMs { get; set; } = 800;
        public double LatencyCriticalMs { get; set; } = 2000;

        /// <summary>With fewer successful API requests than this in the window a p95 says little, so the light stays grey.</summary>
        public int LatencyMinRequests { get; set; } = 5;

        // ---- Errors: share of requests answered with 5xx ----
        public double ErrorRateWarnPercent { get; set; } = 1;
        public double ErrorRateCriticalPercent { get; set; } = 5;

        /// <summary>Red also needs this many 5xx answers, so one failure among a handful of requests is amber, not red.</summary>
        public int ErrorCriticalMinCount { get; set; } = 3;

        // ---- Saturation ----
        public double CpuWarnPercent { get; set; } = 70;
        public double CpuCriticalPercent { get; set; } = 90;
        public double MemoryWarnPercent { get; set; } = 85;
        public double MemoryCriticalPercent { get; set; } = 95;
        public double DiskWarnPercent { get; set; } = 80;
        public double DiskCriticalPercent { get; set; } = 90;

        /// <summary>Average number of work items waiting for a .NET thread-pool thread (0 when healthy).</summary>
        public double ThreadPoolQueueWarn { get; set; } = 10;
        public double ThreadPoolQueueCritical { get; set; } = 50;

        /// <summary>Amber from this many products more than 15 minutes past their check time.</summary>
        public int CrawlOverdueWarn { get; set; } = 1;

        /// <summary>Red when at least this many products are late…</summary>
        public int CrawlOverdueCriticalMin { get; set; } = 5;

        /// <summary>…and they are at least this share (percent) of the tracked products.</summary>
        public double CrawlOverdueCriticalPercent { get; set; } = 25;

        /// <summary>
        /// Routes that wait on another system: a store page (adding a product, suggestions, event preview and sync, deals),
        /// YouTube, Cloudinary or the mail server. Their time is mostly that system's, so they get their own latency figures
        /// and do not count towards the API latency light. Written "METHOD /template", as the routes table shows them.
        /// </summary>
        public string[] ExternalRoutes { get; set; } = (string[])DefaultExternalRoutes.Clone();

        public static readonly string[] DefaultExternalRoutes =
        {
            // Store pages, fetched live
            "POST /api/product/add",
            "GET /api/product/suggestion/{productId}",
            "GET /api/product/refresh-suggestions",
            "GET /api/Event/crawlPreview",
            "POST /api/Event/postEvent",
            "GET /api/Event/getLiveEventProducts/{eventId}",
            "GET /api/Event/getLiveEventProducts/{eventId:guid}/paged",
            "POST /api/Event/trackDeal",
            "POST /api/admin/events/auto/{platform}/sync",

            // Other services
            "GET /api/product/{productId}/reviews",        // YouTube Data API
            "POST /api/admin/blog/images",                 // Cloudinary upload
            "POST /api/auth/register",                     // these send a code by e-mail
            "POST /api/auth/resend-verification",
            "POST /api/auth/google",
            "POST /api/auth/google/resend",
            "POST /api/auth/password/setup",
            "POST /api/auth/password/setup/resend",
            "POST /api/auth/password/change",
            "POST /api/auth/password/change/resend",
        };
    }
}
