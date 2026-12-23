using ePriTrackerBackend.Models.DTOs;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>Ordered from "nothing to judge" to the worst, so the overall light is simply the highest value.</summary>
    public enum SignalStatus
    {
        Unknown,
        Good,
        Warning,
        Critical,
    }

    /// <summary>Green / amber / red rules of the golden signals, as plain functions so every threshold is easy to test.</summary>
    public static class SignalRules
    {
        /// <summary>Amber from <paramref name="warn"/>, red from <paramref name="critical"/> (both inclusive); unknown without a value.</summary>
        public static SignalStatus ByThreshold(double? value, double warn, double critical)
            => value is not double v ? SignalStatus.Unknown
                : v >= critical ? SignalStatus.Critical
                : v >= warn ? SignalStatus.Warning
                : SignalStatus.Good;

        /// <summary>p95 of successful API requests; unknown while there are too few requests for a p95 to mean anything.</summary>
        public static SignalStatus Latency(LatencySummary api, GoldenSignalsOptions options)
            => api.Count < Math.Max(1, options.LatencyMinRequests)
                ? SignalStatus.Unknown
                : ByThreshold(api.P95, options.LatencyWarnMs, options.LatencyCriticalMs);

        /// <summary>Share of 5xx answers; red also needs a minimum number of them, so one failure among few requests is only amber.</summary>
        public static SignalStatus Errors(int serverErrors, int requests, GoldenSignalsOptions options)
        {
            if (requests <= 0) return SignalStatus.Unknown;

            double percent = 100.0 * serverErrors / requests;
            if (serverErrors >= Math.Max(1, options.ErrorCriticalMinCount) && percent >= options.ErrorRateCriticalPercent) return SignalStatus.Critical;
            if (serverErrors > 0 && percent >= options.ErrorRateWarnPercent) return SignalStatus.Warning;
            return SignalStatus.Good;
        }

        /// <summary>Late products that make the crawl queue red: the minimum count, or the share of tracked products if that is more.</summary>
        public static int CrawlOverdueCriticalCount(int tracked, GoldenSignalsOptions options)
            => Math.Max(Math.Max(1, options.CrawlOverdueCriticalMin), (int)Math.Ceiling(tracked * options.CrawlOverdueCriticalPercent / 100.0));

        public static SignalStatus CrawlQueue(CrawlQueueSample queue, GoldenSignalsOptions options)
        {
            if (queue == null) return SignalStatus.Unknown;
            if (queue.Overdue >= CrawlOverdueCriticalCount(queue.Tracked, options)) return SignalStatus.Critical;
            return queue.Overdue >= Math.Max(1, options.CrawlOverdueWarn) ? SignalStatus.Warning : SignalStatus.Good;
        }

        /// <summary>The worst status that could be judged; unknown only when none could.</summary>
        public static SignalStatus Worst(IEnumerable<SignalStatus> statuses)
            => statuses.DefaultIfEmpty(SignalStatus.Unknown).Max();

        public static string ToApi(this SignalStatus status) => status switch
        {
            SignalStatus.Good => "good",
            SignalStatus.Warning => "warning",
            SignalStatus.Critical => "critical",
            _ => "unknown",
        };
    }

    public interface IGoldenSignalsService
    {
        GoldenSignalsDTO GetSnapshot();
    }

    /// <summary>Puts request metrics, saturation readings and thresholds together for the Golden Signals tab. No database access.</summary>
    public sealed class GoldenSignalsService : IGoldenSignalsService
    {
        private readonly RequestMetrics _requests;
        private readonly SaturationMetrics _saturation;
        private readonly GoldenSignalsOptions _options;
        private readonly TimeProvider _time;

        public GoldenSignalsService(
            RequestMetrics requests,
            SaturationMetrics saturation,
            IOptions<GoldenSignalsOptions> options,
            TimeProvider timeProvider = null)
        {
            _requests = requests ?? throw new ArgumentNullException(nameof(requests));
            _saturation = saturation ?? throw new ArgumentNullException(nameof(saturation));
            _options = options?.Value ?? new GoldenSignalsOptions();
            _time = timeProvider ?? TimeProvider.System;
        }

        public GoldenSignalsDTO GetSnapshot()
        {
            var options = _options;
            var now = _time.GetUtcNow();
            var requests = _requests.Snapshot(options.WindowMinutes, now);
            var saturation = _saturation.Snapshot(options.WindowMinutes, now); // same "now": the two minute lists line up

            var window = requests.Window.Totals;
            var hour = requests.Hour.Totals;

            var latencyStatus = SignalRules.Latency(window.Api, options);
            var errorStatus = SignalRules.Errors(window.ServerErrors, window.Requests, options);
            var resources = Resources(saturation, options);
            var saturationStatus = SignalRules.Worst(resources.Select(r => r.Status));

            var peak = requests.Minutes
                .Where(m => m.Collected && m.Totals.Requests > 0)
                .OrderByDescending(m => m.Totals.Requests)
                .ThenByDescending(m => m.Minute)
                .FirstOrDefault();

            var latest = saturation.Latest;
            var queue = saturation.LatestCrawlQueue;

            return new GoldenSignalsDTO
            {
                GeneratedAt = now,
                CollectingSince = requests.StartedAt,
                WindowMinutes = Math.Clamp(options.WindowMinutes, 1, RequestMetrics.HistoryMinutes),
                SampleIntervalSeconds = options.SampleIntervalSeconds,
                Overall = SignalRules.Worst(new[] { latencyStatus, errorStatus, saturationStatus }).ToApi(),

                Latency = new LatencySignalDTO
                {
                    Status = latencyStatus.ToApi(),
                    Successful = Summary(window.Api),
                    Failed = Summary(window.Failed),
                    External = Summary(window.External),
                    SuccessfulHour = Summary(hour.Api),
                    FailedHour = Summary(hour.Failed),
                    ExternalHour = Summary(hour.External),
                    WarnMs = options.LatencyWarnMs,
                    CriticalMs = options.LatencyCriticalMs,
                    MinRequests = Math.Max(1, options.LatencyMinRequests),
                },

                Traffic = new TrafficSignalDTO
                {
                    RequestsPerMinute = Math.Round(window.Requests / Math.Max(1, requests.Window.Minutes), 1),
                    Requests = window.Requests,
                    HourRequestsPerMinute = Math.Round(hour.Requests / Math.Max(1, requests.Hour.Minutes), 1),
                    HourRequests = hour.Requests,
                    PeakRequestsPerMinute = peak?.Totals.Requests ?? 0,
                    PeakMinute = peak?.Minute,
                    InFlight = requests.InFlight,
                    MaxInFlight = window.MaxInFlight,
                },

                Errors = new ErrorSignalDTO
                {
                    Status = errorStatus.ToApi(),
                    RatePercent = Percent(window.ServerErrors, window.Requests),
                    ServerErrors = window.ServerErrors,
                    ClientErrors = window.ClientErrors,
                    Requests = window.Requests,
                    HourRatePercent = Percent(hour.ServerErrors, hour.Requests),
                    HourServerErrors = hour.ServerErrors,
                    HourClientErrors = hour.ClientErrors,
                    HourRequests = hour.Requests,
                    WarnPercent = options.ErrorRateWarnPercent,
                    CriticalPercent = options.ErrorRateCriticalPercent,
                    CriticalMinErrors = Math.Max(1, options.ErrorCriticalMinCount),
                },

                Saturation = new SaturationSignalDTO
                {
                    Status = saturationStatus.ToApi(),
                    Resources = resources.Select(r => r.Resource).ToList(),
                    SampledAt = latest?.At,
                    Process = latest == null ? null : new ProcessStatsDTO
                    {
                        CpuPercent = Round(latest.ProcessCpuPercent),
                        WorkingSetBytes = latest.ProcessWorkingSetBytes,
                        GcHeapBytes = latest.GcHeapBytes,
                        ThreadPoolThreads = latest.ThreadPoolThreads,
                        ThreadPoolQueue = latest.ThreadPoolQueue,
                    },
                    Host = latest == null ? null : new HostStatsDTO
                    {
                        ProcessorCount = latest.ProcessorCount,
                        CpuPercent = Round(latest.HostCpuPercent),
                        MemoryTotalBytes = latest.HostMemoryTotalBytes,
                        MemoryUsedBytes = latest.HostMemoryUsedBytes,
                        DiskTotalBytes = latest.DiskTotalBytes,
                        DiskFreeBytes = latest.DiskFreeBytes,
                    },
                    CrawlQueue = queue == null ? null : new CrawlQueueDTO { At = queue.At, Tracked = queue.Tracked, Due = queue.Due, Overdue = queue.Overdue },
                },

                Minutes = requests.Minutes.Select((minute, i) => Minute(minute, saturation.Minutes[i])).ToList(),
                Routes = requests.Routes.Select(Route).ToList(),
            };
        }

        private static List<(SignalStatus Status, SaturationResourceDTO Resource)> Resources(SaturationSnapshot saturation, GoldenSignalsOptions options)
        {
            var latest = saturation.Latest;
            var window = saturation.Window;

            // CPU of the whole machine: the database and the crawler's Chromium compete with the API for it.
            // This process alone only when the machine gives no figure.
            bool hostCpu = window.HostCpu.Average != null;
            var cpu = hostCpu ? window.HostCpu : window.ProcessCpu;

            var queue = saturation.LatestCrawlQueue;
            var queueStatus = SignalRules.CrawlQueue(queue, options);

            return new List<(SignalStatus, SaturationResourceDTO)>
            {
                Resource("cpu", cpu.Average, hostCpu ? latest?.HostCpuPercent : latest?.ProcessCpuPercent, cpu.Max,
                    options.CpuWarnPercent, options.CpuCriticalPercent, hostCpu ? "host" : "process"),
                Resource("memory", window.HostMemory.Average, latest?.HostMemoryPercent, window.HostMemory.Max,
                    options.MemoryWarnPercent, options.MemoryCriticalPercent, "host"),
                Resource("disk", latest?.DiskUsedPercent, latest?.DiskUsedPercent, null, // changes slowly: the latest reading
                    options.DiskWarnPercent, options.DiskCriticalPercent, "host"),
                Resource("threadPool", window.ThreadPoolQueue.Average, latest?.ThreadPoolQueue, window.ThreadPoolQueue.Max,
                    options.ThreadPoolQueueWarn, options.ThreadPoolQueueCritical, "process"),
                (queueStatus, new SaturationResourceDTO
                {
                    Key = "crawlQueue",
                    Status = queueStatus.ToApi(),
                    Value = queue?.Overdue,
                    Current = queue?.Overdue,
                    Max = window.CrawlOverdue.Max,
                    Warn = Math.Max(1, options.CrawlOverdueWarn),
                    Critical = SignalRules.CrawlOverdueCriticalCount(queue?.Tracked ?? 0, options),
                    Source = queue == null ? null : "database",
                }),
            };
        }

        private static (SignalStatus, SaturationResourceDTO) Resource(
            string key, double? value, double? current, double? max, double warn, double critical, string source)
        {
            var status = SignalRules.ByThreshold(value, warn, critical);
            return (status, new SaturationResourceDTO
            {
                Key = key,
                Status = status.ToApi(),
                Value = Round(value),
                Current = Round(current),
                Max = Round(max),
                Warn = warn,
                Critical = critical,
                Source = value == null ? null : source,
            });
        }

        private static GoldenSignalsMinuteDTO Minute(RequestMinute minute, SaturationMinute saturation)
        {
            var t = minute.Totals;
            return new GoldenSignalsMinuteDTO
            {
                Minute = minute.Minute,
                Collected = minute.Collected,
                Partial = minute.Partial,
                Requests = minute.Collected ? t.Requests : null,
                Success = minute.Collected ? t.Success : null,
                ClientErrors = minute.Collected ? t.ClientErrors : null,
                ServerErrors = minute.Collected ? t.ServerErrors : null,
                ErrorRatePercent = Percent(t.ServerErrors, t.Requests),
                MaxInFlight = minute.Collected ? t.MaxInFlight : null,

                ApiCount = t.Api.Count,
                P50 = Round(t.Api.P50),
                P95 = Round(t.Api.P95),
                P99 = Round(t.Api.P99),
                FailedCount = t.Failed.Count,
                FailedP50 = Round(t.Failed.P50),
                FailedP95 = Round(t.Failed.P95),
                FailedP99 = Round(t.Failed.P99),
                ExternalCount = t.External.Count,
                ExternalP50 = Round(t.External.P50),
                ExternalP95 = Round(t.External.P95),
                ExternalP99 = Round(t.External.P99),

                HostCpu = Round(saturation.HostCpu.Average),
                HostCpuMax = Round(saturation.HostCpu.Max),
                ProcessCpu = Round(saturation.ProcessCpu.Average),
                HostMemory = Round(saturation.HostMemory.Average),
                ProcessMemory = Round(saturation.ProcessMemory.Average),
                ThreadPoolQueue = Round(saturation.ThreadPoolQueue.Average),
                ThreadPoolQueueMax = Round(saturation.ThreadPoolQueue.Max),
                CrawlDue = saturation.CrawlDue.Max is double due ? (int)Math.Round(due) : null,
                CrawlOverdue = saturation.CrawlOverdue.Max is double overdue ? (int)Math.Round(overdue) : null,
            };
        }

        private static RouteSignalsDTO Route(RouteTotals route) => new()
        {
            Route = route.Route,
            External = route.External,
            Requests = route.Requests,
            ClientErrors = route.ClientErrors,
            ServerErrors = route.ServerErrors,
            ErrorRatePercent = Percent(route.ServerErrors, route.Requests),
            P50 = Round(route.Latency.P50),
            P95 = Round(route.Latency.P95),
            P99 = Round(route.Latency.P99),
            Max = Round(route.Latency.Max),
        };

        private static LatencySummaryDTO Summary(LatencySummary summary) => new()
        {
            Count = summary.Count,
            P50 = Round(summary.P50),
            P95 = Round(summary.P95),
            P99 = Round(summary.P99),
            Max = Round(summary.Max),
            Mean = Round(summary.Mean),
        };

        private static double? Percent(int part, int total) => total > 0 ? Math.Round(100.0 * part / total, 2) : null;

        private static double? Round(double? value) => value is double v ? Math.Round(v, 1) : null;
    }
}
