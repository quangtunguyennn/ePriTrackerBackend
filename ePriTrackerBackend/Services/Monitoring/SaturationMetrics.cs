using ePriTrackerBackend.Services.Admin;

namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>One reading of the machine and of this process. Host figures are null where the system gives none.</summary>
    public sealed record SystemSample(
        DateTimeOffset At,
        double? HostCpuPercent,
        double? ProcessCpuPercent,
        long? HostMemoryTotalBytes,
        long? HostMemoryUsedBytes,
        long ProcessWorkingSetBytes,
        long GcHeapBytes,
        long ThreadPoolQueue,
        int ThreadPoolThreads,
        int ProcessorCount,
        long? DiskTotalBytes,
        long? DiskFreeBytes)
    {
        public double? HostMemoryPercent => HostMemoryTotalBytes is > 0 && HostMemoryUsedBytes is long used
            ? 100.0 * used / HostMemoryTotalBytes.Value
            : null;

        /// <summary>The backend's own memory as a share of the machine's, so it fits on the same 0–100 % axis.</summary>
        public double? ProcessMemoryPercent => HostMemoryTotalBytes is > 0
            ? 100.0 * ProcessWorkingSetBytes / HostMemoryTotalBytes.Value
            : null;

        public double? DiskUsedPercent => DiskTotalBytes is > 0 && DiskFreeBytes is long free
            ? 100.0 * (DiskTotalBytes.Value - free) / DiskTotalBytes.Value
            : null;
    }

    /// <summary>Products the crawler visits (<see cref="Tracked"/>), those whose check time has come (<see cref="Due"/>) and those more than 15 minutes late (<see cref="Overdue"/>).</summary>
    public sealed record CrawlQueueSample(DateTimeOffset At, int Tracked, int Due, int Overdue);

    public static class CrawlQueue
    {
        /// <summary>Same "late" rule as the Scraper Monitoring tab (<see cref="AdminMonitoringService.OverdueAfter"/>).</summary>
        public static CrawlQueueSample Count(IReadOnlyCollection<DateTimeOffset> nextCrawlTimes, DateTimeOffset now)
        {
            int due = 0, overdue = 0;
            foreach (var at in nextCrawlTimes)
            {
                if (at > now) continue;
                due++;
                if (now - at > AdminMonitoringService.OverdueAfter) overdue++;
            }

            return new CrawlQueueSample(now, nextCrawlTimes.Count, due, overdue);
        }
    }

    /// <summary>Average and highest reading over a minute or a window; null when there was no reading.</summary>
    public readonly record struct Gauge(double? Average, double? Max)
    {
        public static readonly Gauge None = new(null, null);
    }

    public sealed record SaturationMinute(
        DateTimeOffset Minute,
        Gauge HostCpu, Gauge ProcessCpu, Gauge HostMemory, Gauge ProcessMemory,
        Gauge ThreadPoolQueue, Gauge CrawlDue, Gauge CrawlOverdue);

    public sealed record SaturationSnapshot(
        SystemSample Latest, CrawlQueueSample LatestCrawlQueue,
        IReadOnlyList<SaturationMinute> Minutes, SaturationMinute Window);

    /// <summary>
    /// Readings of <see cref="SaturationSampler"/> kept per minute for the last hour (average + highest), in memory only,
    /// in the same kind of reused ring as <see cref="RequestMetrics"/>.
    /// </summary>
    public sealed class SaturationMetrics
    {
        private enum Metric { HostCpu, ProcessCpu, HostMemory, ProcessMemory, ThreadPoolQueue, CrawlDue, CrawlOverdue, Count }

        private readonly object _gate = new();
        private readonly Slot[] _ring = new Slot[RequestMetrics.HistoryMinutes + 1];
        private SystemSample _latest;
        private CrawlQueueSample _latestCrawlQueue;

        public SaturationMetrics()
        {
            for (int i = 0; i < _ring.Length; i++) _ring[i] = new Slot();
        }

        public void Record(SystemSample sample)
        {
            lock (_gate)
            {
                var slot = SlotFor(RequestMetrics.MinuteOf(sample.At));
                slot.Add(Metric.HostCpu, sample.HostCpuPercent);
                slot.Add(Metric.ProcessCpu, sample.ProcessCpuPercent);
                slot.Add(Metric.HostMemory, sample.HostMemoryPercent);
                slot.Add(Metric.ProcessMemory, sample.ProcessMemoryPercent);
                slot.Add(Metric.ThreadPoolQueue, sample.ThreadPoolQueue);
                _latest = sample;
            }
        }

        public void RecordCrawlQueue(CrawlQueueSample sample)
        {
            lock (_gate)
            {
                var slot = SlotFor(RequestMetrics.MinuteOf(sample.At));
                slot.Add(Metric.CrawlDue, sample.Due);
                slot.Add(Metric.CrawlOverdue, sample.Overdue);
                _latestCrawlQueue = sample;
            }
        }

        /// <summary>The last 60 minutes aligned with <see cref="RequestMetrics.Snapshot"/> for the same <paramref name="now"/>, plus the last <paramref name="windowMinutes"/> minutes.</summary>
        public SaturationSnapshot Snapshot(int windowMinutes, DateTimeOffset now)
        {
            windowMinutes = Math.Clamp(windowMinutes, 1, RequestMetrics.HistoryMinutes);
            long current = RequestMetrics.MinuteOf(now);
            long first = current - RequestMetrics.HistoryMinutes + 1;

            var minutes = new List<SaturationMinute>(RequestMetrics.HistoryMinutes);
            var window = new Slot();

            lock (_gate)
            {
                for (long m = first; m <= current; m++)
                {
                    var slot = _ring[Index(m)];
                    if (slot.Minute != m)
                    {
                        minutes.Add(Empty(RequestMetrics.MinuteStart(m)));
                        continue;
                    }

                    minutes.Add(slot.ToMinute(RequestMetrics.MinuteStart(m)));
                    if (m > current - windowMinutes) window.Merge(slot);
                }

                return new SaturationSnapshot(
                    _latest, _latestCrawlQueue, minutes,
                    window.ToMinute(RequestMetrics.MinuteStart(current - windowMinutes + 1)));
            }
        }

        private static SaturationMinute Empty(DateTimeOffset minute)
            => new(minute, Gauge.None, Gauge.None, Gauge.None, Gauge.None, Gauge.None, Gauge.None, Gauge.None);

        private int Index(long minute) => (int)(minute % _ring.Length);

        private Slot SlotFor(long minute)
        {
            var slot = _ring[Index(minute)];
            if (slot.Minute < minute) slot.Reset(minute);
            return slot;
        }

        private struct Stat
        {
            public double Sum;
            public double Max;
            public int Count;

            public void Add(double value)
            {
                Max = Count == 0 ? value : Math.Max(Max, value);
                Sum += value;
                Count++;
            }

            public void Merge(Stat other)
            {
                if (other.Count == 0) return;
                Max = Count == 0 ? other.Max : Math.Max(Max, other.Max);
                Sum += other.Sum;
                Count += other.Count;
            }

            public readonly Gauge ToGauge() => Count == 0 ? Gauge.None : new Gauge(Sum / Count, Max);
        }

        private sealed class Slot
        {
            public long Minute = -1;
            private readonly Stat[] _stats = new Stat[(int)Metric.Count];

            public void Reset(long minute)
            {
                Minute = minute;
                Array.Clear(_stats);
            }

            public void Add(Metric metric, double? value)
            {
                if (value is double v && !double.IsNaN(v)) _stats[(int)metric].Add(v);
            }

            public void Merge(Slot other)
            {
                for (int i = 0; i < _stats.Length; i++) _stats[i].Merge(other._stats[i]);
            }

            public SaturationMinute ToMinute(DateTimeOffset minute) => new(
                minute,
                _stats[(int)Metric.HostCpu].ToGauge(),
                _stats[(int)Metric.ProcessCpu].ToGauge(),
                _stats[(int)Metric.HostMemory].ToGauge(),
                _stats[(int)Metric.ProcessMemory].ToGauge(),
                _stats[(int)Metric.ThreadPoolQueue].ToGauge(),
                _stats[(int)Metric.CrawlDue].ToGauge(),
                _stats[(int)Metric.CrawlOverdue].ToGauge());
        }
    }
}
