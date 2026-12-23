using ePriTrackerBackend.Services.Monitoring;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class LatencyHistogramTests
    {
        [Fact]
        public void Empty_HasNoPercentiles()
        {
            var histogram = new LatencyHistogram();

            Assert.Equal(0, histogram.Count);
            Assert.Null(histogram.Percentile(0.95));
        }

        [Fact]
        public void OneRequest_ReadsAsExactlyItsOwnLatency()
        {
            var histogram = new LatencyHistogram();
            histogram.Add(37);

            // Without the min/max clamp the interpolation would give a value inside the (25, 50] bucket instead of 37
            Assert.Equal(37, histogram.Percentile(0.50));
            Assert.Equal(37, histogram.Percentile(0.95));
            Assert.Equal(37, histogram.Percentile(0.99));
        }

        [Fact]
        public void EvenlySpreadValues_GiveTheExpectedPercentiles()
        {
            var histogram = new LatencyHistogram();
            for (int ms = 1; ms <= 100; ms++) histogram.Add(ms);

            Assert.Equal(50, histogram.Percentile(0.50)!.Value, 6);
            Assert.Equal(95, histogram.Percentile(0.95)!.Value, 6);
            Assert.Equal(99, histogram.Percentile(0.99)!.Value, 6);
            Assert.Equal(100, histogram.MaxMs);
            Assert.Equal(1, histogram.MinMs);
        }

        [Fact]
        public void SameValueManyTimes_StaysThatValue()
        {
            var histogram = new LatencyHistogram();
            for (int i = 0; i < 10; i++) histogram.Add(30);

            Assert.Equal(30, histogram.Percentile(0.50));
            Assert.Equal(30, histogram.Percentile(0.99));
        }

        [Fact]
        public void ValueOnABound_CountsInThatBucket_SoThresholdsAreExact()
        {
            // 800 ms is a bound and the default warning threshold: 20 requests of exactly 800 ms must read 800, not more
            var histogram = new LatencyHistogram();
            for (int i = 0; i < 20; i++) histogram.Add(800);

            Assert.Equal(800, histogram.Percentile(0.95));
        }

        [Fact]
        public void SlowerThanTheLastBound_UsesTheRealMaximum()
        {
            var histogram = new LatencyHistogram();
            histogram.Add(10);
            histogram.Add(90_000);

            // The overflow bucket has no upper bound of its own: it ends at the slowest request seen
            Assert.InRange(histogram.Percentile(0.99)!.Value, 60_000, 90_000);
            Assert.Equal(90_000, histogram.Percentile(1.0));
            Assert.Equal(90_000, histogram.MaxMs);
        }

        [Fact]
        public void TailPercentile_LandsInTheSlowRequestsBucket()
        {
            var histogram = new LatencyHistogram();
            for (int i = 0; i < 19; i++) histogram.Add(20);
            histogram.Add(1_200);

            // 19 fast + 1 slow: p50 stays among the fast requests (within their 10–25 ms bucket, from the 20 ms minimum),
            // p99 is inside the slow request's (1000, 1500] bucket, capped by the 1200 ms maximum
            Assert.InRange(histogram.Percentile(0.50)!.Value, 20, 25);
            Assert.InRange(histogram.Percentile(0.99)!.Value, 1_000, 1_200);
        }

        [Fact]
        public void Merge_EqualsRecordingEverythingInOne()
        {
            var a = new LatencyHistogram();
            var b = new LatencyHistogram();
            var all = new LatencyHistogram();
            foreach (var ms in new[] { 3, 40, 120, 700 }) { a.Add(ms); all.Add(ms); }
            foreach (var ms in new[] { 9, 2_500, 15 }) { b.Add(ms); all.Add(ms); }

            a.Merge(b);

            Assert.Equal(all.Count, a.Count);
            Assert.Equal(all.MinMs, a.MinMs);
            Assert.Equal(all.MaxMs, a.MaxMs);
            Assert.Equal(all.SumMs, a.SumMs);
            foreach (var q in new[] { 0.5, 0.9, 0.95, 0.99 }) Assert.Equal(all.Percentile(q), a.Percentile(q));
        }

        [Fact]
        public void Reset_EmptiesTheHistogram()
        {
            var histogram = new LatencyHistogram();
            histogram.Add(100);

            histogram.Reset();
            histogram.Add(7);

            Assert.Equal(1, histogram.Count);
            Assert.Equal(7, histogram.Percentile(0.99));
        }

        [Fact]
        public void NegativeOrNaN_CountsAsZero()
        {
            var histogram = new LatencyHistogram();
            histogram.Add(-5);
            histogram.Add(double.NaN);

            Assert.Equal(2, histogram.Count);
            Assert.Equal(0, histogram.Percentile(0.99));
        }
    }
}
