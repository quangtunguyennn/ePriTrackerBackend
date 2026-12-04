using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>
    /// CellphoneS link rules (checked 20/10/2026):
    /// - Product pages look like https://cellphones.com.vn/{slug}.html – exactly ONE path segment.
    ///   Category pages with several segments (/laptop/asus.html) are rejected here.
    /// - Product ID = slug (the JSON-LD "sku" is sometimes an internal code like "VGA.AS.164", so it is not used).
    /// - Query strings, "#...", trailing "/", upper case, http:// and www. all point to the same page → normalized to one form.
    /// </summary>
    public static class CellphoneSUrlParser
    {
        public const string BaseUrl = "https://cellphones.com.vn";

        private static readonly Regex SlugRegex = new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled);

        public static bool IsCellphoneSUrl(string url)
        {
            if (!TryParseAbsolute(url, out var uri)) return false;
            return uri.Host.Equals("cellphones.com.vn", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("www.cellphones.com.vn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Gets the slug (lower case) from a /{slug}.html link.</summary>
        public static bool TryGetSlug(string url, out string slug)
        {
            slug = null;
            if (!IsCellphoneSUrl(url) || !TryParseAbsolute(url, out var uri)) return false;

            string path = uri.AbsolutePath.Trim('/');
            if (path.Contains('/') || !path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return false;

            string candidate = path[..^".html".Length].ToLowerInvariant();
            if (!SlugRegex.IsMatch(candidate)) return false;

            slug = candidate;
            return true;
        }

        /// <summary>Canonical link stored in the database: https://cellphones.com.vn/{slug}.html</summary>
        public static string NormalizeProductUrl(string slug) => $"{BaseUrl}/{slug}.html";

        private static bool TryParseAbsolute(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            string candidate = url.Trim();
            if (!candidate.Contains("://")) candidate = "https://" + candidate; // users paste "cellphones.com.vn/..." without a scheme

            return Uri.TryCreate(candidate, UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
    }
}
