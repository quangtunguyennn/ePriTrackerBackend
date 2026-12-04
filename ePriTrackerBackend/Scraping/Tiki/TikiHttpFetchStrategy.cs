using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Scraping.Tiki
{
    /// <summary>
    /// Layer 1: calls the Tiki API directly with HttpClient (fast, light). Often blocked by the WAF (403/429).
    /// </summary>
    public class TikiHttpFetchStrategy : IFetchStrategy
    {
        public const string HttpClientName = "Tiki";
        private const string TikiBaseUrl = "https://tiki.vn";

        private readonly IHttpClientFactory _httpClientFactory;

        public TikiHttpFetchStrategy(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        }

        public string Name => FetchStrategyNames.HttpClient;

        public async Task<JsonElement> FetchJsonAsync(string path, FetchOptions options, CancellationToken cancellationToken = default)
        {
            string fullUrl = BuildUrl(path);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options?.Timeout is TimeSpan timeout)
                timeoutCts.CancelAfter(timeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(fullUrl, timeoutCts.Token);

            // Blocked (403, 429, 503...) → HttpRequestException → HybridFetcher falls back to Playwright
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
            return document.RootElement.Clone(); // Clone so the data survives disposing the document
        }

        /// <summary>
        /// Relative paths → prefixed with https://tiki.vn. Absolute URLs (e.g. the banner API on tka.tiki.vn) are used as is,
        /// but only Tiki domains are accepted so this HttpClient cannot be used to call other sites.
        /// </summary>
        private static string BuildUrl(string path)
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out _)) return $"{TikiBaseUrl}{path}";

            return TikiUrlParser.IsTikiUrl(path)
                ? path
                : throw new ArgumentException("Only Tiki domains are allowed.", nameof(path));
        }
    }
}
