using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.Gearvn
{
    /// <summary>
    /// GearVN link rules (Next.js website, Haravan data):
    /// - Product page: https://gearvn.com/products/{handle}; the Haravan form /collections/{category}/products/{handle} points to
    ///   the same product. Other pages (categories /collections/..., /pages/..., /blogs/...) are rejected right here.
    /// - Each variant (colour, configuration) is a separate product with its own handle → drop the query (including ?variant=).
    /// - Product ID = handle (lower case).
    /// </summary>
    public static class GearvnUrlParser
    {
        public const string BaseUrl = "https://gearvn.com";

        private static readonly Regex HandleRegex = new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled);

        public static bool IsGearvnUrl(string url)
        {
            if (!TryParseAbsolute(url, out var uri)) return false;
            return uri.Host.Equals("gearvn.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("www.gearvn.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Gets the handle (lower case) from a /products/{handle} or /collections/{x}/products/{handle} link.</summary>
        public static bool TryGetHandle(string url, out string handle)
        {
            handle = null;
            if (!IsGearvnUrl(url) || !TryParseAbsolute(url, out var uri)) return false;

            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            bool isProductPath =
                (segments.Length == 2 && segments[0].Equals("products", StringComparison.OrdinalIgnoreCase))
                || (segments.Length == 4 && segments[0].Equals("collections", StringComparison.OrdinalIgnoreCase)
                                         && segments[2].Equals("products", StringComparison.OrdinalIgnoreCase));
            if (!isProductPath) return false;

            string candidate = segments[^1].ToLowerInvariant();
            if (!HandleRegex.IsMatch(candidate)) return false;

            handle = candidate;
            return true;
        }

        /// <summary>Canonical link stored in the DB: https://gearvn.com/products/{handle}</summary>
        public static string NormalizeProductUrl(string handle) => $"{BaseUrl}/products/{handle}";

        private static bool TryParseAbsolute(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            // Users often paste a title after the link → take the first link part
            string candidate = url.Trim().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)[0];
            if (!candidate.Contains("://")) candidate = "https://" + candidate; // "gearvn.com/..." pasted without a scheme

            return Uri.TryCreate(candidate, UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
    }
}
