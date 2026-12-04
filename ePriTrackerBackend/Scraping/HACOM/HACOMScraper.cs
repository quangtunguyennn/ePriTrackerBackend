using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Hacom
{
    /// <summary>
    /// HACOM strategy: reads schema.org data (JSON-LD) from the product page,
    /// and searches products (for suggestions) by rendering the search page with Playwright and reading the HTML.
    /// </summary>
    public class HacomScraper : ISearchablePlatformScraper
    {
        public const string PlatformName = "HACOM";

        /// <summary>
        /// User-Agent that honestly identifies the app when loading product pages (no browser impersonation). 28/11/2026: Cloudflare returned 403 to
        /// app requests sending a "Chrome 120" UA (the UA claims Chrome but the connection is not Chrome), while normal requests still got 200.
        /// If the honest UA still gets 403 → HACOM does not allow it, PlatformBlockTracker pauses automatically, no workaround.
        /// </summary>
        public const string HonestUserAgent = "ePriTracker/1.0 (student price-tracking project; +https://github.com/quangtunguyennn/ePriTracker)";

        /// <summary>Property HtmlJsonLdFetchStrategy adds to the JSON: full description HTML (JSON-LD only has one SEO sentence).</summary>
        public const string DescriptionHtmlField = "x-descriptionHtml";

        /// <summary>XPath to HACOM's product description block.</summary>
        public const string DescriptionXPath = "//div[contains(@class, 'product-desc')] | //div[@id='tab-content-desc']";

        /// <summary>
        /// Search page URL template, {0} = URL-encoded keyword. Can be overridden with "Scraping:Platforms:HACOM:SearchUrlTemplate"
        /// (no recompile needed). Verified 31/10/2026: /tim?q=... is the result page; robots.txt allows it (only /api/, /ajax/, /admin/ are blocked).
        /// </summary>
        private const string DefaultSearchUrlTemplate = "https://hacom.vn/tim?q={0}";

        private readonly IHybridFetcher _fetcher;
        private readonly IPageRenderer _renderer;
        private readonly ILogger<HacomScraper> _logger;
        private readonly string _searchUrlTemplate;

        public HacomScraper(
            [FromKeyedServices(PlatformName)] IHybridFetcher fetcher,
            IPageRenderer renderer,
            IConfiguration configuration,
            ILogger<HacomScraper> logger)
        {
            _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
            _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            string configured = configuration?[$"Scraping:Platforms:{PlatformName}:SearchUrlTemplate"];
            _searchUrlTemplate = !string.IsNullOrWhiteSpace(configured) && configured.Contains("{0}") ? configured : DefaultSearchUrlTemplate;
        }

        public string Platform => PlatformName;

        public bool CanHandle(string productUrl) => HacomUrlParser.IsHacomUrl(productUrl);

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            normalizedUrl = HacomUrlParser.TryGetSlug(productUrl, out var slug)
                ? HacomUrlParser.NormalizeProductUrl(slug)
                : null;
            return normalizedUrl != null;
        }

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            if (!HacomUrlParser.TryGetSlug(productUrl, out var slug))
                throw new ArgumentException("The HACOM link does not contain a product ID.", nameof(productUrl));

            string url = HacomUrlParser.NormalizeProductUrl(slug);
            JsonElement product = await _fetcher.FetchJsonAsync(url, cancellationToken: cancellationToken);
            JsonElement? offer = JsonLdProductReader.FirstOffer(product);

            return new ScrapedProduct
            {
                ExternalId = slug,
                Name = GetString(product, "name"),
                Price = offer is JsonElement o ? ParsePrice(o) : null,
                ImageUrl = GetImage(product),
                ImageUrls = ProductGallery.NormalizeImages(ProductGallery.JsonLdImages(product)),
                Description = GetString(product, DescriptionHtmlField) ?? GetString(product, "description"),
                Url = url,
                IsAvailable = offer is JsonElement a ? ParseAvailability(GetString(a, "availability")) : null
            };
        }

        /// <summary>
        /// Renders the search page with Playwright (<see cref="PageRenderOptions.Search"/>). HACOM's search page (Next.js) loads results
        /// with JavaScript – HTML fetched with HttpClient only has the page shell (checked 31/10/2026), so HttpClient is no longer tried first
        /// (~1 second + ~900 KB each time, always empty). Data comes from /api/ – blocked by robots.txt → the API is not called directly.
        /// Does not go through HybridFetcher, so no telemetry is recorded.
        /// </summary>
        public async Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions options = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(keyword) || limit <= 0) return Array.Empty<ScrapedProduct>();

            string searchUrl = SearchResultHtmlParser.BuildSearchUrl(_searchUrlTemplate, keyword);
            var sw = Stopwatch.StartNew();

            string html = await _renderer.RenderAsync(searchUrl, PageRenderOptions.Search, cancellationToken);
            var results = SearchResultHtmlParser.Parse(html, searchUrl, ResolveProductLink, limit);
            _logger.LogInformation("[HACOM] Search '{Keyword}': {Count} products via Playwright ({Ms}ms)", keyword, results.Count, sw.ElapsedMilliseconds);

            if (results.Count == 0)
                SearchResultHtmlParser.DumpForDebug(_logger, PlatformName, searchUrl, html);

            return results;
        }

        // Accept only HACOM product page links; return the canonical link + slug as the external ID (same as GetProductAsync)
        private static (string Url, string ExternalId)? ResolveProductLink(string url)
        {
            if (HacomUrlParser.IsHacomUrl(url) && HacomUrlParser.TryGetSlug(url, out var slug))
                return (HacomUrlParser.NormalizeProductUrl(slug), slug);

            return null;
        }

        /// <summary>
        /// schema.org ItemAvailability. One shared rule for in stock / out of stock / pre-order.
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
        /// The JSON-LD price can be a string or a number.
        /// </summary>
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