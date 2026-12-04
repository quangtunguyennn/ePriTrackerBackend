using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Gallery images and "key features" of a product page: every platform returns a different shape (Tiki: objects with several
    /// image sizes, JSON-LD: string / string array / ImageObject, CellphoneS: HTML tags) → scrapers normalize them through this class.
    /// </summary>
    public static class ProductGallery
    {
        public const int MaxImages = 10;
        public const int MaxHighlights = 10;
        public const int MaxHighlightLength = 300;
        public const int MaxUrlLength = 2048;

        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

        /// <summary>
        /// Keeps absolute http(s) URLs, removes duplicates (keeping order), at most <see cref="MaxImages"/>. No valid image → empty list.
        /// </summary>
        public static List<string> NormalizeImages(IEnumerable<string> urls)
        {
            var result = new List<string>();
            if (urls == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in urls)
            {
                var url = WebUtility.HtmlDecode(raw ?? "").Trim();
                if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url; // protocol-relative URL
                if (url.Length == 0 || url.Length > MaxUrlLength) continue;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) continue;
                if (!seen.Add(url)) continue;

                result.Add(url);
                if (result.Count == MaxImages) break;
            }
            return result;
        }

        /// <summary>
        /// Decodes HTML entities, collapses whitespace, drops empty and duplicate lines, truncates long lines, at most <see cref="MaxHighlights"/>.
        /// </summary>
        public static List<string> NormalizeHighlights(IEnumerable<string> lines)
        {
            var result = new List<string>();
            if (lines == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in lines)
            {
                var text = Whitespace.Replace(WebUtility.HtmlDecode(raw ?? ""), " ").Trim();
                if (text.Length == 0) continue;
                if (text.Length > MaxHighlightLength) text = text[..(MaxHighlightLength - 1)].TrimEnd() + "…";
                if (!seen.Add(text)) continue;

                result.Add(text);
                if (result.Count == MaxHighlights) break;
            }
            return result;
        }

        /// <summary>
        /// Every image URL in the JSON-LD Product "image" property: string, string array, ImageObject { url } or ImageObject array.
        /// </summary>
        public static IEnumerable<string> JsonLdImages(JsonElement product)
        {
            if (!product.TryGetProperty("image", out var image)) yield break;

            if (image.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in image.EnumerateArray())
                    if (ImageUrlOf(item) is string url) yield return url;
            }
            else if (ImageUrlOf(image) is string single)
            {
                yield return single;
            }
        }

        /// <summary>JSON array → list of strings (for array properties added by HtmlJsonLdFetchStrategy). Not an array → empty.</summary>
        public static IEnumerable<string> StringArray(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) yield break;
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) yield return item.GetString();
        }

        private static string ImageUrlOf(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Object when element.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String => url.GetString(),
            JsonValueKind.Object when element.TryGetProperty("contentUrl", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
            _ => null
        };
    }
}
