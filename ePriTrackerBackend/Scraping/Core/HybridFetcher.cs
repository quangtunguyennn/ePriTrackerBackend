using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Tries the fetch strategies in the given order (e.g. HttpClient → Playwright).
    /// This is the ONLY place that records telemetry for platform API calls.
    /// </summary>
    public class HybridFetcher : IHybridFetcher
    {
        private readonly IReadOnlyList<IFetchStrategy> _strategies;
        private readonly IScraperMetrics _metrics;
        private readonly ILogger<HybridFetcher> _logger;
        private readonly string _platform;

        /// <param name="platform">Platform name – lets the Admin page group statistics per platform.</param>
        public HybridFetcher(IEnumerable<IFetchStrategy> strategies, IScraperMetrics metrics, ILogger<HybridFetcher> logger, string platform = null)
        {
            _platform = platform ?? "?";
            _strategies = strategies?.ToList() ?? throw new ArgumentNullException(nameof(strategies));
            if (_strategies.Count == 0)
                throw new ArgumentException("At least one IFetchStrategy is required.", nameof(strategies));

            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<JsonElement> FetchJsonAsync(string path, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            options ??= FetchOptions.Default;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            for (int i = 0; ; i++)
            {
                var strategy = _strategies[i];
                bool isLast = i == _strategies.Count - 1;

                try
                {
                    var result = await strategy.FetchJsonAsync(path, options, cancellationToken);
                    _metrics.RecordSuccess(strategy.Name);
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = _platform, Operation = ScrapeOperations.Product, Success = true,
                        Strategy = strategy.Name, UsedFallback = i > 0, Duration = stopwatch.Elapsed, Target = path
                    });
                    return result;
                }
                // 404/410 = product does not exist: a fallback (e.g. Playwright, used to get past blocks) would also get 404 after ~18 seconds
                // and lose the status code → stop now and rethrow so the price job can detect "no longer on the platform"
                catch (Exception ex) when (!isLast && !cancellationToken.IsCancellationRequested && !ScrapeErrors.IsNotFound(ex))
                {
                    _logger.LogWarning("{Strategy} failed ({Msg}). Switching to {Next} for: {Path}",
                        strategy.Name, ex.Message, _strategies[i + 1].Name, path);
                }
                catch (Exception ex) when (isLast || ScrapeErrors.IsNotFound(ex))
                {
                    if (isLast) _logger.LogError("All fetch strategies failed. Giving up on: {Path}", path);
                    else _logger.LogWarning("{Strategy}: platform reports not found ({Msg}), skipping fallback: {Path}", strategy.Name, ex.Message, path);
                    _metrics.RecordFailure();
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = _platform, Operation = ScrapeOperations.Product, Success = false,
                        Duration = stopwatch.Elapsed, Target = path, Error = ex.Message
                    });
                    throw; // keep the original error so callers handle it as before
                }
            }
        }
    }
}
