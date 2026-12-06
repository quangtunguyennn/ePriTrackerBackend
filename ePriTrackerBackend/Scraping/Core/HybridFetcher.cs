using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Tries the fetch strategies in the given order (e.g. HttpClient → Playwright).
    /// This is the ONLY place that records telemetry for platform API calls.
    /// A strategy that the platform blocks (403/429) is skipped for <see cref="BlockedStrategyCooldown"/>: without this, every
    /// fetch would first spend a request (and seconds) on a strategy we already know is refused before falling back.
    /// When the cooldown ends the strategy is tried again, so the light one comes back as soon as the block is lifted.
    /// The last strategy is never skipped.
    /// </summary>
    public class HybridFetcher : IHybridFetcher
    {
        public static readonly TimeSpan BlockedStrategyCooldown = TimeSpan.FromMinutes(10);

        private readonly IReadOnlyList<IFetchStrategy> _strategies;
        private readonly IScraperMetrics _metrics;
        private readonly ILogger<HybridFetcher> _logger;
        private readonly string _platform;
        private readonly TimeProvider _time;
        private readonly long[] _skipUntilTicks;   // per strategy, UtcTicks; HybridFetcher is a singleton per platform

        /// <param name="platform">Platform name – lets the Admin page group statistics per platform.</param>
        public HybridFetcher(IEnumerable<IFetchStrategy> strategies, IScraperMetrics metrics, ILogger<HybridFetcher> logger, string platform = null, TimeProvider timeProvider = null)
        {
            _platform = platform ?? "?";
            _strategies = strategies?.ToList() ?? throw new ArgumentNullException(nameof(strategies));
            if (_strategies.Count == 0)
                throw new ArgumentException("At least one IFetchStrategy is required.", nameof(strategies));

            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
            _skipUntilTicks = new long[_strategies.Count];
        }

        private bool IsCoolingDown(int index)
            => Interlocked.Read(ref _skipUntilTicks[index]) > _time.GetUtcNow().UtcTicks;

        public async Task<JsonElement> FetchJsonAsync(string path, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            options ??= FetchOptions.Default;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            for (int i = 0; ; i++)
            {
                var strategy = _strategies[i];
                bool isLast = i == _strategies.Count - 1;

                // Blocked a moment ago → go straight to the next strategy (counts as a fallback in the statistics)
                if (!isLast && IsCoolingDown(i)) continue;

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
                    if (ScrapeErrors.IsBlocked(ex))
                    {
                        Interlocked.Exchange(ref _skipUntilTicks[i], (_time.GetUtcNow() + BlockedStrategyCooldown).UtcTicks);
                        _logger.LogWarning("{Platform}: {Strategy} is blocked ({Msg}) – using {Next} directly for the next {Minutes} minutes. Path: {Path}",
                            _platform, strategy.Name, ex.Message, _strategies[i + 1].Name, BlockedStrategyCooldown.TotalMinutes, path);
                    }
                    else
                    {
                        _logger.LogWarning("{Strategy} failed ({Msg}). Switching to {Next} for: {Path}",
                            strategy.Name, ex.Message, _strategies[i + 1].Name, path);
                    }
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
