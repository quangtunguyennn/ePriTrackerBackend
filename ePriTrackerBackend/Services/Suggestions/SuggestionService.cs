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
        /// Called when the detail page opens: suggestions updated within "Suggestions:RefreshCooldownMinutes" (default 30 minutes) → returned as is;
        /// older or missing → scrape fresh ones and replace the old ones. Scrape error / no results → keep the old ones. No background job.
        /// </summary>
        Task<List<SuggestionProductDTO>> GetSuggestionsAsync(Guid productId);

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

        public SuggestionService(
            IProductRepository products,
            ISuggestionRepository suggestions,
            ISuggestionFinder finder,
            IUnitOfWork unitOfWork,
            IPlatformScraperResolver scrapers,
            IConfiguration configuration,
            ILogger<SuggestionService> logger)
        {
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
