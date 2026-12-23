namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>
    /// Fixed-bucket latency histogram in milliseconds. Its memory is constant (one counter per bucket) however many requests
    /// it holds. Percentiles are interpolated inside the bucket that holds the rank, as Prometheus' histogram_quantile does,
    /// and kept between the smallest and largest value actually seen, so a single request reads as exactly its own latency.
    /// Not thread-safe: <see cref="RequestMetrics"/> only touches it under its lock.
    /// </summary>
    public sealed class LatencyHistogram
    {
        /// <summary>Bucket upper bounds (ms). 800 and 2000 are bounds on purpose: they are the default latency thresholds.</summary>
        public static readonly double[] UpperBoundsMs =
        {
            5, 10, 25, 50, 75, 100, 150, 250, 400, 600, 800, 1000, 1500, 2000, 3000, 5000, 8000, 12000, 20000, 30000, 60000
        };

        private readonly int[] _counts = new int[UpperBoundsMs.Length + 1]; // the last bucket: slower than 60 s

        public int Count { get; private set; }
        public double MinMs { get; private set; }
        public double MaxMs { get; private set; }
        public double SumMs { get; private set; }

        public void Add(double ms)
        {
            if (double.IsNaN(ms) || ms < 0) ms = 0;

            // A value equal to a bound belongs to that bucket ("less than or equal", like Prometheus' le label)
            int index = Array.BinarySearch(UpperBoundsMs, ms);
            if (index < 0) index = ~index;
            _counts[index]++;

            MinMs = Count == 0 ? ms : Math.Min(MinMs, ms);
            MaxMs = Count == 0 ? ms : Math.Max(MaxMs, ms);
            SumMs += ms;
            Count++;
        }

        public void Merge(LatencyHistogram other)
        {
            if (other == null || other.Count == 0) return;

            for (int i = 0; i < _counts.Length; i++) _counts[i] += other._counts[i];
            MinMs = Count == 0 ? other.MinMs : Math.Min(MinMs, other.MinMs);
            MaxMs = Count == 0 ? other.MaxMs : Math.Max(MaxMs, other.MaxMs);
            SumMs += other.SumMs;
            Count += other.Count;
        }

        public void Reset()
        {
            Array.Clear(_counts);
            Count = 0;
            MinMs = MaxMs = SumMs = 0;
        }

        /// <summary>The q-quantile (0.95 = p95) in ms, or null when nothing was recorded.</summary>
        public double? Percentile(double q)
        {
            if (Count == 0) return null;

            double rank = Math.Clamp(q, 0, 1) * Count;
            int below = 0;
            for (int i = 0; i < _counts.Length; i++)
            {
                int inBucket = _counts[i];
                if (inBucket == 0) continue;

                if (below + inBucket >= rank)
                {
                    // Every value of this bucket lies between its bounds and between the min and max seen
                    double lower = Math.Max(i == 0 ? 0 : UpperBoundsMs[i - 1], MinMs);
                    double upper = Math.Min(i < UpperBoundsMs.Length ? UpperBoundsMs[i] : MaxMs, MaxMs);
                    if (upper <= lower) return upper;

                    double fraction = Math.Clamp((rank - below) / inBucket, 0, 1);
                    return lower + (upper - lower) * fraction;
                }

                below += inBucket;
            }

            return MaxMs;
        }
    }
}
