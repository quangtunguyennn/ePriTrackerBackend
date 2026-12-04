using System.Net;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>Classifies errors from platform fetches.</summary>
    public static class ScrapeErrors
    {
        /// <summary>
        /// The platform says the page/product does not exist: 404 or 410 (inner exceptions included).
        /// Checked 17/11/2026: Tiki (API), CellphoneS, HACOM and GearVN all return a real 404 for removed products, no redirect.
        /// Network errors, timeouts and 403/429 (blocked) do NOT mean "not found".
        /// </summary>
        public static bool IsNotFound(Exception exception)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                if (e is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone }) return true;
                if (e is AggregateException aggregate && aggregate.InnerExceptions.Any(IsNotFound)) return true;
            }
            return false;
        }

        /// <summary>
        /// The platform refused the request: 403 (Forbidden – firewall / anti-bot) or 429 (Too Many Requests). The product still exists,
        /// we are just blocked → not "not found"; the price job pauses that platform (see <see cref="PlatformBlockTracker"/>).
        /// </summary>
        public static bool IsBlocked(Exception exception)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                if (e is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests }) return true;
                if (e is AggregateException aggregate && aggregate.InnerExceptions.Any(IsBlocked)) return true;
            }
            return false;
        }
    }
}
