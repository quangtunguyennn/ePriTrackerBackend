using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Gearvn
{
    /// <summary>
    /// GearVN strategy: product pages have JSON-LD "Product" + one "Offer" (read with HtmlJsonLdFetchStrategy like HACOM);
    /// the search page is server-rendered (Next.js) → its HTML is read by <see cref="SearchResultHtmlParser"/>, no Playwright needed.
    /// robots.txt allows /products and /search (only /api/, cart and account are blocked), no Crawl-delay.
    /// The site is behind Cloudflare: HttpClient currently gets through; if blocked the request fails → the job keeps the old price, suggestions skip this platform.
    /// </summary>
    public class GearvnScraper : ISearchablePlatformScraper
    {
        public const string PlatformName = "GearVN";

        /// <summary>Search page (checked 31/10/2026: /search?q=... returns HTML with product cards, original + discounted price).</summary>
        public const string SearchUrlTemplate = "https://gearvn.com/search?q={0}";

        private readonly IHybridFetcher _fetcher;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<GearvnScraper> _logger;

        public GearvnScraper(
            [FromKeyedServices(PlatformName)] IHybridFetcher fetcher,
            IHttpClientFactory httpClientFactory,
            ILogger<GearvnScraper> logger)
        {
            _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public string Platform => PlatformName;

        public bool CanHandle(string productUrl) => GearvnUrlParser.IsGearvnUrl(productUrl);

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            normalizedUrl = GearvnUrlParser.TryGetHandle(productUrl, out var handle)
                ? GearvnUrlParser.NormalizeProductUrl(handle)
                : null;
            return normalizedUrl != null;
        }

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            if (!GearvnUrlParser.TryGetHandle(productUrl, out var handle))
                throw new ArgumentException("The GearVN link is not a product page.", nameof(productUrl));

            string url = GearvnUrlParser.NormalizeProductUrl(handle);
            JsonElement product = await _fetcher.FetchJsonAsync(url, cancellationToken: cancellationToken);
            return ToScrapedProduct(product, handle, url);
        }

        /// <summary>JSON-LD Product → ScrapedProduct (pure function for tests). Description: JSON-LD only has a short paragraph – the page has no full description block in its HTML.</summary>
        public static ScrapedProduct ToScrapedProduct(JsonElement product, string handle, string url)
        {
            JsonElement? offer = JsonLdProductReader.FirstOffer(product);

            return new ScrapedProduct
            {
                ExternalId = handle,
                Name = GetString(product, "name"),
                Price = offer is JsonElement o ? ParsePrice(o) : null,
                ImageUrl = GetImage(product),
                ImageUrls = ProductGallery.NormalizeImages(ProductGallery.JsonLdImages(product)),
                Description = GetString(product, "description"),
                Url = url,
                IsAvailable = offer is JsonElement a ? ParseAvailability(GetString(a, "availability")) : null
            };
        }

        /// <summary>Reads the search page HTML with HttpClient. Does not go through HybridFetcher, so no telemetry is recorded (same as HACOM).</summary>
        public async Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(keyword) || limit <= 0) return Array.Empty<ScrapedProduct>();

            string searchUrl = SearchResultHtmlParser.BuildSearchUrl(SearchUrlTemplate, keyword);
            var sw = Stopwatch.StartNew();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options?.Timeout is TimeSpan timeout)
                timeoutCts.CancelAfter(timeout);

            var client = _httpClientFactory.CreateClient(PlatformName);
            using var response = await client.GetAsync(searchUrl, timeoutCts.Token);
            response.EnsureSuccessStatusCode(); // blocked / error → SuggestionFinder logs it and skips this platform

            string html = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var results = SearchResultHtmlParser.Parse(html, searchUrl, ResolveProductLink, limit);

            _logger.LogInformation("[GearVN] Search '{Keyword}': {Count} products ({Ms}ms, HTML {Kb} KB)", keyword, results.Count, sw.ElapsedMilliseconds, html.Length / 1024);
            if (results.Count == 0)
                SearchResultHtmlParser.DumpForDebug(_logger, PlatformName, searchUrl, html);

            return results;
        }

        // Accept only GearVN product page links; return the canonical link + handle as the external ID (same as GetProductAsync)
        private static (string Url, string ExternalId)? ResolveProductLink(string url)
        {
            if (GearvnUrlParser.TryGetHandle(url, out var handle))
                return (GearvnUrlParser.NormalizeProductUrl(handle), handle);

            return null;
        }

        /// <summary>schema.org ItemAvailability (same convention as CellphoneS, HACOM).</summary>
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

        /// <summary>The JSON-LD price can be a string or a number.</summary>
        private static decimal? ParsePrice(JsonElement offer)
        {
            if (!offer.TryGetProperty("price", out var p)) return null;

            decimal value;
            if (p.ValueKind == JsonValueKind.Number) value = p.GetDecimal();
            else if (p.ValueKind != JsonValueKind.String || !decimal.TryParse(p.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value)) return null;

            return value > 0 ? value : null;
        }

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
