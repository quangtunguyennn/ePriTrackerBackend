using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Ảnh gallery và "tính năng nổi bật" của trang sản phẩm: mỗi sàn trả một kiểu (Tiki: mảng object nhiều cỡ ảnh,
    /// JSON-LD: chuỗi / mảng chuỗi / ImageObject, CellphoneS: thẻ HTML) → các scraper đưa về cùng một dạng qua lớp này.
    /// </summary>
    public static class ProductGallery
    {
        public const int MaxImages = 10;
        public const int MaxHighlights = 10;
        public const int MaxHighlightLength = 300;
        public const int MaxUrlLength = 2048;

        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

        /// <summary>
        /// Giữ URL http(s) tuyệt đối, bỏ trùng (giữ thứ tự xuất hiện), tối đa <see cref="MaxImages"/>. Không có ảnh hợp lệ → danh sách rỗng.
        /// </summary>
        public static List<string> NormalizeImages(IEnumerable<string> urls)
        {
            var result = new List<string>();
            if (urls == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in urls)
            {
                var url = WebUtility.HtmlDecode(raw ?? "").Trim();
                if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url; // URL không có scheme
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
        /// Giải mã HTML entity, gộp khoảng trắng, bỏ dòng rỗng và trùng, cắt câu quá dài, tối đa <see cref="MaxHighlights"/>.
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
        /// Mọi URL ảnh trong thuộc tính "image" của JSON-LD Product: chuỗi, mảng chuỗi, ImageObject { url } hoặc mảng ImageObject.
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

        /// <summary>Chuỗi JSON → danh sách chuỗi (dùng cho thuộc tính mảng mà HtmlJsonLdFetchStrategy gắn thêm). Không phải mảng → rỗng.</summary>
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
