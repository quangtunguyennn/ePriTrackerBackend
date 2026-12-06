using System.Diagnostics;
using System.Runtime.ExceptionServices;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Services.Suggestions
{
    /// <summary>
    /// Finds cheaper alternatives for a tracked product.
    /// </summary>
    public interface ISuggestionFinder
    {
        /// <summary>
        /// Searches EVERY platform that supports search (not only the original product's platform), filters with <see cref="ISuggestionMatcher"/>,
        /// removes the original product itself, sorts by ascending price. Original platform unsupported or no keyword could be built → empty list.
        /// </summary>
        /// <exception cref="Exception">Every platform failed with a network error/block – the caller decides whether to retry or skip.</exception>
        Task<List<SuggestionProduct>> FindAsync(Product product, FetchOptions options = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Shared by lazy loading (SuggestionService) and refreshes.
    /// </summary>
    public class SuggestionFinder : ISuggestionFinder
    {
        private const int SearchLimitPerPlatform = 10;
        private const int MaxSuggestions = 20;

        // Each platform gets at most this much time; slow platforms are dropped (logged) instead of making the whole suggestion page wait
        private static readonly TimeSpan PerPlatformTimeout = TimeSpan.FromSeconds(35);

        private readonly IPlatformScraperResolver _scrapers;
        private readonly ISuggestionMatcher _matcher;
        private readonly ILogger<SuggestionFinder> _logger;
        private readonly IScraperMetrics _metrics;
        private readonly IMemoryCache _searchCache;

        /// <summary>
        /// Successful search results are kept per (platform, keyword) for this long: products with the same keyword and
        /// users opening them shortly after each other share one search instead of each calling every platform again.
        /// Failures are not cached, so a blocked or slow platform is retried next time.
        /// </summary>
        public static readonly TimeSpan SearchResultLifetime = TimeSpan.FromMinutes(20);

        public SuggestionFinder(IPlatformScraperResolver scrapers, ISuggestionMatcher matcher, ILogger<SuggestionFinder> logger, IScraperMetrics metrics = null, IMemoryCache searchCache = null)
        {
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _matcher = matcher ?? throw new ArgumentNullException(nameof(matcher));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _metrics = metrics ?? NullScraperMetrics.Instance;
            _searchCache = searchCache;
        }

        public static string SearchCacheKey(string platform, string keyword)
            => $"PlatformSearch:{platform}:{(keyword ?? "").Trim().ToLowerInvariant()}";

        public async Task<List<SuggestionProduct>> FindAsync(Product product, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            if (product == null || !_scrapers.TryResolve(product.ProductLink, out var sourceScraper) || _scrapers.SearchablePlatforms.Count == 0)
                return new List<SuggestionProduct>();

            string keyword = _matcher.ExtractSearchKeyword(product.ProductName);
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<SuggestionProduct>();

            // The initial price is now stored per user (Item table); suggestions are shared by all trackers → compare with the current price.
            // No price yet (out of stock) → 0 = no price filter.
            decimal referencePrice = _matcher.GetReferencePrice(0m, product.LatestPrice);
            sourceScraper.TryNormalizeProductUrl(product.ProductLink, out var originalLink);

            var candidates = await SearchAllPlatformsAsync(keyword, options, cancellationToken);
            var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));

            // Each filter step is separated (same conditions as before) for logging: which step drops candidates, from which platform
            var notOriginal = candidates.Where(c => !IsSameProduct(c.Url, originalLink)).ToList();

            var similar = notOriginal
                .Select(c => new { Candidate = c, Name = c.Name ?? "", Price = c.Price ?? 0 })
                .Where(x => _matcher.IsSimilarProduct(product.ProductName, x.Name))
                .ToList();

            var accepted = similar
                .Where(x => _matcher.IsPriceAcceptable(x.Price, referencePrice))
                .ToList();

            _logger.LogInformation(
                "Suggestions for '{Keyword}' (reference price {Reference:N0}): candidates [{All}] → not the original [{NotOriginal}] → same kind [{Similar}] → price OK [{Accepted}]",
                keyword, referencePrice,
                ByPlatform(candidates.Select(c => c.Url)),
                ByPlatform(notOriginal.Select(c => c.Url)),
                ByPlatform(similar.Select(x => x.Candidate.Url)),
                ByPlatform(accepted.Select(x => x.Candidate.Url)));

            return accepted
                .OrderBy(x => x.Price)
                .Take(MaxSuggestions)
                .Select(x => new SuggestionProduct
                {
                    SuggestionProductId = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    ProductName = x.Name,
                    Price = x.Price,
                    ImageURL = x.Candidate.ImageUrl ?? "",
                    ProductLink = x.Candidate.Url ?? "",
                    LastUpdatedAt = now
                })
                .ToList();
        }

        /// <summary>
        /// Searches every platform that supports search in parallel. A platform that fails or exceeds <see cref="PerPlatformTimeout"/> is skipped (logged);
        /// if ALL fail, the first platform's error is thrown – so callers can still retry as before.
        /// </summary>
        private async Task<List<ScrapedProduct>> SearchAllPlatformsAsync(string keyword, FetchOptions options, CancellationToken cancellationToken)
        {
            var platforms = _scrapers.SearchablePlatforms;
            _logger.LogInformation("Searching suggestions for '{Keyword}' on: {Platforms}", keyword, string.Join(", ", platforms.Select(p => p.Platform)));

            var tasks = platforms
                .Select(p => SearchOnePlatformAsync(p, keyword, options, cancellationToken))
                .ToList();

            try { await Task.WhenAll(tasks); }
            catch { /* handled per platform below */ }

            for (int i = 0; i < tasks.Count; i++)
            {
                if (tasks[i].IsFaulted)
                    _logger.LogWarning(tasks[i].Exception?.InnerException, "Suggestion search on {Platform} failed", platforms[i].Platform);
            }

            var succeeded = tasks.Where(t => t.Status == TaskStatus.RanToCompletion).ToList();
            if (succeeded.Count == 0)
                ExceptionDispatchInfo.Capture(tasks[0].Exception?.InnerException ?? new OperationCanceledException(cancellationToken)).Throw();

            return succeeded.SelectMany(t => t.Result).ToList();
        }

        // One platform: time limit and duration logging. Synchronous throws also become a faulted Task, so other platforms are not affected.
        private async Task<IReadOnlyList<ScrapedProduct>> SearchOnePlatformAsync(ISearchablePlatformScraper platform, string keyword, FetchOptions options, CancellationToken cancellationToken)
        {
            string cacheKey = SearchCacheKey(platform.Platform, keyword);
            if (_searchCache != null && _searchCache.TryGetValue(cacheKey, out IReadOnlyList<ScrapedProduct> cached))
            {
                _logger.LogInformation("{Platform} search for '{Keyword}' served from cache ({Count} candidates)", platform.Platform, keyword, cached.Count);
                return cached;
            }

            var result = await SearchOnePlatformLiveAsync(platform, keyword, options, cancellationToken);
            _searchCache?.Set(cacheKey, result, SearchResultLifetime);
            return result;
        }

        private async Task<IReadOnlyList<ScrapedProduct>> SearchOnePlatformLiveAsync(ISearchablePlatformScraper platform, string keyword, FetchOptions options, CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(PerPlatformTimeout);

            try
            {
                var result = await platform.SearchAsync(keyword, SearchLimitPerPlatform, options, timeoutCts.Token);
                _logger.LogInformation("{Platform} returned {Count} candidates for '{Keyword}' in {Ms}ms", platform.Platform, result.Count, keyword, sw.ElapsedMilliseconds);
                _metrics.Record(new ScrapeRecord
                {
                    Platform = platform.Platform, Operation = ScrapeOperations.Search, Success = true, Duration = sw.Elapsed, Target = keyword
                });
                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var timeout = new TimeoutException($"{platform.Platform} search timed out after {PerPlatformTimeout.TotalSeconds:0}s.");
                RecordSearchFailure(platform.Platform, keyword, sw.Elapsed, timeout);
                throw timeout;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordSearchFailure(platform.Platform, keyword, sw.Elapsed, ex);
                throw;
            }
        }

        private void RecordSearchFailure(string platform, string keyword, TimeSpan duration, Exception ex)
        {
            _metrics.Record(new ScrapeRecord
            {
                Platform = platform, Operation = ScrapeOperations.Search, Success = false, Duration = duration, Target = keyword, Error = ex.Message
            });
        }

        // "Tiki=10, HACOM=3" – counts per platform derived from the links
        private string ByPlatform(IEnumerable<string> urls)
        {
            var parts = urls
                .GroupBy(u => !string.IsNullOrWhiteSpace(u) && _scrapers.TryResolve(u, out var scraper) ? scraper.Platform : "?")
                .Select(g => $"{g.Key}={g.Count()}");

            string text = string.Join(", ", parts);
            return text.Length == 0 ? "-" : text;
        }

        private bool IsSameProduct(string candidateUrl, string originalLink)
            => originalLink != null
               && !string.IsNullOrWhiteSpace(candidateUrl)
               && _scrapers.TryResolve(candidateUrl, out var scraper)
               && scraper.TryNormalizeProductUrl(candidateUrl, out var normalized)
               && string.Equals(normalized, originalLink, StringComparison.OrdinalIgnoreCase);
    }
}