using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.PriceCronJob
{
    /// <summary>A product on a live sale page: the sale (event) listing it, when that sale ends (null: unknown), link and sale price.</summary>
    public readonly record struct SaleListing(Guid SaleId, DateTimeOffset? SaleEndsAt, string Url, decimal Price);

    /// <summary>
    /// Flash sales are short – CellphoneS runs them in 2-hour slots with limited quantities – shorter than any polling interval a store
    /// tolerates. The event jobs already read the stores' sale pages (auto-published events every 15 minutes, Tiki events every
    /// 30 minutes): when a sale lists a product someone tracks, at a lower price than the one stored, that product is checked in the
    /// price job's next run instead of waiting for its tier. The check reads the product as usual – the sale price itself is never
    /// copied to the product (a sale card can show another variant or seller), so an alert is only sent for the price the product
    /// really has.
    /// </summary>
    public interface ISaleCrawlTrigger
    {
        /// <param name="listings">Products on live sale pages.</param>
        /// <returns>Number of tracked products moved to the next run.</returns>
        Task<int> CheckListedProductsAsync(IEnumerable<SaleListing> listings, CancellationToken cancellationToken = default);
    }

    public sealed class SaleCrawlTrigger : ISaleCrawlTrigger
    {
        /// <summary>
        /// A sale checks a product once: when its product page does not show the sale price (app-only or member price, another
        /// variant), the next event syncs would otherwise check it again every 15 minutes for as long as the sale runs. It is checked
        /// again only if the sale lists a lower price, or after this long (long promotions: the page may show the price later),
        /// or when the sale ends sooner (the next flash sale slot is another chance).
        /// </summary>
        public static readonly TimeSpan RememberCheckFor = TimeSpan.FromHours(6);

        private readonly IProductRepository _products;
        private readonly IPlatformScraperResolver _scrapers;
        private readonly IMemoryCache _checked;
        private readonly ILogger<SaleCrawlTrigger> _logger;
        private readonly TimeProvider _time;

        public SaleCrawlTrigger(IProductRepository products, IPlatformScraperResolver scrapers, IMemoryCache cache, ILogger<SaleCrawlTrigger> logger,
            TimeProvider timeProvider = null)
        {
            _products = products ?? throw new ArgumentNullException(nameof(products));
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _checked = cache ?? throw new ArgumentNullException(nameof(cache)); // shared (singleton): remembered across event syncs
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        public async Task<int> CheckListedProductsAsync(IEnumerable<SaleListing> listings, CancellationToken cancellationToken = default)
        {
            // Lowest sale price per product, by the link as stored in the database
            var lowest = new Dictionary<string, SaleListing>(StringComparer.OrdinalIgnoreCase);
            foreach (var listing in listings ?? Enumerable.Empty<SaleListing>())
            {
                if (listing.Price <= 0 || string.IsNullOrWhiteSpace(listing.Url)) continue;
                if (!_scrapers.TryResolve(listing.Url, out var scraper) || !scraper.TryNormalizeProductUrl(listing.Url, out var link)) continue;
                if (!lowest.TryGetValue(link, out var known) || listing.Price < known.Price) lowest[link] = listing;
            }
            if (lowest.Count == 0) return 0;

            var utcNow = _time.GetUtcNow();
            var now = CrawlSchedule.ToVietnamTime(utcNow);
            var due = new List<(Guid ProductId, SaleListing Listing)>();
            foreach (var p in await _products.GetScheduledByLinksAsync(lowest.Keys.ToList(), cancellationToken))
            {
                if (!lowest.TryGetValue(p.ProductLink, out var listing)) continue;
                bool cheaper = p.LatestPrice is not decimal latest || latest <= 0 || listing.Price < latest;
                bool notDueYet = p.NextCrawlAt > now;
                // No "checked a few minutes ago" skip: that check may have come just before the sale started, and skipping would delay
                // the sale price by a whole sync. A check that already saw the sale price leaves nothing cheaper; one that could not
                // see it is not repeated for this sale (below) – so a skip would only postpone that single request, never save it.
                bool newForThisSale = !_checked.TryGetValue(Key(listing.SaleId, p.ProductId), out decimal checkedAt) || listing.Price < checkedAt;
                if (cheaper && notDueYet && newForThisSale) due.Add((p.ProductId, listing));
            }
            if (due.Count == 0) return 0;

            await _products.MarkDueAsync(due.Select(d => d.ProductId).ToList(), now, cancellationToken);
            foreach (var (productId, listing) in due)
            {
                var rememberUntil = utcNow + RememberCheckFor;
                if (listing.SaleEndsAt is { } endsAt && endsAt > utcNow && endsAt < rememberUntil) rememberUntil = endsAt;
                _checked.Set(Key(listing.SaleId, productId), listing.Price, rememberUntil);
            }

            _logger.LogInformation("🔥 {Count} tracked products are on a live sale below their stored price – checking them in the next price run.", due.Count);
            return due.Count;
        }

        private static string Key(Guid saleId, Guid productId) => $"sale-check:{saleId:N}:{productId:N}";
    }
}
