using System.Collections.Concurrent;
using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Gearvn
{
    /// <summary>
    /// AUTO-PUBLISHED GearVN events (like CellphoneS, not through the Admin): every running promotion on https://gearvn.com/khuyen-mai
    /// is one event with exact start/end times (startAt/endAt) → when it ends or GearVN removes it, the sync job deletes it.
    /// - List: the first <see cref="MaxListPages"/> pages (~25 promotions), Next.js payload read by <see cref="GearvnPromotionParser"/>.
    /// - Products: only main products (role "condition"), skipping gifts/bundles; the payload has no price/image → read the product page
    ///   (JSON-LD, <see cref="GearvnScraper"/>), at most <see cref="MaxProductsPerEvent"/> in-stock products per promotion,
    ///   cached for <see cref="ProductDetailsLifetime"/> (many promotions share products, the job runs every 15 minutes).
    /// - The whole run is cached for <see cref="ResultLifetime"/> and only one run happens at a time (job + a user opening events while the cache is empty).
    /// Reading the first list page fails / no promotion found → throw (the job keeps the old events, deletes nothing).
    /// </summary>
    public sealed class GearvnEventSource : IAutoEventSource
    {
        public const int MaxListPages = 3;
        public const int MaxProductsPerEvent = 6;
        private const int MaxProductCandidatesPerEvent = 10; // try a few extra products in case some are out of stock / fail
        private const int MaxOfferLength = 90;

        public static readonly TimeSpan ProductDetailsLifetime = TimeSpan.FromHours(6);
        public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Failed product reads are cached too, so they are not retried in every promotion containing them and every sync run:
        /// 404 (GearVN removed the page but the promotion still lists it) is cached long; other errors (network, blocked, unexpected page) briefly, then retried.
        /// </summary>
        public static readonly TimeSpan NotFoundLifetime = TimeSpan.FromHours(6);
        public static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(30);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IPlatformScraper _productScraper;
        private readonly ILogger<GearvnEventSource> _logger;
        private readonly TimeProvider _time;

        private readonly SemaphoreSlim _gate = new(1, 1);

        // Product = null: the previous read failed
        private readonly ConcurrentDictionary<string, (ScrapedProduct Product, DateTimeOffset FetchedAt, TimeSpan Lifetime)> _productDetails = new(StringComparer.OrdinalIgnoreCase);
        private (IReadOnlyList<ScrapedEvent> Events, DateTimeOffset ReadAt)? _lastResult;

        public GearvnEventSource(IHttpClientFactory httpClientFactory, GearvnScraper productScraper, ILogger<GearvnEventSource> logger, TimeProvider timeProvider = null)
            : this(httpClientFactory, (IPlatformScraper)productScraper, logger, timeProvider)
        {
        }

        /// <summary>For tests: replace product pages with a fake scraper.</summary>
        public GearvnEventSource(IHttpClientFactory httpClientFactory, IPlatformScraper productScraper, ILogger<GearvnEventSource> logger, TimeProvider timeProvider = null)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _productScraper = productScraper ?? throw new ArgumentNullException(nameof(productScraper));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        public string Platform => GearvnScraper.PlatformName;

        public async Task<IReadOnlyList<ScrapedEvent>> GetLiveEventsAsync(CancellationToken cancellationToken = default)
        {
            if (TryGetRecentResult(out var recent)) return recent;

            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (TryGetRecentResult(out recent)) return recent; // another run just finished while we were waiting

                var now = _time.GetUtcNow();
                var promotions = await ReadPromotionsAsync(cancellationToken);
                var running = promotions
                    .Where(p => p.EndAt > now && (p.StartAt == null || p.StartAt <= now))
                    .GroupBy(p => p.Slug, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                    .ToList();

                var events = new List<ScrapedEvent>();
                foreach (var promotion in running)
                {
                    var products = await GetProductsAsync(promotion, now, cancellationToken);
                    events.Add(new ScrapedEvent
                    {
                        ExternalId = StableId(promotion.Slug),
                        Title = promotion.Title,
                        Url = GearvnPromotionParser.PromotionUrl(promotion.Slug),
                        ImageUrl = promotion.BannerUrl,
                        ImageIsBanner = !string.IsNullOrWhiteSpace(promotion.BannerUrl), // the promotion's own 16:9 banner
                        EndsAt = promotion.EndAt,
                        Products = products
                    });
                }

                _logger.LogInformation("[GearVN] {Running}/{Total} promotions running, {WithProducts} with products.",
                    running.Count, promotions.Count, events.Count(e => e.Products.Count > 0));

                _lastResult = (events, _time.GetUtcNow());
                return events;
            }
            finally
            {
                _gate.Release();
            }
        }

        private bool TryGetRecentResult(out IReadOnlyList<ScrapedEvent> events)
        {
            var last = _lastResult;
            events = last?.Events;
            return last != null && _time.GetUtcNow() - last.Value.ReadAt < ResultLifetime;
        }

        private async Task<List<GearvnPromotion>> ReadPromotionsAsync(CancellationToken cancellationToken)
        {
            var client = _httpClientFactory.CreateClient(GearvnScraper.PlatformName);
            var all = new List<GearvnPromotion>();

            for (int page = 1; page <= MaxListPages; page++)
            {
                string url = GearvnPromotionParser.ListPageUrl(page);
                IReadOnlyList<GearvnPromotion> promotions;
                try
                {
                    using var response = await client.GetAsync(url, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    promotions = GearvnPromotionParser.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                }
                catch (Exception ex) when (page > 1 && ex is not OperationCanceledException)
                {
                    _logger.LogWarning("[GearVN] Could not read promotion page {Page}: {Message}", page, ex.Message);
                    break; // page 1 is already loaded – use what we have
                }

                if (promotions.Count == 0)
                {
                    if (page == 1) throw new InvalidOperationException("Could not read any promotion from the GearVN promotions page (layout changed or blocked).");
                    break; // no more pages
                }
                all.AddRange(promotions);
            }
            return all;
        }

        private async Task<IReadOnlyList<ScrapedProduct>> GetProductsAsync(GearvnPromotion promotion, DateTimeOffset now, CancellationToken cancellationToken)
        {
            string offer = Shorten(DescribeOffer(promotion));
            var result = new List<ScrapedProduct>();

            var candidates = promotion.Products
                .Where(p => string.Equals(p.Role, "condition", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Url)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxProductCandidatesPerEvent);

            foreach (var path in candidates)
            {
                if (result.Count >= MaxProductsPerEvent) break;
                if (!_productScraper.TryNormalizeProductUrl(GearvnUrlParser.BaseUrl + path, out var url)) continue;

                var details = await GetProductDetailsAsync(url, now, cancellationToken);
                if (details == null || !details.IsInStock) continue;

                result.Add(new ScrapedProduct
                {
                    ExternalId = details.ExternalId,
                    Name = details.Name,
                    Price = details.Price,
                    ImageUrl = details.ImageUrl,
                    Url = url,
                    Description = offer, // the product card shows the attached offer, e.g. "Tặng chuột Logitech G304"
                    IsAvailable = true
                });
            }
            return result;
        }

        private async Task<ScrapedProduct> GetProductDetailsAsync(string url, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (_productDetails.TryGetValue(url, out var cached) && now - cached.FetchedAt < cached.Lifetime)
                return cached.Product; // null = the previous read failed, not time to retry yet

            try
            {
                var product = await _productScraper.GetProductAsync(url, cancellationToken);
                _productDetails[url] = (product, now, ProductDetailsLifetime);
                return product;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                bool notFound = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound };
                var retryAfter = notFound ? NotFoundLifetime : FailureLifetime;
                _productDetails[url] = (null, now, retryAfter);
                _logger.LogWarning("[GearVN] Could not read promotion product {Url}: {Message} – retrying in {Minutes} minutes.",
                    url, ex.Message, retryAfter.TotalMinutes);
                return null;
            }
        }

        // Offer text shown on the product card: the promotion's "offer" (internal code prefix removed, e.g. "PBK-20260619-0083 · ");
        // otherwise the gift name ("Tặng: Chuột G304", or the gift's deal label, e.g. "Đồng giá 990.000đ: Bàn phím K3")
        private static string DescribeOffer(GearvnPromotion promotion)
        {
            string offer = InternalCodePrefix.Replace(promotion.Offer ?? "", "").Trim();
            if (offer.Length > 0) return offer;

            var gift = promotion.Products.FirstOrDefault(p => string.Equals(p.Role, "gift", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.Name));
            if (gift == null) return null;
            string label = string.IsNullOrWhiteSpace(gift.DealLabel) || gift.DealLabel.Equals("Tặng kèm", StringComparison.OrdinalIgnoreCase) ? "Gift" : gift.DealLabel;
            return $"{label}: {gift.Name}";
        }

        private static readonly System.Text.RegularExpressions.Regex InternalCodePrefix =
            new(@"^[A-Z]{2,6}-\d{6,}-\d+\s*[·\-–:]\s*", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string Shorten(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            return text.Length <= MaxOfferLength ? text : text[..(MaxOfferLength - 1)].TrimEnd() + "…";
        }

        // ScrapedEvent.ExternalId is numeric; GearVN promotions are identified by slug → stable hash (FNV-1a) that does not change between runs
        private static int StableId(string slug)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in slug.ToLowerInvariant()) { hash ^= c; hash *= 16777619; }
                return (int)(hash & 0x7FFFFFFF);
            }
        }
    }
}
