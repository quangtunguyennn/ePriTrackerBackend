using System.Collections.Concurrent;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Services.Suggestions
{
    /// <summary>
    /// Cheaper product suggestions when the user opens the detail page.
    /// </summary>
    public interface ISuggestionService
    {
        /// <summary>
        /// Called when the detail page opens:
        /// - updated within "Suggestions:RefreshCooldownMinutes" (default 30 minutes) → returned as is;
        /// - older → the old ones are returned AT ONCE and the product is refreshed in the background (<see cref="ISuggestionRefreshQueue"/>),
        ///   so the user never waits for four platforms; the next visit shows the new ones;
        /// - none yet (first visit) → scraped now, so the page does not show an empty list.
        /// Scrape error / no results → keep the old ones.
        /// </summary>
        Task<List<SuggestionProductDTO>> GetSuggestionsAsync(Guid productId);

        /// <summary>Background worker entry: refreshes the product's suggestions unless another request just did.</summary>
        Task RefreshIfStaleAsync(Guid productId);

        /// <summary>Forces a re-scrape and replaces all old suggestions.</summary>
        /// <exception cref="Exception">The original product was not found.</exception>
        Task<List<SuggestionProductDTO>> RefreshSuggestionsAsync(Guid productId);
    }

    public class SuggestionService : ISuggestionService
    {
        public const int DefaultRefreshCooldownMinutes = 30;

        // Each product is scraped only once at a time: React StrictMode / several users opening it call the API in parallel,
        // later requests wait and reuse the fresh result (no repeated scraping, no duplicate suggestions).
        private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RefreshLocks = new();

        private readonly TimeSpan _refreshCooldown;
        private readonly IProductRepository _products;
        private readonly ISuggestionRepository _suggestions;
        private readonly ISuggestionFinder _finder;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IPlatformScraperResolver _scrapers; // only used to attach the platform name to each suggestion
        private readonly ILogger<SuggestionService> _logger;
        private readonly ISuggestionRefreshQueue _refreshQueue;

        /// <param name="refreshQueue">Optional: without it stale suggestions are refreshed while the request waits (the old behaviour).</param>
        public SuggestionService(
            IProductRepository products,
            ISuggestionRepository suggestions,
            ISuggestionFinder finder,
            IUnitOfWork unitOfWork,
            IPlatformScraperResolver scrapers,
            IConfiguration configuration,
            ILogger<SuggestionService> logger,
            ISuggestionRefreshQueue refreshQueue = null)
        {
            _refreshQueue = refreshQueue;
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));
            _refreshCooldown = TimeSpan.FromMinutes(Math.Max(0, configuration.GetValue("Suggestions:RefreshCooldownMinutes", DefaultRefreshCooldownMinutes)));
            _products = products ?? throw new ArgumentNullException(nameof(products));
            _suggestions = suggestions ?? throw new ArgumentNullException(nameof(suggestions));
            _finder = finder ?? throw new ArgumentNullException(nameof(finder));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<List<SuggestionProductDTO>> GetSuggestionsAsync(Guid productId)
        {
            var suggestions = await _suggestions.GetByProductIdAsync(productId);
            if (IsFresh(suggestions)) return ToDtos(suggestions);

            // Stale: answer with what we have and refresh in the background
            if (suggestions.Any() && _refreshQueue != null)
            {
                if (_refreshQueue.Enqueue(productId))
                    _logger.LogInformation("Suggestions for product {ProductId} are stale – returned the old ones, refresh queued", productId);
                return ToDtos(suggestions);
            }

            return await RefreshLockedAsync(productId);
        }

        public async Task RefreshIfStaleAsync(Guid productId) => await RefreshLockedAsync(productId);

        /// <summary>Scrapes and replaces the suggestions unless they became fresh while waiting for the per-product lock.</summary>
        private async Task<List<SuggestionProductDTO>> RefreshLockedAsync(Guid productId)
        {
            List<SuggestionProduct> suggestions;
            var gate = RefreshLocks.GetOrAdd(productId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                // While waiting, another request may have just finished scraping
                suggestions = await _suggestions.GetByProductIdAsync(productId);
                if (IsFresh(suggestions)) return ToDtos(suggestions);

                var product = await _products.FindByIdAsync(productId);
                if (product == null) return ToDtos(suggestions);

                _logger.LogInformation("Detail page opened: suggestions {State}, scraping fresh ones for: {ProductName}",
                    suggestions.Any() ? "stale" : "missing", product.ProductName);

                var fresh = await FindSafelyAsync(product);
                if (!fresh.Any()) return ToDtos(suggestions); // error / no results → keep the old ones instead of leaving it empty

                await _suggestions.ReplaceForProductsAsync(new[] { productId }, fresh);
                return ToDtos(fresh);
            }
            finally
            {
                gate.Release();
            }
        }

        private bool IsFresh(List<SuggestionProduct> suggestions)
            => suggestions.Any()
               && suggestions.Max(s => s.LastUpdatedAt) is DateTimeOffset updatedAt
               && DateTimeOffset.UtcNow - updatedAt < _refreshCooldown;

        public async Task<List<SuggestionProductDTO>> RefreshSuggestionsAsync(Guid productId)
        {
            var product = await _products.FindByIdAsync(productId);
            if (product == null) throw new Exception("Original product not found.");

            _logger.LogInformation("User requested a suggestion refresh, forcing a fresh scrape for: {ProductName}", product.ProductName);

            var freshSuggestions = await FindSafelyAsync(product);

            var oldSuggestions = await _suggestions.GetByProductIdAsync(productId, asTracking: true);
            if (oldSuggestions.Any()) _suggestions.RemoveRange(oldSuggestions);
            if (freshSuggestions.Any()) _suggestions.AddRange(freshSuggestions);

            await _unitOfWork.SaveChangesAsync();

            return ToDtos(freshSuggestions);
        }

        /// <summary>Network error/block while scraping → treated as no suggestions (the user can still view the page).</summary>
        private async Task<List<SuggestionProduct>> FindSafelyAsync(Product product)
        {
            try
            {
                return await _finder.FindAsync(product);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get suggested products from the API.");
                return new List<SuggestionProduct>();
            }
        }

        private List<SuggestionProductDTO> ToDtos(IEnumerable<SuggestionProduct> suggestions)
        {
            var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));

            return suggestions
                .OrderBy(s => s.Price)
                .Select(s => new SuggestionProductDTO
                {
                    ProductName = s.ProductName,
                    Price = s.Price,
                    ImageURL = s.ImageURL,
                    ProductLink = s.ProductLink,
                    LastUpdatedAt = (s.LastUpdatedAt ?? now).ToOffset(now.Offset), // real scrape time (may be up to 30 minutes ago)
                    // Derived from the link → no extra DB column needed
                    Platform = _scrapers.TryResolve(s.ProductLink, out var scraper) ? scraper.Platform : null
                })
                .ToList();
        }
    }
}
