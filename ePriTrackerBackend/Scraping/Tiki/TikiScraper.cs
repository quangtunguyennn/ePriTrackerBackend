using System.Runtime.ExceptionServices;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Tiki
{
    /// <summary>
    /// Tiki strategy: product details and search through the API (hybrid: HttpClient → Playwright)
    /// and promotional event pages (Playwright).
    /// </summary>
    public class TikiScraper : ISearchablePlatformScraper, IEventScraper, IBatchPriceScraper
    {
        public const string PlatformName = "Tiki";

        /// <summary>Products per batch request of the listing API (one request instead of one per product).</summary>
        public const int BatchSize = 40;

        // The event banner API lives on another domain (tka.tiki.vn)
        private const string EventBannerApiUrl = "https://tka.tiki.vn/widget/api/v1/banners-group?group=banner_carousel_2_8";

        private readonly IHybridFetcher _fetcher;
        private readonly ITikiBrowserService _browser;
        private readonly ILogger<TikiScraper> _logger;

        // Every platform has its own fetcher (strategy order) → resolve the registration keyed "Tiki"
        public TikiScraper(
            [FromKeyedServices(PlatformName)] IHybridFetcher fetcher,
            ITikiBrowserService browser,
            ILogger<TikiScraper> logger)
        {
            _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
            _browser = browser ?? throw new ArgumentNullException(nameof(browser));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public string Platform => PlatformName;

        public bool CanHandle(string productUrl) => TikiUrlParser.IsTikiUrl(productUrl);

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            normalizedUrl = TikiUrlParser.TryGetProductId(productUrl, out var productId)
                ? TikiUrlParser.NormalizeProductUrl(productId)
                : null;
            return normalizedUrl != null;
        }

        /// <summary>
        /// Current prices of many products through the listing API (<see cref="TikiUrlParser.BuildBatchApiPath"/>), <see cref="BatchSize"/> per request,
        /// through the same HttpClient → Playwright fetcher as single products. Products the listing does not return (e.g. discontinued
        /// ones) are left out, so the price job fetches them one by one. One failed batch is skipped; if every batch fails, the first
        /// error is thrown and the caller falls back to single fetches. Batch results have no description / gallery (the old ones are kept).
        /// </summary>
        public async Task<IReadOnlyDictionary<string, BatchPriceResult>> GetCurrentPricesAsync(IReadOnlyList<BatchPriceRequest> items, CancellationToken cancellationToken = default)
        {
            var urlById = new Dictionary<string, string>();
            foreach (var item in items ?? Array.Empty<BatchPriceRequest>())
            {
                if (TikiUrlParser.TryGetProductId(item.ProductUrl, out var id)) urlById[id] = item.ProductUrl;
            }

            var results = new Dictionary<string, BatchPriceResult>(StringComparer.OrdinalIgnoreCase);
            Exception firstError = null;
            int batches = 0, failedBatches = 0;

            foreach (var chunk in urlById.Keys.Chunk(BatchSize))
            {
                batches++;
                JsonElement root;
                try
                {
                    root = await _fetcher.FetchJsonAsync(TikiUrlParser.BuildBatchApiPath(chunk), cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    firstError ??= ex;
                    failedBatches++;
                    continue;
                }

                foreach (var p in ReadProductArray(root))
                {
                    string id = p.TryGetProperty("id", out var idElement) ? idElement.ToString() : null;
                    if (id == null || !urlById.TryGetValue(id, out var requestedUrl)) continue;

                    string status = GetString(p, "inventory_status");
                    results[requestedUrl] = new BatchPriceResult
                    {
                        PlatformProductId = id,
                        Product = new ScrapedProduct
                        {
                            ExternalId = id,
                            Name = GetString(p, "name"),
                            Price = GetDecimal(p, "price"),
                            OriginalPrice = GetDecimal(p, "original_price"),
                            ImageUrl = GetString(p, "thumbnail_url"),
                            Url = TikiUrlParser.NormalizeProductUrl(id),
                            IsAvailable = ParseInventoryStatus(status),
                            IsDiscontinued = IsDiscontinuedStatus(status)
                        }
                    };
                }
            }

            if (batches > 0 && failedBatches == batches) ExceptionDispatchInfo.Capture(firstError).Throw();
            if (failedBatches > 0)
                _logger.LogWarning("[TikiScraper] {Failed}/{Total} price batches failed ({Message}) – those products are fetched one by one.", failedBatches, batches, firstError?.Message);
            return results;
        }

        private static IEnumerable<JsonElement> ReadProductArray(JsonElement root)
            => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray()
                : Enumerable.Empty<JsonElement>();

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            string apiPath = TikiUrlParser.BuildProductApiPath(productUrl);
            TikiUrlParser.TryGetProductId(productUrl, out var productId);

            JsonElement root = await _fetcher.FetchJsonAsync(apiPath, cancellationToken: cancellationToken);

            return new ScrapedProduct
            {
                ExternalId = productId,
                Name = GetString(root, "name"),
                Price = GetDecimal(root, "price"),
                OriginalPrice = GetDecimal(root, "original_price"),
                ImageUrl = GetString(root, "thumbnail_url"),
                ImageUrls = ProductGallery.NormalizeImages(GetGalleryImages(root)),
                Highlights = ProductGallery.NormalizeHighlights(GetHighlights(root)),
                Description = GetString(root, "description"),
                Url = TikiUrlParser.NormalizeProductUrl(productId),
                IsAvailable = ParseInventoryStatus(GetString(root, "inventory_status")),
                IsDiscontinued = IsDiscontinuedStatus(GetString(root, "inventory_status"))
            };
        }

        /// <summary>
        /// Tiki product API: "images" is an array of objects, each holding several sizes of the same image
        /// (base_url original, large_url 1200px, medium_url, thumbnail_url) → take large_url, falling back to base_url.
        /// </summary>
        public static IEnumerable<string> GetGalleryImages(JsonElement root)
        {
            if (!root.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array) yield break;
            foreach (var image in images.EnumerateArray())
            {
                if (image.ValueKind != JsonValueKind.Object) continue;
                var url = GetString(image, "large_url") ?? GetString(image, "base_url");
                if (url != null) yield return url;
            }
        }

        /// <summary>Tiki product API: "highlight": { "items": [ "line 1", ... ] } – the "key features".</summary>
        public static IEnumerable<string> GetHighlights(JsonElement root)
        {
            if (!root.TryGetProperty("highlight", out var highlight) || highlight.ValueKind != JsonValueKind.Object) yield break;
            foreach (var line in ProductGallery.StringArray(highlight, "items")) yield return line;
        }

        /// <summary>"discontinue" / "discontinued" = Tiki stopped selling the product (unlike "out_of_stock", "upcoming").</summary>
        public static bool IsDiscontinuedStatus(string status)
            => status?.Trim().ToLowerInvariant() is "discontinue" or "discontinued";

        /// <summary>
        /// inventory_status of the Tiki product API. "upcoming" (back soon) also counts as out of stock – agreed with the team.
        /// Unknown / missing values → null (no conclusion; the price-based rule decides).
        /// </summary>
        public static bool? ParseInventoryStatus(string status) => status?.Trim().ToLowerInvariant() switch
        {
            "available" => true,
            "out_of_stock" or "discontinue" or "discontinued" or "upcoming" => false,
            _ => null
        };

        public async Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            string apiPath = TikiUrlParser.BuildSearchApiPath(keyword, limit);
            JsonElement root = await _fetcher.FetchJsonAsync(apiPath, options, cancellationToken);
            return ParseProductList(root);
        }

        public async Task<IReadOnlyList<ScrapedEvent>> GetCurrentEventsAsync(CancellationToken cancellationToken = default)
        {
            var events = new List<ScrapedEvent>();

            try
            {
                JsonElement root = await _fetcher.FetchJsonAsync(EventBannerApiUrl, cancellationToken: cancellationToken);

                // Capture the raw JSON returned by Tiki
                string rawJson = root.ValueKind != JsonValueKind.Undefined ? root.GetRawText() : "Empty response (blocked by WAF)";

                if (root.TryGetProperty("data", out JsonElement dataArray) && dataArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var groupItem in dataArray.EnumerateArray())
                    {
                        if (!groupItem.TryGetProperty("banners", out JsonElement bannersArray) || bannersArray.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var item in bannersArray.EnumerateArray())
                        {
                            int tikiId = item.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;
                            string rawTitleUrl = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? "" : "";
                            string imageUrl = item.TryGetProperty("image_url", out var imgProp) ? imgProp.GetString() ?? "" : "";
                            string eventUrl = item.TryGetProperty("url", out var urlProp) ? urlProp.GetString() ?? "" : "";

                            if (tikiId > 0 && !string.IsNullOrEmpty(eventUrl))
                            {
                                events.Add(new ScrapedEvent
                                {
                                    ExternalId = tikiId,
                                    Title = TikiUrlParser.FormatEventTitle(rawTitleUrl),
                                    Url = eventUrl,
                                    ImageUrl = imageUrl
                                });
                            }
                        }
                    }
                }

                // No event found → throw Tiki's raw JSON so the Admin can see it in Swagger/UI
                if (events.Count == 0)
                {
                    throw new Exception($"Tiki returned: {rawJson}");
                }

                return events;
            }
            catch (Exception ex)
            {
                // Keep the previous behaviour: only the message goes out, for the controller to return
                throw new Exception(ex.Message);
            }
        }

        public async Task<IReadOnlyList<ScrapedProduct>> GetEventProductsAsync(string eventUrl, CancellationToken cancellationToken = default)
        {
            try
            {
                // Playwright extracts the landing page DOM and returns API-like JSON { data: [...] }
                JsonElement root = await _browser.ScrapeEventPageAsync(eventUrl);
                return ParseProductList(root);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[TikiScraper] Failed to scrape event products: {Url}", eventUrl);
                return Array.Empty<ScrapedProduct>();
            }
        }

        /// <summary>
        /// Reads the "data" array shared by API search results and event page DOM scans.
        /// Items without "id" are skipped.
        /// </summary>
        private static IReadOnlyList<ScrapedProduct> ParseProductList(JsonElement root)
        {
            var products = new List<ScrapedProduct>();

            if (!root.TryGetProperty("data", out JsonElement dataArray) || dataArray.ValueKind != JsonValueKind.Array)
                return products;

            foreach (var item in dataArray.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idProp)) continue;

                products.Add(new ScrapedProduct
                {
                    ExternalId = idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var id) ? id.ToString() : idProp.ToString(),
                    Name = GetString(item, "name"),
                    Price = GetDecimal(item, "price"),
                    OriginalPrice = GetDecimal(item, "original_price"),
                    ImageUrl = GetString(item, "thumbnail_url"),
                    Url = TikiUrlParser.ToAbsoluteUrl(GetString(item, "url_path"))
                });
            }

            return products;
        }

        private static string GetString(JsonElement element, string property)
            => element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

        private static decimal? GetDecimal(JsonElement element, string property)
            => element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.Number ? prop.GetDecimal() : null;
    }
}
