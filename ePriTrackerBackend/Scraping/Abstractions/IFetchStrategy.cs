using System.Text.Json;

namespace ePriTrackerBackend.Scraping.Abstractions
{
    /// <summary>
    /// One way of loading JSON from a platform (Strategy Pattern), e.g. HttpClient (fast) or Playwright (real browser, slow).
    /// </summary>
    public interface IFetchStrategy
    {
        /// <summary>Name used in logs and telemetry, see <see cref="FetchStrategyNames"/>.</summary>
        string Name { get; }

        /// <param name="path">API path, e.g. "/api/v2/products/123".</param>
        Task<JsonElement> FetchJsonAsync(string path, FetchOptions options, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Options for a single fetch.
    /// </summary>
    public sealed class FetchOptions
    {
        public static readonly FetchOptions Default = new FetchOptions();

        /// <summary>
        /// Maximum wait time for strategies that support it (HttpClient). Null = HttpClient default (100 seconds).
        /// Keep it short so a throttled request falls back to the next strategy quickly.
        /// </summary>
        public TimeSpan? Timeout { get; init; }
    }

    public static class FetchStrategyNames
    {
        public const string HttpClient = "HttpClient";
        public const string Playwright = "Playwright";
    }
}
