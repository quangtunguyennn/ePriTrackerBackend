using System.Text.RegularExpressions;
using System.Web;

namespace ePriTrackerBackend.Scraping.Tiki
{
    /// <summary>
    /// Every rule about Tiki links in one place (previously spread across ProductRepository, PriceCrawlerService,
    /// SuggestionCrawlService, EventRepository).
    /// </summary>
    public static class TikiUrlParser
    {
        public const string BaseUrl = "https://tiki.vn";
        public const string DefaultEventTitle = "Tiki Promotion";

        private static readonly Regex ProductIdRegex = new Regex(@"-p(\d+)\.html", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Host is tiki.vn or a subdomain. Links without "https://" are accepted too.</summary>
        public static bool IsTikiUrl(string url)
        {
            if (!TryParseAbsolute(url, out var uri)) return false;
            string host = uri.Host;
            return host.Equals("tiki.vn", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiki.vn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Gets the product ID from the "-p123.html" part (case-insensitive).</summary>
        public static bool TryGetProductId(string url, out string productId)
        {
            var match = string.IsNullOrEmpty(url) ? Match.Empty : ProductIdRegex.Match(url);
            productId = match.Success ? match.Groups[1].Value : null;
            return match.Success;
        }

        /// <summary>Canonical link stored in the database: https://tiki.vn/product-p{id}.html</summary>
        public static string NormalizeProductUrl(string productId) => $"{BaseUrl}/product-p{productId}.html";

        /// <summary>
        /// Product detail API path. Keeps the spid parameter (seller ID) when present,
        /// because the same product has a different price per seller.
        /// </summary>
        /// <exception cref="ArgumentException">The link does not contain a product ID.</exception>
        public static string BuildProductApiPath(string productUrl)
        {
            if (!TryGetProductId(productUrl, out var productId))
                throw new ArgumentException("The Tiki link does not contain a product ID.", nameof(productUrl));

            string spid = TryParseAbsolute(productUrl, out var uri)
                ? HttpUtility.ParseQueryString(uri.Query)["spid"]
                : null;

            return string.IsNullOrEmpty(spid)
                ? $"/api/v2/products/{productId}"
                : $"/api/v2/products/{productId}?spid={spid}";
        }

        public static string BuildSearchApiPath(string keyword, int limit)
            => $"/api/v2/products?limit={limit}&q={Uri.EscapeDataString(keyword)}";

        /// <summary>
        /// The public listing API filtered by product IDs: several products (price, original price, inventory status) in one request.
        /// Checked 06/12/2026: 40 IDs → all 40 returned in ~0.7 s, ~11 KB. robots.txt only disallows /api/v2/me/ and /api/v2/reviews/writable.
        /// </summary>
        public static string BuildBatchApiPath(IReadOnlyCollection<string> productIds)
            => $"/api/v2/products?ids={string.Join(",", productIds)}&limit={productIds.Count}";

        /// <summary>Turns Tiki's url_path into a full link. Absolute links are returned unchanged.</summary>
        public static string ToAbsoluteUrl(string urlPath)
        {
            if (string.IsNullOrWhiteSpace(urlPath)) return string.Empty;
            if (urlPath.StartsWith("http://") || urlPath.StartsWith("https://")) return urlPath;
            return $"{BaseUrl}/{urlPath.TrimStart('/')}";
        }

        /// <summary>
        /// Builds an event title from the banner link: ".../fonterra-chinh-hang?x=1" → "Fonterra Chinh Hang".
        /// </summary>
        public static string FormatEventTitle(string rawUrl)
        {
            if (string.IsNullOrEmpty(rawUrl)) return DefaultEventTitle;

            try
            {
                // Last segment of the URL (e.g. fonterra-chinh-hang)
                string slug = rawUrl.Split('/').LastOrDefault()?.Split('?').FirstOrDefault();
                if (string.IsNullOrEmpty(slug)) return DefaultEventTitle;

                // Split on dashes and capitalize the first letter of each word
                var words = slug.Split('-')
                    .Where(w => !string.IsNullOrEmpty(w))
                    .Select(w => char.ToUpper(w[0]) + w.Substring(1));

                return string.Join(" ", words);
            }
            catch
            {
                return DefaultEventTitle;
            }
        }

        private static bool TryParseAbsolute(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            string candidate = url.Trim();
            if (!candidate.Contains("://")) candidate = "https://" + candidate; // users paste "tiki.vn/..." without a scheme

            return Uri.TryCreate(candidate, UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
    }
}
