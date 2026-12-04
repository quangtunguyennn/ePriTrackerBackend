using System.Globalization;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>
    /// Strategy cho CellphoneS:
    /// - Product details: reads schema.org (JSON-LD) plus the HTML description of the product page (stable; used when adding products and as a fallback).
    /// - Search (suggestions) and batch prices (price job): through the internal GraphQL API <see cref="ICellphoneSApi"/>.
    /// </summary>
    public class CellphoneSScraper : ISearchablePlatformScraper, IBatchPriceScraper
    {
        /// <summary>Product IDs per batch price request.</summary>
        public const int BatchSize = 50;

        /// <summary>A query without results → drop words from the end, at most this many calls; stop below MinSearchWords.</summary>
        private const int MaxSearchAttempts = 3;
        private const int MinSearchWords = 2;
        private const string NewCondition = "Mới";

        public const string PlatformName = "CellphoneS";

        /// <summary>Property added to the JSON by HtmlJsonLdFetchStrategy: full description HTML (JSON-LD only has one SEO sentence).</summary>
        public const string DescriptionHtmlField = "x-descriptionHtml";

        /// <summary>"Key features" plus the detailed article. Old models / discontinued products have neither block.</summary>
        public const string DescriptionXPath = "//div[@id='cpsKsp'] | //div[@id='cpsContentSEO']";

        /// <summary>Property added by HtmlJsonLdFetchStrategy: gallery image URLs (JSON-LD only has one small 200px image).</summary>
        public const string GalleryField = "x-galleryImages";

        /// <summary>
        /// Product page gallery (checked 03/12/2026): every slide is a div.spotlight whose data-src is the original image, in display order.
        /// </summary>
        public static readonly HtmlListField GalleryList = new("//div[contains(concat(' ', normalize-space(@class), ' '), ' spotlight ')][@data-src]", "data-src");

        /// <summary>Property added by HtmlJsonLdFetchStrategy: "key features" lines.</summary>
        public const string HighlightsField = "x-highlights";

        /// <summary>
        /// "Key features": new layout div.key-selling-points &gt; ul &gt; li (03/12/2026); the old #cpsKsp layout is kept as a fallback.
        /// </summary>
        public static readonly HtmlListField HighlightsList = new(
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' key-selling-points ')]//li | //div[@id='cpsKsp']//li");

        private readonly IHybridFetcher _fetcher;
        private readonly ICellphoneSApi _api;
        private readonly ILogger<CellphoneSScraper> _logger;

        public CellphoneSScraper([FromKeyedServices(PlatformName)] IHybridFetcher fetcher, ICellphoneSApi api, ILogger<CellphoneSScraper> logger)
        {
            _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Searches with the CellphoneS search box. Their search matches strictly (long names / unusual model codes → 0 results),
        /// so the keyword is shortened step by step. Only new products (suggesting used items for a new product is a wrong comparison).
        /// </summary>
        public async Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            var words = (keyword ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

            for (int attempt = 0, count = words.Length; attempt < MaxSearchAttempts && count >= MinSearchWords; attempt++, count--)
            {
                var found = await _api.QuickSearchAsync(string.Join(' ', words.Take(count)), cancellationToken);
                var products = found
                    .Where(p => p.Condition == null || p.Condition.Equals(NewCondition, StringComparison.OrdinalIgnoreCase))
                    .Select(ToScrapedProduct)
                    .Where(p => p != null)
                    .Take(limit)
                    .ToList();

                if (products.Count > 0) return products;
            }

            return Array.Empty<ScrapedProduct>();
        }

        /// <summary>
        /// Prices of many products in a few requests: look up product IDs (once per link, then the caller stores them) and fetch prices in batches of 50.
        /// Links that cannot be resolved / occasional failed batches → skipped (the caller reads the JSON-LD). A complete price failure → throws.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, BatchPriceResult>> GetCurrentPricesAsync(IReadOnlyList<BatchPriceRequest> items, CancellationToken cancellationToken = default)
        {
            var urlById = new Dictionary<long, string>();
            foreach (var item in items ?? Array.Empty<BatchPriceRequest>())
            {
                if (!TryNormalizeProductUrl(item.ProductUrl, out var url)) continue;

                long? id = long.TryParse(item.PlatformProductId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var known) && known > 0
                    ? known
                    : await TryLookupProductIdAsync(url, cancellationToken);

                if (id is long productId) urlById[productId] = item.ProductUrl;
            }

            var results = new Dictionary<string, BatchPriceResult>(StringComparer.OrdinalIgnoreCase);
            Exception firstError = null;
            int failedBatches = 0, batches = 0;

            foreach (var chunk in urlById.Keys.Chunk(BatchSize))
            {
                batches++;
                IReadOnlyList<CellphoneSApiProduct> products;
                try
                {
                    products = await _api.GetProductsByIdsAsync(chunk, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    firstError ??= ex;
                    failedBatches++;
                    continue;
                }

                foreach (var p in products)
                {
                    if (!urlById.TryGetValue(p.ProductId, out var requestedUrl)) continue;
                    var scraped = ToScrapedProduct(p);
                    if (scraped == null) continue;

                    results[requestedUrl] = new BatchPriceResult { Product = scraped, PlatformProductId = p.ProductId.ToString(CultureInfo.InvariantCulture) };
                }
            }

            // Every batch failed = the API is broken → let the caller switch to single fetches
            if (batches > 0 && failedBatches == batches && firstError != null) throw firstError;
            return results;
        }

        private async Task<long?> TryLookupProductIdAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                return await _api.GetProductIdByUrlAsync(url, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not resolve the CellphoneS product ID for {Url}", url);
                return null;
            }
        }

        /// <summary>API product → ScrapedProduct. Price 0 = not for sale (out of stock) → Price null, like JSON-LD.</summary>
        public static ScrapedProduct ToScrapedProduct(CellphoneSApiProduct p)
        {
            string url = CellphoneSApiParser.ProductUrl(p.UrlPath);
            if (url == null || !CellphoneSUrlParser.TryGetSlug(url, out var slug)) return null;

            return new ScrapedProduct
            {
                ExternalId = slug,
                Name = p.Name?.Trim(),
                Price = p.DisplayPrice > 0 ? p.DisplayPrice : null,
                OriginalPrice = p.RootPrice > 0 ? p.RootPrice : null,
                ImageUrl = CellphoneSApiParser.ImageUrl(p.Thumbnail),
                Url = CellphoneSUrlParser.NormalizeProductUrl(slug)
            };
        }

        public string Platform => PlatformName;

        public bool CanHandle(string productUrl) => CellphoneSUrlParser.IsCellphoneSUrl(productUrl);

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            normalizedUrl = CellphoneSUrlParser.TryGetSlug(productUrl, out var slug)
                ? CellphoneSUrlParser.NormalizeProductUrl(slug)
                : null;
            return normalizedUrl != null;
        }

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            if (!CellphoneSUrlParser.TryGetSlug(productUrl, out var slug))
                throw new ArgumentException("The CellphoneS link does not contain a product ID.", nameof(productUrl));

            string url = CellphoneSUrlParser.NormalizeProductUrl(slug);
            JsonElement product = await _fetcher.FetchJsonAsync(url, cancellationToken: cancellationToken);
            JsonElement? offer = JsonLdProductReader.FirstOffer(product);

            return new ScrapedProduct
            {
                ExternalId = slug,
                Name = GetString(product, "name"),
                Price = offer is JsonElement o ? ParsePrice(o) : null,
                ImageUrl = GetImage(product),
                ImageUrls = GalleryImages(product),
                Highlights = ProductGallery.NormalizeHighlights(ProductGallery.StringArray(product, HighlightsField)),
                Description = GetString(product, DescriptionHtmlField) ?? GetString(product, "description"),
                Url = url,
                IsAvailable = offer is JsonElement a ? ParseAvailability(GetString(a, "availability")) : null
            };
        }

        /// <summary>
        /// schema.org ItemAvailability, e.g. "https://schema.org/InStock". PreOrder (not yet available) counts as out of stock
        /// – consistent with Tiki's "upcoming". Unknown values → null.
        /// </summary>
        public static bool? ParseAvailability(string availability)
        {
            if (string.IsNullOrWhiteSpace(availability)) return null;

            return availability.Trim().Split('/').Last().ToLowerInvariant() switch
            {
                "instock" or "limitedavailability" or "onlineonly" or "instoreonly" => true,
                "outofstock" or "soldout" or "discontinued" or "preorder" => false,
                _ => null
            };
        }

        /// <summary>
        /// JSON-LD prices may be strings or numbers. Price 0 = not for sale (discontinued) → treated as no price.
        /// </summary>
        private static decimal? ParsePrice(JsonElement offer)
        {
            if (!offer.TryGetProperty("price", out var p)) return null;

            decimal value;
            if (p.ValueKind == JsonValueKind.Number) value = p.GetDecimal();
            else if (p.ValueKind != JsonValueKind.String || !decimal.TryParse(p.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value)) return null;

            return value > 0 ? value : null;
        }

        /// <summary>Gallery images from the HTML; no gallery on the page (layout change) → JSON-LD images.</summary>
        public static List<string> GalleryImages(JsonElement product)
        {
            var gallery = ProductGallery.NormalizeImages(ProductGallery.StringArray(product, GalleryField));
            return gallery.Count > 0 ? gallery : ProductGallery.NormalizeImages(ProductGallery.JsonLdImages(product));
        }

        // "image" may be a string, a string array or an ImageObject { url }
        private static string GetImage(JsonElement product)
        {
            if (!product.TryGetProperty("image", out var image)) return null;
            if (image.ValueKind == JsonValueKind.Array) image = image.EnumerateArray().FirstOrDefault();
            if (image.ValueKind == JsonValueKind.String) return image.GetString();
            return image.ValueKind == JsonValueKind.Object ? GetString(image, "url") : null;
        }

        private static string GetString(JsonElement element, string property)
            => element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }
}