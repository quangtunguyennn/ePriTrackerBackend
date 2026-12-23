using ePriTrackerBackend.Services.Monitoring;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class GoldenSignalsServiceTests
    {
        private static readonly GoldenSignalsOptions Defaults = new();
        private static readonly DateTimeOffset Start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        private static SystemSample Sample(DateTimeOffset at, double? hostCpu = 20, double processCpu = 3, double memoryPercent = 60,
            long threadPoolQueue = 0, double diskPercent = 50)
            => new(at, hostCpu, processCpu,
                HostMemoryTotalBytes: 1_000_000_000, HostMemoryUsedBytes: (long)(memoryPercent * 10_000_000),
                ProcessWorkingSetBytes: 200_000_000, GcHeapBytes: 80_000_000,
                ThreadPoolQueue: threadPoolQueue, ThreadPoolThreads: 8, ProcessorCount: 2,
                DiskTotalBytes: 100_000_000_000, DiskFreeBytes: (long)((100 - diskPercent) * 1_000_000_000));

        // ---------- Rules ----------

        [Theory]
        [InlineData(799.9, SignalStatus.Good)]
        [InlineData(800.0, SignalStatus.Warning)]  // thresholds are inclusive
        [InlineData(1999.9, SignalStatus.Warning)]
        [InlineData(2000.0, SignalStatus.Critical)]
        [InlineData(null, SignalStatus.Unknown)]
        public void ByThreshold(double? value, SignalStatus expected)
            => Assert.Equal(expected, SignalRules.ByThreshold(value, 800, 2000));

        [Fact]
        public void Latency_GreyWithTooFewRequests_ThenJudgedOnP95()
        {
            Assert.Equal(SignalStatus.Unknown, SignalRules.Latency(new LatencySummary(4, 100, 3_000, 3_000, 3_000, 900), Defaults));
            Assert.Equal(SignalStatus.Critical, SignalRules.Latency(new LatencySummary(5, 100, 3_000, 3_000, 3_000, 900), Defaults));
            Assert.Equal(SignalStatus.Good, SignalRules.Latency(new LatencySummary(50, 20, 120, 300, 310, 40), Defaults));
        }

        [Theory]
        [InlineData(0, 0, SignalStatus.Unknown)]   // no requests: nothing to judge
        [InlineData(0, 50, SignalStatus.Good)]
        [InlineData(1, 200, SignalStatus.Good)]    // 0.5 %
        [InlineData(1, 50, SignalStatus.Warning)]  // 2 %
        [InlineData(2, 10, SignalStatus.Warning)]  // 20 %, but red needs at least 3 errors
        [InlineData(3, 10, SignalStatus.Critical)] // 30 %
        [InlineData(3, 1000, SignalStatus.Good)]   // 0.3 %
        [InlineData(10, 150, SignalStatus.Critical)] // 6.7 %
        public void Errors(int serverErrors, int requests, SignalStatus expected)
            => Assert.Equal(expected, SignalRules.Errors(serverErrors, requests, Defaults));

        [Theory]
        [InlineData(7, 0, SignalStatus.Good)]
        [InlineData(7, 1, SignalStatus.Warning)]
        [InlineData(7, 5, SignalStatus.Critical)]   // the minimum of 5 is above 25 % of 7
        [InlineData(40, 9, SignalStatus.Warning)]   // 25 % of 40 = 10
        [InlineData(40, 10, SignalStatus.Critical)]
        public void CrawlQueue(int tracked, int overdue, SignalStatus expected)
            => Assert.Equal(expected, SignalRules.CrawlQueue(new CrawlQueueSample(Start, tracked, overdue, overdue), Defaults));

        [Fact]
        public void CrawlQueue_NotCountedYet_IsUnknown() => Assert.Equal(SignalStatus.Unknown, SignalRules.CrawlQueue(null!, Defaults));

        [Fact]
        public void Worst_IgnoresUnknown_UnlessNothingElse()
        {
            Assert.Equal(SignalStatus.Good, SignalRules.Worst(new[] { SignalStatus.Unknown, SignalStatus.Good }));
            Assert.Equal(SignalStatus.Critical, SignalRules.Worst(new[] { SignalStatus.Good, SignalStatus.Critical, SignalStatus.Warning }));
            Assert.Equal(SignalStatus.Unknown, SignalRules.Worst(new[] { SignalStatus.Unknown }));
            Assert.Equal(SignalStatus.Unknown, SignalRules.Worst(Array.Empty<SignalStatus>()));
        }

        // ---------- Snapshot ----------

        private readonly ManualClock _clock = new(Start);
        private readonly RequestMetrics _requests;
        private readonly SaturationMetrics _saturation = new();
        private readonly GoldenSignalsService _service;

        public GoldenSignalsServiceTests()
        {
            _requests = new RequestMetrics(_clock);
            _service = new GoldenSignalsService(_requests, _saturation, Options.Create(new GoldenSignalsOptions()), _clock);
        }

        [Fact]
        public void Snapshot_JudgesEachSignal_AndLinesUpTheMinutes()
        {
            _clock.Advance(TimeSpan.FromMinutes(3)); // 12:03
            for (int i = 0; i < 10; i++) _requests.Record("GET /api/product/all/paged", 200, 40, false);
            _requests.Record("POST /api/product/add", 200, 9_000, true);     // slow, but it waits on the store
            _requests.Record("GET /api/product/all/paged", 500, 15, false);  // 1 of 12 = 8.33 % → amber (red needs 3 errors)
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: 35));
            _saturation.RecordCrawlQueue(new CrawlQueueSample(_clock.GetUtcNow(), Tracked: 7, Due: 1, Overdue: 0));

            var dto = _service.GetSnapshot();

            Assert.Equal("good", dto.Latency.Status);              // the 9 s store fetch does not count
            Assert.Equal(40, dto.Latency.Successful.P95);
            Assert.Equal(10, dto.Latency.Successful.Count);
            Assert.Equal(1, dto.Latency.External.Count);
            Assert.Equal(9_000, dto.Latency.External.P95);
            Assert.Equal(1, dto.Latency.Failed.Count);

            Assert.Equal("warning", dto.Errors.Status);
            Assert.Equal(8.33, dto.Errors.RatePercent);
            Assert.Equal("good", dto.Saturation.Status);
            Assert.Equal("warning", dto.Overall);                  // the worst light

            Assert.Equal("info", dto.Traffic.Status);              // traffic is demand: no threshold
            Assert.Equal(12, dto.Traffic.Requests);
            Assert.Equal(4.0, dto.Traffic.RequestsPerMinute);      // 12 requests in the 3 minutes since the start
            Assert.Equal(12, dto.Traffic.PeakRequestsPerMinute);
            Assert.Equal(Start, dto.CollectingSince);

            Assert.Equal(60, dto.Minutes.Count);
            var current = dto.Minutes[^1];
            Assert.True(current.Partial);
            Assert.Equal(12, current.Requests);
            Assert.Equal(1, current.ServerErrors);
            Assert.Equal(35, current.HostCpu);                     // request and saturation figures of the same minute
            Assert.Equal(60, current.HostMemory);
            Assert.Equal(20, current.ProcessMemory);
            Assert.Equal(0, current.CrawlOverdue);
            Assert.Equal(0, dto.Minutes[^2].Requests);             // 12:02 – running, no requests
            Assert.Null(dto.Minutes[^5].Requests);                 // 11:59 – before the start: not measured
            Assert.Null(dto.Minutes[^2].HostCpu);                  // no reading in that minute

            Assert.Equal(new[] { "cpu", "memory", "disk", "threadPool", "crawlQueue" }, dto.Saturation.Resources.Select(r => r.Key));
            Assert.Equal("GET /api/product/all/paged", dto.Routes[0].Route);
            Assert.Equal(11, dto.Routes[0].Requests);
            Assert.Equal(7, dto.Saturation.CrawlQueue.Tracked);
        }

        [Fact]
        public void Saturation_RedCpu_MakesTheOverallRed_EvenWithoutTraffic()
        {
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: 95));

            var dto = _service.GetSnapshot();

            var cpu = dto.Saturation.Resources.Single(r => r.Key == "cpu");
            Assert.Equal("critical", cpu.Status);
            Assert.Equal("host", cpu.Source);
            Assert.Equal(95, cpu.Value);
            Assert.Equal("critical", dto.Saturation.Status);
            Assert.Equal("unknown", dto.Latency.Status);
            Assert.Equal("unknown", dto.Errors.Status);
            Assert.Equal("critical", dto.Overall);
        }

        [Fact]
        public void Saturation_JudgedOnTheWindowAverage_NotOneSpike()
        {
            // A crawler start can spike the CPU for a few seconds; the light looks at the average of the window
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: 96));
            _clock.Advance(TimeSpan.FromSeconds(15));
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: 20));
            _clock.Advance(TimeSpan.FromSeconds(15));
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: 22));

            var cpu = _service.GetSnapshot().Saturation.Resources.Single(r => r.Key == "cpu");

            Assert.Equal("good", cpu.Status);
            Assert.Equal(46, cpu.Value);
            Assert.Equal(96, cpu.Max);
            Assert.Equal(22, cpu.Current);
        }

        [Fact]
        public void NoHostCpuFigure_FallsBackToTheProcess()
        {
            _saturation.Record(Sample(_clock.GetUtcNow(), hostCpu: null, processCpu: 12));

            var cpu = _service.GetSnapshot().Saturation.Resources.Single(r => r.Key == "cpu");

            Assert.Equal("process", cpu.Source);
            Assert.Equal(12, cpu.Value);
            Assert.Equal("good", cpu.Status);
        }

        [Fact]
        public void NothingMeasuredYet_EverythingUnknown()
        {
            var dto = _service.GetSnapshot();

            Assert.Equal("unknown", dto.Overall);
            Assert.All(dto.Saturation.Resources, r => Assert.Equal("unknown", r.Status));
            Assert.Null(dto.Saturation.Process);
            Assert.Null(dto.Saturation.CrawlQueue);
            Assert.Equal(0, dto.Traffic.PeakRequestsPerMinute);
            Assert.Null(dto.Traffic.PeakMinute);
        }
    }
}
