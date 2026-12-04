using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.Hacom
{
    /// <summary>
    /// HACOM link rules:
    /// - Product pages look like https://hacom.vn/{slug} – exactly ONE path segment (no .html).
    ///   Multi-segment category pages are rejected right here.
    /// - Product ID = slug.
    /// - Query, "#...", trailing "/", upper case, http://, www. all point to the same page → normalised to one form.
    /// </summary>
    public static class HacomUrlParser
    {
        public const string BaseUrl = "https://hacom.vn";

        private static readonly Regex SlugRegex = new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled);

        public static bool IsHacomUrl(string url)
        {
            if (!TryParseAbsolute(url, out var uri)) return false;
            return uri.Host.Equals("hacom.vn", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("www.hacom.vn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Gets the slug (lower case) from a /{slug} link.</summary>
        public static bool TryGetSlug(string url, out string slug)
        {
            slug = null;
            if (!IsHacomUrl(url) || !TryParseAbsolute(url, out var uri)) return false;

            string path = uri.AbsolutePath.Trim('/');
            if (path.Contains('/') || string.IsNullOrWhiteSpace(path)) return false;

            // Trim trailing commas, dots or other leftover separators from the URL
            string candidate = path.TrimEnd(',', '.', ';').ToLowerInvariant();
            if (!SlugRegex.IsMatch(candidate)) return false;

            slug = candidate;
            return true;
        }

        /// <summary>Canonical link stored in the DB: https://hacom.vn/{slug}</summary>
        public static string NormalizeProductUrl(string slug) => $"{BaseUrl}/{slug}";

        private static bool TryParseAbsolute(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            // Take the first link part, ignoring a title or extra text after it
            string candidate = url.Trim().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)[0];

            if (!candidate.Contains("://")) candidate = "https://" + candidate; // users paste "hacom.vn/..." without a scheme

            return Uri.TryCreate(candidate, UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
    }
}