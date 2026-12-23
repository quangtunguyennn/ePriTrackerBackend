using System.Diagnostics;
using ePriTrackerBackend.Hubs;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>
    /// Times every API request and records its route and status in <see cref="RequestMetrics"/>. It runs first in the
    /// pipeline, so the time covers compression, CORS, authentication and rate limiting too. Routing has already matched the
    /// endpoint by then (WebApplication adds UseRouting before the app's own middleware), so the route template is known.
    /// </summary>
    public sealed class RequestMetricsMiddleware
    {
        public const string UnmatchedRoute = "(unmatched)";
        public const string GoldenSignalsPath = "/api/admin/monitoring/golden-signals";

        /// <summary>nginx's code for "the visitor closed the connection before the answer".</summary>
        public const int ClientClosedRequest = 499;

        // Not measured: SignalR long polling (each poll waits up to ~100 s by design), the dev-only dashboards,
        // and the Golden Signals endpoint itself (the open dashboard would otherwise count its own refreshes as traffic)
        private static readonly PathString[] NotMeasured =
        {
            new(NotificationHub.Path),
            new("/hangfire"),
            new("/swagger"),
            new(GoldenSignalsPath),
        };

        private readonly RequestDelegate _next;
        private readonly RequestMetrics _metrics;
        private readonly HashSet<string> _externalRoutes;

        public RequestMetricsMiddleware(RequestDelegate next, RequestMetrics metrics, IOptions<GoldenSignalsOptions> options)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _externalRoutes = new HashSet<string>(
                (options?.Value?.ExternalRoutes ?? Array.Empty<string>()).Select(NormalizeRoute).Where(r => r != null),
                StringComparer.OrdinalIgnoreCase);
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!ShouldMeasure(context.Request))
            {
                await _next(context);
                return;
            }

            long started = Stopwatch.GetTimestamp();
            int? status = null;
            _metrics.BeginRequest();
            try
            {
                await _next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                status = ClientClosedRequest; // the visitor left: not a server error
                throw;
            }
            catch
            {
                status = StatusCodes.Status500InternalServerError; // unhandled: the visitor gets a 500
                throw;
            }
            finally
            {
                _metrics.EndRequest();
                string route = RouteLabel(context.Request.Method, context.GetEndpoint());
                _metrics.Record(route, status ?? context.Response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds, _externalRoutes.Contains(route));
            }
        }

        public static bool ShouldMeasure(HttpRequest request)
        {
            if (HttpMethods.IsOptions(request.Method)) return false; // CORS preflight, answered without reaching the API

            foreach (var prefix in NotMeasured)
                if (request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return false;

            return true;
        }

        /// <summary>"GET /api/product/{productId}/reviews": the route template, not the URL, so ids do not make every request a new row.</summary>
        public static string RouteLabel(string method, Endpoint endpoint)
            => endpoint is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } template }
                ? $"{method?.ToUpperInvariant()} /{template.TrimStart('/')}"
                : UnmatchedRoute;

        /// <summary>"post  api/product/add" → "POST /api/product/add"; null for an entry without a method and a path.</summary>
        public static string NormalizeRoute(string route)
        {
            var parts = (route ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length == 2 ? $"{parts[0].ToUpperInvariant()} /{parts[1].TrimStart('/')}" : null;
        }
    }
}
