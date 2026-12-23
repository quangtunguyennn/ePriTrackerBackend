namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>
    /// GET /api/admin/monitoring/golden-signals – latency, traffic, errors and saturation of the last 60 minutes.
    /// Measured inside the backend and kept in memory only: everything starts again from empty after a restart.
    /// Statuses are "good", "warning", "critical", or "unknown" when there is too little data to judge.
    /// </summary>
    public class GoldenSignalsDTO
    {
        public DateTimeOffset GeneratedAt { get; set; }

        /// <summary>Server start: nothing was measured before it.</summary>
        public DateTimeOffset CollectingSince { get; set; }

        /// <summary>The lights are judged on this many recent minutes.</summary>
        public int WindowMinutes { get; set; }

        public int SampleIntervalSeconds { get; set; }

        /// <summary>The worst of latency, errors and saturation (traffic is demand, it has no threshold).</summary>
        public string Overall { get; set; }

        public LatencySignalDTO Latency { get; set; }
        public TrafficSignalDTO Traffic { get; set; }
        public ErrorSignalDTO Errors { get; set; }
        public SaturationSignalDTO Saturation { get; set; }

        /// <summary>60 minutes, oldest first; the last one is the current, unfinished minute.</summary>
        public List<GoldenSignalsMinuteDTO> Minutes { get; set; } = new();

        /// <summary>Every route requested in the last 60 minutes, most requested first.</summary>
        public List<RouteSignalsDTO> Routes { get; set; } = new();
    }

    /// <summary>Latency of one group of requests (ms); null figures when the group is empty.</summary>
    public class LatencySummaryDTO
    {
        public int Count { get; set; }
        public double? P50 { get; set; }
        public double? P95 { get; set; }
        public double? P99 { get; set; }
        public double? Max { get; set; }
        public double? Mean { get; set; }
    }

    /// <summary>
    /// Successful = answered below 500 by our server and database alone (the light). Failed = answered 5xx.
    /// External = successful requests that wait on a store page, YouTube, Cloudinary or the mail server.
    /// </summary>
    public class LatencySignalDTO
    {
        public string Status { get; set; }

        public LatencySummaryDTO Successful { get; set; }
        public LatencySummaryDTO Failed { get; set; }
        public LatencySummaryDTO External { get; set; }

        public LatencySummaryDTO SuccessfulHour { get; set; }
        public LatencySummaryDTO FailedHour { get; set; }
        public LatencySummaryDTO ExternalHour { get; set; }

        /// <summary>Thresholds on the p95 of successful requests.</summary>
        public double WarnMs { get; set; }
        public double CriticalMs { get; set; }

        /// <summary>Fewer successful requests than this in the window → "unknown".</summary>
        public int MinRequests { get; set; }
    }

    public class TrafficSignalDTO
    {
        public string Status { get; set; } = "info";

        /// <summary>Average of the window.</summary>
        public double RequestsPerMinute { get; set; }
        public int Requests { get; set; }

        public double HourRequestsPerMinute { get; set; }
        public int HourRequests { get; set; }

        public int PeakRequestsPerMinute { get; set; }
        public DateTimeOffset? PeakMinute { get; set; }

        /// <summary>Requests being answered right now, and the most at once in the window.</summary>
        public int InFlight { get; set; }
        public int MaxInFlight { get; set; }
    }

    public class ErrorSignalDTO
    {
        public string Status { get; set; }

        /// <summary>Share of requests answered 5xx in the window (null without requests).</summary>
        public double? RatePercent { get; set; }
        public int ServerErrors { get; set; }
        public int ClientErrors { get; set; }
        public int Requests { get; set; }

        public double? HourRatePercent { get; set; }
        public int HourServerErrors { get; set; }
        public int HourClientErrors { get; set; }
        public int HourRequests { get; set; }

        public double WarnPercent { get; set; }
        public double CriticalPercent { get; set; }

        /// <summary>Red also needs at least this many 5xx answers.</summary>
        public int CriticalMinErrors { get; set; }
    }

    public class SaturationSignalDTO
    {
        public string Status { get; set; }

        /// <summary>cpu, memory, disk, threadPool, crawlQueue – each with its own light.</summary>
        public List<SaturationResourceDTO> Resources { get; set; } = new();

        public DateTimeOffset? SampledAt { get; set; }
        public ProcessStatsDTO Process { get; set; }
        public HostStatsDTO Host { get; set; }
        public CrawlQueueDTO CrawlQueue { get; set; }
    }

    public class SaturationResourceDTO
    {
        /// <summary>cpu | memory | disk | threadPool | crawlQueue</summary>
        public string Key { get; set; }

        public string Status { get; set; }

        /// <summary>What the light is judged on: the window average for cpu, memory and threadPool; the latest reading for disk and crawlQueue (late products).</summary>
        public double? Value { get; set; }

        /// <summary>The latest reading.</summary>
        public double? Current { get; set; }

        /// <summary>Highest reading in the window.</summary>
        public double? Max { get; set; }

        public double Warn { get; set; }
        public double Critical { get; set; }

        /// <summary>host (the whole machine), process (this backend only, when the machine gives no figure) or database.</summary>
        public string Source { get; set; }
    }

    public class ProcessStatsDTO
    {
        public double? CpuPercent { get; set; }
        public long WorkingSetBytes { get; set; }
        public long GcHeapBytes { get; set; }
        public int ThreadPoolThreads { get; set; }
        public long ThreadPoolQueue { get; set; }
    }

    public class HostStatsDTO
    {
        public int ProcessorCount { get; set; }
        public double? CpuPercent { get; set; }
        public long? MemoryTotalBytes { get; set; }
        public long? MemoryUsedBytes { get; set; }
        public long? DiskTotalBytes { get; set; }
        public long? DiskFreeBytes { get; set; }
    }

    public class CrawlQueueDTO
    {
        public DateTimeOffset At { get; set; }

        /// <summary>Products the crawler visits (tracked, scheduled, still listed by the store).</summary>
        public int Tracked { get; set; }

        /// <summary>Their check time has come.</summary>
        public int Due { get; set; }

        /// <summary>More than 15 minutes past their check time.</summary>
        public int Overdue { get; set; }
    }

    /// <summary>One minute of the charts. Request figures are null before the server started: not measured is not zero.</summary>
    public class GoldenSignalsMinuteDTO
    {
        public DateTimeOffset Minute { get; set; }
        public bool Collected { get; set; }

        /// <summary>The current minute, still filling up.</summary>
        public bool Partial { get; set; }

        public int? Requests { get; set; }
        public int? Success { get; set; }
        public int? ClientErrors { get; set; }
        public int? ServerErrors { get; set; }
        public double? ErrorRatePercent { get; set; }
        public int? MaxInFlight { get; set; }

        public int ApiCount { get; set; }
        public double? P50 { get; set; }
        public double? P95 { get; set; }
        public double? P99 { get; set; }

        public int FailedCount { get; set; }
        public double? FailedP50 { get; set; }
        public double? FailedP95 { get; set; }
        public double? FailedP99 { get; set; }

        public int ExternalCount { get; set; }
        public double? ExternalP50 { get; set; }
        public double? ExternalP95 { get; set; }
        public double? ExternalP99 { get; set; }

        /// <summary>Averages of the readings in this minute (%); the max fields are the highest reading.</summary>
        public double? HostCpu { get; set; }
        public double? HostCpuMax { get; set; }
        public double? ProcessCpu { get; set; }
        public double? HostMemory { get; set; }
        public double? ProcessMemory { get; set; }
        public double? ThreadPoolQueue { get; set; }
        public double? ThreadPoolQueueMax { get; set; }
        public int? CrawlDue { get; set; }
        public int? CrawlOverdue { get; set; }
    }

    /// <summary>One route over the last 60 minutes; latency covers every outcome (what visitors of the route waited).</summary>
    public class RouteSignalsDTO
    {
        public string Route { get; set; }
        public bool External { get; set; }
        public int Requests { get; set; }
        public int ClientErrors { get; set; }
        public int ServerErrors { get; set; }
        public double? ErrorRatePercent { get; set; }
        public double? P50 { get; set; }
        public double? P95 { get; set; }
        public double? P99 { get; set; }
        public double? Max { get; set; }
    }
}
