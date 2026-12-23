using ePriTrackerBackend.Services.Monitoring;
using ePriTrackerBackend.Tests.Helpers;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class RequestMetricsTests
    {
        // 30 seconds into a minute, like a server that starts at any moment
        private static readonly DateTimeOffset Start = new(2026, 12, 23, 12, 0, 30, TimeSpan.Zero);

        private readonly ManualClock _clock = new(Start);
        private readonly RequestMetrics _metrics;

        public RequestMetricsTests() => _metrics = new RequestMetrics(_clock);

        private RequestMetricsSnapshot Snapshot(int windowMinutes = 5) => _metrics.Snapshot(windowMinutes, _clock.GetUtcNow());

        [Fact]
        public void Outcomes_SplitIntoSuccessfulFailedAndExternal()
        {
            _metrics.Record("GET /api/a", 200, 10, external: false);
            _metrics.Record("GET /api/a", 404, 5, external: false);
            _metrics.Record("GET /api/a", 500, 3_000, external: false);
            _metrics.Record("POST /api/product/add", 200, 6_000, external: true);
            _metrics.Record("POST /api/product/add", 503, 100, external: true);

            var totals = Snapshot().Window.Totals;

            Assert.Equal(5, totals.Requests);
            Assert.Equal(2, totals.Success);
            Assert.Equal(1, totals.ClientErrors);
            Assert.Equal(2, totals.ServerErrors);

            // 200 and 404 are correct answers from our server: the latency light
            Assert.Equal(2, totals.Api.Count);
            Assert.Equal(10, totals.Api.Max);
            // Every 5xx, external or not: a slow error is worse than a fast one
            Assert.Equal(2, totals.Failed.Count);
            Assert.Equal(3_000, totals.Failed.Max);
            // The live store fetch is kept apart, so it cannot turn the API latency light amber
            Assert.Equal(1, totals.External.Count);
            Assert.Equal(6_000, totals.External.Max);
        }

        [Fact]
        public void Window_OnlyHoldsTheLastMinutes_TheHourHoldsAll()
        {
            _metrics.Record("GET /api/a", 200, 10, false);
            _clock.Advance(TimeSpan.FromMinutes(10));
            _metrics.Record("GET /api/a", 200, 20, false);

            var snapshot = Snapshot();

            Assert.Equal(1, snapshot.Window.Totals.Requests);
            Assert.Equal(20, snapshot.Window.Totals.Api.Max);
            Assert.Equal(2, snapshot.Hour.Totals.Requests);
        }

        [Fact]
        public void OlderThanAnHour_DropsOut_AndItsSlotIsReused()
        {
            _metrics.Record("GET /api/old", 200, 10, false);

            _clock.Advance(TimeSpan.FromMinutes(61)); // same slot of the 61-minute ring
            Assert.Equal(0, Snapshot().Hour.Totals.Requests);

            _metrics.Record("GET /api/new", 200, 20, false);
            var snapshot = Snapshot();

            Assert.Equal(1, snapshot.Hour.Totals.Requests);
            Assert.Equal("GET /api/new", Assert.Single(snapshot.Routes).Route);
        }

        [Fact]
        public void Minutes_AreTheLastHour_NotMeasuredBeforeTheStart()
        {
            _clock.Advance(TimeSpan.FromMinutes(2)); // 12:02:30
            _metrics.Record("GET /api/a", 200, 10, false);

            var minutes = Snapshot().Minutes;

            Assert.Equal(60, minutes.Count);
            Assert.Equal(new DateTimeOffset(2026, 12, 23, 12, 2, 0, TimeSpan.Zero), minutes[^1].Minute);
            Assert.Equal(minutes[0].Minute.AddMinutes(59), minutes[^1].Minute);

            Assert.True(minutes[^1].Partial);
            Assert.Equal(1, minutes[^1].Totals.Requests);
            Assert.False(minutes[^2].Partial);

            Assert.True(minutes[^2].Collected);   // 12:01 – running, just no requests
            Assert.Equal(0, minutes[^2].Totals.Requests);
            Assert.True(minutes[^3].Collected);   // 12:00 – started at 12:00:30
            Assert.All(minutes.Take(57), m => Assert.False(m.Collected)); // before the start: not measured, which is not "zero requests"
        }

        [Fact]
        public void Window_CoversOnlyTheTimeSinceTheStart()
        {
            _clock.Advance(TimeSpan.FromMinutes(2)); // 12:02:30, started 12:00:30

            Assert.Equal(2.0, Snapshot().Window.Minutes, 6);
            Assert.Equal(2.0, Snapshot().Hour.Minutes, 6);

            _clock.Advance(TimeSpan.FromMinutes(28)); // 12:30:30 → window from 12:26:00
            Assert.Equal(4.5, Snapshot().Window.Minutes, 6);
            Assert.Equal(30.0, Snapshot().Hour.Minutes, 6);
        }

        [Fact]
        public void Routes_AddUpOverTheHour_MostRequestedFirst()
        {
            _metrics.Record("GET /api/a", 200, 10, false);
            _metrics.Record("GET /api/b", 200, 10, false);
            _metrics.Record("GET /api/b", 500, 10, false);
            _clock.Advance(TimeSpan.FromMinutes(1));
            _metrics.Record("GET /api/b", 404, 30, false);
            _metrics.Record("POST /api/product/add", 200, 5_000, true);

            var routes = Snapshot().Routes;

            Assert.Equal(new[] { "GET /api/b", "GET /api/a", "POST /api/product/add" }, routes.Select(r => r.Route));
            var b = routes[0];
            Assert.Equal(3, b.Requests);
            Assert.Equal(1, b.ClientErrors);
            Assert.Equal(1, b.ServerErrors);
            Assert.Equal(3, b.Latency.Count); // every outcome
            Assert.Equal(30, b.Latency.Max);
            Assert.False(b.External);
            Assert.True(routes[2].External);
        }

        [Fact]
        public void InFlight_CountsRequestsInProgress_AndKeepsTheMinutePeak()
        {
            _metrics.BeginRequest();
            _metrics.BeginRequest();
            _metrics.BeginRequest();
            Assert.Equal(3, _metrics.InFlight);

            _metrics.EndRequest();
            _metrics.EndRequest();
            _metrics.EndRequest();

            var snapshot = Snapshot();
            Assert.Equal(0, snapshot.InFlight);
            Assert.Equal(3, snapshot.Window.Totals.MaxInFlight);
            Assert.Equal(3, snapshot.Minutes[^1].Totals.MaxInFlight);
        }

        [Fact]
        public void TooManyRoutesInAMinute_FoldIntoOneRow()
        {
            for (int i = 0; i < RequestMetrics.MaxRoutesPerMinute + 5; i++) _metrics.Record($"GET /api/r{i}", 200, 1, false);

            var routes = Snapshot().Routes;

            Assert.Equal(RequestMetrics.MaxRoutesPerMinute + 1, routes.Count);
            Assert.Equal(5, routes.Single(r => r.Route == RequestMetrics.OtherRoutes).Requests);
        }
    }
}
