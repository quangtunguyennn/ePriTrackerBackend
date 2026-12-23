namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>Latency of one group of requests (ms). All null when the group is empty.</summary>
    public sealed record LatencySummary(int Count, double? P50, double? P95, double? P99, double? Max, double? Mean)
    {
        public static readonly LatencySummary Empty = new(0, null, null, null, null, null);

        public static LatencySummary From(LatencyHistogram histogram)
            => histogram.Count == 0
                ? Empty
                : new(histogram.Count, histogram.Percentile(0.50), histogram.Percentile(0.95), histogram.Percentile(0.99),
                    histogram.MaxMs, histogram.SumMs / histogram.Count);
    }

    /// <summary>
    /// Requests of one minute or of a window of minutes.
    /// <para><see cref="Api"/>: successful requests (status below 500) that only need our server and database – the latency light.</para>
    /// <para><see cref="Failed"/>: requests answered with 5xx, whatever they waited on (a slow error is worse than a fast one).</para>
    /// <para><see cref="External"/>: successful requests that wait on a store page, YouTube, Cloudinary or the mail server.</para>
    /// </summary>
    public sealed record RequestTotals(
        int Requests, int Success, int ClientErrors, int ServerErrors, int MaxInFlight,
        LatencySummary Api, LatencySummary Failed, LatencySummary External)
    {
        public static readonly RequestTotals Empty = new(0, 0, 0, 0, 0, LatencySummary.Empty, LatencySummary.Empty, LatencySummary.Empty);
    }

    /// <param name="Collected">False for minutes before the server started: nothing was measured, which is not the same as zero requests.</param>
    /// <param name="Partial">The current minute, still filling up.</param>
    public sealed record RequestMinute(DateTimeOffset Minute, bool Collected, bool Partial, RequestTotals Totals);

    /// <param name="Minutes">Length the window really covers – shorter right after a restart.</param>
    public sealed record RequestWindow(double Minutes, RequestTotals Totals);

    public sealed record RouteTotals(string Route, bool External, int Requests, int ClientErrors, int ServerErrors, LatencySummary Latency);

    public sealed record RequestMetricsSnapshot(
        DateTimeOffset StartedAt, int InFlight, IReadOnlyList<RequestMinute> Minutes,
        RequestWindow Window, RequestWindow Hour, IReadOnlyList<RouteTotals> Routes);

    /// <summary>
    /// Request statistics of the last hour, one bucket per minute, in memory only (Latency, Traffic and Errors signals).
    /// The 61 buckets form a ring and are reused, so memory stays flat (well under 1 MB) whatever the traffic.
    /// Everything starts empty after a restart; nothing is written to disk or to the database.
    /// </summary>
    public sealed class RequestMetrics
    {
        public const int HistoryMinutes = 60;

        /// <summary>Routes are templates ("GET /api/product/{productId}/reviews"), so their number is bounded; this only guards against surprises.</summary>
        public const int MaxRoutesPerMinute = 200;
        public const string OtherRoutes = "(other routes)";

        private readonly TimeProvider _time;
        private readonly object _gate = new();
        private readonly MinuteBucket[] _ring = new MinuteBucket[HistoryMinutes + 1];
        private int _inFlight;

        public RequestMetrics(TimeProvider timeProvider = null)
        {
            _time = timeProvider ?? TimeProvider.System;
            StartedAt = _time.GetUtcNow();
            for (int i = 0; i < _ring.Length; i++) _ring[i] = new MinuteBucket();
        }

        /// <summary>When measuring started (server start): the charts are empty before it.</summary>
        public DateTimeOffset StartedAt { get; }

        public int InFlight => Volatile.Read(ref _inFlight);

        public void BeginRequest()
        {
            int inFlight = Interlocked.Increment(ref _inFlight);
            long minute = MinuteOf(_time.GetUtcNow());
            lock (_gate)
            {
                var bucket = BucketFor(minute);
                if (inFlight > bucket.MaxInFlight) bucket.MaxInFlight = inFlight;
            }
        }

        public void EndRequest() => Interlocked.Decrement(ref _inFlight);

        /// <param name="route">"METHOD /template" of the matched endpoint.</param>
        /// <param name="external">The route waits on another system (see <see cref="GoldenSignalsOptions.ExternalRoutes"/>).</param>
        public void Record(string route, int statusCode, double elapsedMs, bool external)
        {
            long minute = MinuteOf(_time.GetUtcNow());
            lock (_gate) BucketFor(minute).Add(route ?? RequestMetricsMiddleware.UnmatchedRoute, statusCode, elapsedMs, external);
        }

        /// <summary>The last 60 minutes (oldest first, the current minute last), the last <paramref name="windowMinutes"/> minutes and the hour, plus per-route totals of the hour.</summary>
        public RequestMetricsSnapshot Snapshot(int windowMinutes, DateTimeOffset now)
        {
            windowMinutes = Math.Clamp(windowMinutes, 1, HistoryMinutes);
            long current = MinuteOf(now);
            long first = current - HistoryMinutes + 1;
            long startedMinute = MinuteOf(StartedAt);

            var minutes = new List<RequestMinute>(HistoryMinutes);
            var window = new Totals();
            var hour = new Totals();
            var routes = new Dictionary<string, RouteBucket>(StringComparer.Ordinal);

            lock (_gate)
            {
                for (long m = first; m <= current; m++)
                {
                    var bucket = _ring[Index(m)];
                    if (bucket.Minute != m)
                    {
                        minutes.Add(new RequestMinute(MinuteStart(m), m >= startedMinute, m == current, RequestTotals.Empty));
                        continue;
                    }

                    minutes.Add(new RequestMinute(MinuteStart(m), true, m == current, bucket.ToTotals()));
                    hour.Merge(bucket);
                    if (m > current - windowMinutes) window.Merge(bucket);

                    foreach (var (route, stats) in bucket.Routes)
                    {
                        if (!routes.TryGetValue(route, out var sum)) routes[route] = sum = new RouteBucket(stats.External);
                        sum.Merge(stats);
                    }
                }
            }

            var routeTotals = routes
                .Select(r => new RouteTotals(r.Key, r.Value.External, r.Value.Requests, r.Value.ClientErrors, r.Value.ServerErrors, LatencySummary.From(r.Value.Latency)))
                .OrderByDescending(r => r.Requests)
                .ThenBy(r => r.Route, StringComparer.Ordinal)
                .ToList();

            return new RequestMetricsSnapshot(
                StartedAt, InFlight, minutes,
                new RequestWindow(Covered(now, current - windowMinutes + 1), window.ToTotals()),
                new RequestWindow(Covered(now, first), hour.ToTotals()),
                routeTotals);
        }

        public static long MinuteOf(DateTimeOffset time) => time.ToUnixTimeSeconds() / 60;

        public static DateTimeOffset MinuteStart(long minute) => DateTimeOffset.FromUnixTimeSeconds(minute * 60);

        private int Index(long minute) => (int)(minute % _ring.Length);

        private MinuteBucket BucketFor(long minute)
        {
            var bucket = _ring[Index(minute)];
            if (bucket.Minute < minute) bucket.Reset(minute); // an hour-old minute: reuse its slot
            return bucket;
        }

        // From the window's first minute (or the restart, if later) up to now
        private double Covered(DateTimeOffset now, long firstMinute)
        {
            var from = MinuteStart(firstMinute);
            if (StartedAt > from) from = StartedAt;
            return Math.Max(0, (now - from).TotalMinutes);
        }

        private class Totals
        {
            public int Requests, Success, ClientErrors, ServerErrors, MaxInFlight;
            public readonly LatencyHistogram Api = new(), Failed = new(), External = new();

            public void Add(int statusCode, double elapsedMs, bool external)
            {
                Requests++;
                if (statusCode >= 500)
                {
                    ServerErrors++;
                    Failed.Add(elapsedMs);
                    return;
                }

                if (statusCode >= 400) ClientErrors++; // wrong input, not found, signed out…: a correct answer from the server
                else Success++;

                (external ? External : Api).Add(elapsedMs);
            }

            public void Merge(Totals other)
            {
                Requests += other.Requests;
                Success += other.Success;
                ClientErrors += other.ClientErrors;
                ServerErrors += other.ServerErrors;
                MaxInFlight = Math.Max(MaxInFlight, other.MaxInFlight);
                Api.Merge(other.Api);
                Failed.Merge(other.Failed);
                External.Merge(other.External);
            }

            public RequestTotals ToTotals() => new(
                Requests, Success, ClientErrors, ServerErrors, MaxInFlight,
                LatencySummary.From(Api), LatencySummary.From(Failed), LatencySummary.From(External));
        }

        private sealed class MinuteBucket : Totals
        {
            public long Minute = -1;
            public readonly Dictionary<string, RouteBucket> Routes = new(StringComparer.Ordinal);

            public void Reset(long minute)
            {
                Minute = minute;
                Requests = Success = ClientErrors = ServerErrors = MaxInFlight = 0;
                Api.Reset();
                Failed.Reset();
                External.Reset();
                Routes.Clear();
            }

            public void Add(string route, int statusCode, double elapsedMs, bool external)
            {
                Add(statusCode, elapsedMs, external);

                if (!Routes.TryGetValue(route, out var stats))
                {
                    if (Routes.Count >= MaxRoutesPerMinute)
                    {
                        route = OtherRoutes;
                        external = false;
                        Routes.TryGetValue(route, out stats);
                    }

                    if (stats == null) Routes[route] = stats = new RouteBucket(external);
                }

                stats.Add(statusCode, elapsedMs);
            }
        }

        private sealed class RouteBucket
        {
            public RouteBucket(bool external) => External = external;

            public bool External { get; }
            public int Requests, ClientErrors, ServerErrors;
            public readonly LatencyHistogram Latency = new(); // every outcome: what visitors of this route waited

            public void Add(int statusCode, double elapsedMs)
            {
                Requests++;
                if (statusCode >= 500) ServerErrors++;
                else if (statusCode >= 400) ClientErrors++;
                Latency.Add(elapsedMs);
            }

            public void Merge(RouteBucket other)
            {
                Requests += other.Requests;
                ClientErrors += other.ClientErrors;
                ServerErrors += other.ServerErrors;
                Latency.Merge(other.Latency);
            }
        }
    }
}
