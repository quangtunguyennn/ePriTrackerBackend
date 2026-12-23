using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Monitoring;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class SaturationTests
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        private static SystemSample Cpu(DateTimeOffset at, double hostCpu, long threadPoolQueue = 0)
            => new(at, hostCpu, 1, 1_000, 500, 100, 50, threadPoolQueue, 4, 2, 1_000, 400);

        [Fact]
        public void Readings_AreAveragedPerMinute_WithTheHighestKept()
        {
            var metrics = new SaturationMetrics();
            metrics.Record(Cpu(Now, 20, threadPoolQueue: 0));
            metrics.Record(Cpu(Now.AddSeconds(15), 40, threadPoolQueue: 6));
            metrics.Record(Cpu(Now.AddMinutes(1), 60));

            var snapshot = metrics.Snapshot(5, Now.AddMinutes(1));

            Assert.Equal(60, snapshot.Minutes.Count);
            var first = snapshot.Minutes[^2];
            Assert.Equal(Now, first.Minute);
            Assert.Equal(30, first.HostCpu.Average);
            Assert.Equal(40, first.HostCpu.Max);
            Assert.Equal(3, first.ThreadPoolQueue.Average);
            Assert.Equal(50, first.HostMemory.Average);     // 500 of 1000
            Assert.Equal(10, first.ProcessMemory.Average);  // 100 of 1000
            Assert.Equal(60, snapshot.Minutes[^1].HostCpu.Average);
            Assert.Equal(Gauge.None, snapshot.Minutes[^3].HostCpu);

            // The window averages every reading in it, not the minute averages
            Assert.Equal(40, snapshot.Window.HostCpu.Average);
            Assert.Equal(60, snapshot.Window.HostCpu.Max);
            Assert.Equal(60, snapshot.Latest.HostCpuPercent);
            Assert.Equal(60, snapshot.Latest.DiskUsedPercent);
        }

        [Fact]
        public void ReadingsOlderThanTheWindow_LeaveTheWindow_ButStayInTheChart()
        {
            var metrics = new SaturationMetrics();
            metrics.Record(Cpu(Now, 90));
            metrics.Record(Cpu(Now.AddMinutes(10), 10));

            var snapshot = metrics.Snapshot(5, Now.AddMinutes(10));

            Assert.Equal(10, snapshot.Window.HostCpu.Average);
            Assert.Equal(90, snapshot.Minutes[^11].HostCpu.Average);
        }

        [Fact]
        public void CrawlQueue_DueAndOverdue_UseTheMonitoringTabsRule()
        {
            var times = new[]
            {
                Now.AddHours(1),                       // not yet
                Now,                                   // due now
                Now.AddMinutes(-15),                   // due, exactly 15 minutes: not late yet
                Now.AddMinutes(-15).AddSeconds(-1),    // late
                Now.AddDays(-2),                       // late
            };

            Assert.Equal(new CrawlQueueSample(Now, Tracked: 5, Due: 4, Overdue: 2), CrawlQueue.Count(times, Now));
        }

        [Fact]
        public async Task Sampler_CountsTheCrawlQueueOnceAMinute_FromTheRealQuery()
        {
            using var db = new TestDb();
            var clock = new ManualClock(Now);
            var user = db.AddUser("monitor@test.vn");

            Product Tracked(string link, DateTimeOffset nextCrawlAt, bool delisted = false)
            {
                var product = db.AddProduct(link);
                product.NextCrawlAt = nextCrawlAt;
                db.Track(user, product);
                product.IsDelisted = delisted;
                db.Context.SaveChanges();
                return product;
            }

            Tracked("https://tiki.vn/late-p1.html", Now.AddMinutes(-20));
            Tracked("https://tiki.vn/due-p2.html", Now.AddMinutes(-5));
            Tracked("https://tiki.vn/later-p3.html", Now.AddHours(1));
            Tracked("https://tiki.vn/gone-p4.html", Now.AddDays(-1), delisted: true); // removed by the store: no longer crawled
            var nobody = db.AddProduct("https://tiki.vn/nobody-p5.html");             // nobody tracks it
            nobody.NextCrawlAt = Now.AddDays(-1);
            db.Context.SaveChanges();

            using var services = new ServiceCollection()
                .AddScoped(_ => db.Fresh())
                .AddScoped<IAdminRepository, AdminRepository>()
                .BuildServiceProvider();
            var metrics = new SaturationMetrics();
            var sampler = new SaturationSampler(metrics, services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new GoldenSignalsOptions()), NullLogger<SaturationSampler>.Instance, clock);

            await sampler.SampleOnceAsync(CancellationToken.None);

            var first = metrics.Snapshot(5, clock.GetUtcNow());
            Assert.Equal(new CrawlQueueSample(Now, Tracked: 3, Due: 2, Overdue: 1), first.LatestCrawlQueue);
            Assert.NotNull(first.Latest);
            Assert.True(first.Latest.ProcessWorkingSetBytes > 0);
            Assert.True(first.Latest.ThreadPoolThreads > 0);
            Assert.Null(first.Latest.ProcessCpuPercent); // the first reading has nothing to compare with

            // Another product becomes late: 15 s later the queue is not counted again, a minute later it is
            Tracked("https://tiki.vn/late2-p6.html", Now.AddMinutes(-30));
            clock.Advance(TimeSpan.FromSeconds(15));
            await sampler.SampleOnceAsync(CancellationToken.None);
            var second = metrics.Snapshot(5, clock.GetUtcNow());
            Assert.Equal(1, second.LatestCrawlQueue.Overdue);
            Assert.NotNull(second.Latest.ProcessCpuPercent); // CPU figures are read on every round

            clock.Advance(TimeSpan.FromSeconds(45));
            await sampler.SampleOnceAsync(CancellationToken.None);
            var later = metrics.Snapshot(5, clock.GetUtcNow()).LatestCrawlQueue;
            Assert.Equal(4, later.Tracked);
            Assert.Equal(3, later.Due);
            Assert.Equal(2, later.Overdue);
        }
    }
}
