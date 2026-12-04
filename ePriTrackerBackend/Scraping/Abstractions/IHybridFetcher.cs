using System.Text.Json;

namespace ePriTrackerBackend.Scraping.Abstractions
{
    /// <summary>
    /// Hybrid scraping: tries each <see cref="IFetchStrategy"/> in priority order and moves to the next one
    /// when the previous strategy fails. Telemetry is recorded in this single place.
    /// </summary>
    public interface IHybridFetcher
    {
        /// <exception cref="Exception">Rethrows the last strategy's error when every strategy fails.</exception>
        Task<JsonElement> FetchJsonAsync(string path, FetchOptions options = null, CancellationToken cancellationToken = default);
    }
}
