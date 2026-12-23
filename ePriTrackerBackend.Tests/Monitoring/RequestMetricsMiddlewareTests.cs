using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Services.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class RequestMetricsMiddlewareTests
    {
        private readonly RequestMetrics _metrics = new();

        private RequestMetricsMiddleware Middleware(RequestDelegate next) => new(next, _metrics, Options.Create(new GoldenSignalsOptions()));

        private RequestMetricsSnapshot Snapshot() => _metrics.Snapshot(5, DateTimeOffset.UtcNow);

        private static RouteEndpoint Endpoint(string template)
            => new(_ => Task.CompletedTask, RoutePatternFactory.Parse(template), 0, EndpointMetadataCollection.Empty, template);

        private static DefaultHttpContext Request(string method, string path, string? routeTemplate = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = path;
            if (routeTemplate != null) context.SetEndpoint(Endpoint(routeTemplate));
            return context;
        }

        private static RequestDelegate Answer(int status) => context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        };

        [Fact]
        public async Task RecordsTheRouteTemplateAndStatus()
        {
            await Middleware(Answer(404)).InvokeAsync(Request("GET", "/api/notifications/unread-count", "api/notifications/unread-count"));

            var snapshot = Snapshot();
            var route = Assert.Single(snapshot.Routes);
            Assert.Equal("GET /api/notifications/unread-count", route.Route);
            Assert.Equal(1, route.ClientErrors);
            Assert.False(route.External);
            Assert.Equal(1, snapshot.Window.Totals.Api.Count);
            Assert.Equal(0, snapshot.InFlight);
        }

        [Fact]
        public async Task UnhandledException_CountsAs500_AndStillReachesTheCaller()
        {
            var context = Request("GET", "/api/x", "api/x");

            await Assert.ThrowsAsync<InvalidOperationException>(() => Middleware(_ => throw new InvalidOperationException("boom")).InvokeAsync(context));

            var totals = Snapshot().Window.Totals;
            Assert.Equal(1, totals.ServerErrors);
            Assert.Equal(1, totals.Failed.Count);
            Assert.Equal(0, _metrics.InFlight);
        }

        [Fact]
        public async Task VisitorLeavingEarly_Counts499_NotAServerError()
        {
            using var aborted = new CancellationTokenSource();
            aborted.Cancel();
            var context = Request("GET", "/api/x", "api/x");
            context.RequestAborted = aborted.Token;

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                Middleware(ctx => throw new OperationCanceledException(ctx.RequestAborted)).InvokeAsync(context));

            var totals = Snapshot().Window.Totals;
            Assert.Equal(1, totals.ClientErrors);
            Assert.Equal(0, totals.ServerErrors);
        }

        [Fact]
        public async Task CancellationNotCausedByTheVisitor_IsAServerError()
        {
            var context = Request("GET", "/api/x", "api/x"); // the request was not aborted: e.g. an internal timeout

            await Assert.ThrowsAsync<TaskCanceledException>(() => Middleware(_ => throw new TaskCanceledException()).InvokeAsync(context));

            Assert.Equal(1, Snapshot().Window.Totals.ServerErrors);
        }

        [Theory]
        [InlineData("GET", "/hubs/notifications")]
        [InlineData("POST", "/hubs/notifications/negotiate")]
        [InlineData("GET", "/hangfire/jobs")]
        [InlineData("GET", "/swagger/index.html")]
        [InlineData("GET", "/api/admin/monitoring/golden-signals")]
        [InlineData("OPTIONS", "/api/product/all")]
        public async Task NotMeasured_ButStillPassedOn(string method, string path)
        {
            bool called = false;

            await Middleware(_ => { called = true; return Task.CompletedTask; }).InvokeAsync(Request(method, path, "api/any"));

            Assert.True(called);
            var snapshot = Snapshot();
            Assert.Equal(0, snapshot.Window.Totals.Requests);
            Assert.Equal(0, snapshot.Window.Totals.MaxInFlight);
        }

        [Fact]
        public async Task NoMatchingRoute_IsOneRow()
        {
            await Middleware(Answer(404)).InvokeAsync(Request("GET", "/wp-login.php"));
            await Middleware(Answer(404)).InvokeAsync(Request("GET", "/.env"));

            var route = Assert.Single(Snapshot().Routes);
            Assert.Equal(RequestMetricsMiddleware.UnmatchedRoute, route.Route);
            Assert.Equal(2, route.Requests);
        }

        [Fact]
        public async Task ConfiguredExternalRoute_IsKeptOutOfTheApiLatency_MethodIncluded()
        {
            await Middleware(Answer(200)).InvokeAsync(Request("POST", "/api/product/add", "/api/product/add"));
            await Middleware(Answer(200)).InvokeAsync(Request("GET", "/api/product/add", "/api/product/add")); // GET is not in the list

            var snapshot = Snapshot();
            Assert.Equal(1, snapshot.Window.Totals.External.Count);
            Assert.Equal(1, snapshot.Window.Totals.Api.Count);
            Assert.True(snapshot.Routes.Single(r => r.Route == "POST /api/product/add").External);
        }

        [Theory]
        [InlineData("post", "/api/product/add", "POST /api/product/add")]
        [InlineData("GET", "api/admin/events/auto/{platform}/sync", "GET /api/admin/events/auto/{platform}/sync")]
        public void RouteLabel_UsesTheTemplate(string method, string template, string expected)
            => Assert.Equal(expected, RequestMetricsMiddleware.RouteLabel(method, Endpoint(template)));

        [Fact]
        public void RouteLabel_WithoutARouteEndpoint_IsUnmatched()
            => Assert.Equal(RequestMetricsMiddleware.UnmatchedRoute, RequestMetricsMiddleware.RouteLabel("GET", null!));

        [Theory]
        [InlineData("post  api/product/add", "POST /api/product/add")]
        [InlineData(" GET /api/x ", "GET /api/x")]
        [InlineData("/api/no-method", null)]
        [InlineData("", null)]
        public void NormalizeRoute(string configured, string? expected)
            => Assert.Equal(expected, RequestMetricsMiddleware.NormalizeRoute(configured));

        // The blog image upload comes with the Cloudinary feature, which not every build of this branch contains
        private static readonly HashSet<string> OptionalRoutes = new(StringComparer.OrdinalIgnoreCase) { "POST /api/admin/blog/images" };

        [Fact]
        public async Task EveryExternalRoute_IsARealEndpoint()
        {
            // A renamed route would silently fall back into the API latency light: compare with the endpoints MVC really builds
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddControllers().AddApplicationPart(typeof(AdminController).Assembly);
            await using var app = builder.Build();
            app.MapControllers();

            var labels = ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>())
                    .Select(method => RequestMetricsMiddleware.RouteLabel(method, endpoint)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("GET /api/admin/monitoring/golden-signals", labels);
            var missing = GoldenSignalsOptions.DefaultExternalRoutes
                .Select(RequestMetricsMiddleware.NormalizeRoute)
                .Where(route => !labels.Contains(route!) && !OptionalRoutes.Contains(route!))
                .ToList();
            Assert.Empty(missing);
        }
    }
}
