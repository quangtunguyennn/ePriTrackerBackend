using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Scraping.Gearvn
{
    /// <summary>One promotion on GearVN's /khuyen-mai page.</summary>
    public sealed class GearvnPromotion
    {
        public string Id { get; init; }
        public string Title { get; init; }
        public string Slug { get; init; }

        /// <summary>Short offer text, e.g. "Bàn phím Asus TUF Gaming K3 Gen II Hatsune Miku chỉ còn 990K".</summary>
        public string Offer { get; init; }

        /// <summary>"Quà tặng" (gift) / "Giảm giá" (discount).</summary>
        public string DealType { get; init; }

        public DateTimeOffset? StartAt { get; init; }
        public DateTimeOffset? EndAt { get; init; }
        public string BannerUrl { get; init; }
        public IReadOnlyList<GearvnPromotionProduct> Products { get; init; } = Array.Empty<GearvnPromotionProduct>();
    }

    public sealed class GearvnPromotionProduct
    {
        public string Sku { get; init; }
        public string Name { get; init; }

        /// <summary>Relative path, e.g. "/products/logitech-g502-hero".</summary>
        public string Url { get; init; }

        /// <summary>"condition" = main product that must be bought; "gift" = gift / bundled item.</summary>
        public string Role { get; init; }

        public string DealLabel { get; init; }
    }

    /// <summary>
    /// Reads the promotion list from the HTML of https://gearvn.com/khuyen-mai (Next.js, checked 01/11/2026).
    /// The data is not in HTML tags but in the React Server Components payload: the <c>self.__next_f.push([1,"..."])</c> chunks
    /// joined into text that contains the JSON array <c>"promotions":[...]</c> (id, title, slug, offer, dealType, startAt, endAt,
    /// bannerUrl, primaryProduct, products). Duplicate products are abbreviated as reference strings
    /// <c>"$45:props:...:promotions:1:primaryProduct"</c> → replaced with the primaryProduct of promotion 1. Pure function for tests.
    /// </summary>
    public static class GearvnPromotionParser
    {
        public const string ListUrl = "https://gearvn.com/khuyen-mai";

        private static readonly Regex FlightChunkRegex = new(@"self\.__next_f\.push\(\[1,(""(?:[^""\\]|\\.)*"")\]\)", RegexOptions.Compiled);
        private static readonly Regex PrimaryProductRefRegex = new(@"promotions:(\d+):primaryProduct$", RegexOptions.Compiled);
        private const string PromotionsKey = "\"promotions\":[";

        /// <summary>Event link stored in the DB / opened by the FE: the promotions page with this promotion's dialog open.</summary>
        public static string PromotionUrl(string slug) => $"{ListUrl}?promotion={Uri.EscapeDataString(slug)}";

        /// <summary>List page link (page 1 has no parameter).</summary>
        public static string ListPageUrl(int page) => page <= 1 ? ListUrl : $"{ListUrl}?page={page}";

        public static IReadOnlyList<GearvnPromotion> Parse(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return Array.Empty<GearvnPromotion>();

            string flight = ReadFlightPayload(html);
            int start = flight.IndexOf(PromotionsKey, StringComparison.Ordinal);
            if (start < 0) return Array.Empty<GearvnPromotion>();

            string json = SliceJson(flight, start + PromotionsKey.Length - 1);
            if (json == null) return Array.Empty<GearvnPromotion>();

            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();

            return items.Select(item => new GearvnPromotion
            {
                Id = GetString(item, "id"),
                Title = GetString(item, "title"),
                Slug = GetString(item, "slug"),
                Offer = GetString(item, "offer"),
                DealType = GetString(item, "dealType"),
                StartAt = GetDate(item, "startAt"),
                EndAt = GetDate(item, "endAt"),
                BannerUrl = GetString(item, "bannerUrl") ?? GetString(item, "bannerCardUrl"),
                Products = ReadProducts(item, items)
            })
            .Where(p => !string.IsNullOrWhiteSpace(p.Slug) && !string.IsNullOrWhiteSpace(p.Title))
            .ToList();
        }

        private static List<GearvnPromotionProduct> ReadProducts(JsonElement promotion, List<JsonElement> allPromotions)
        {
            var products = new List<GearvnPromotionProduct>();
            if (!promotion.TryGetProperty("products", out var array) || array.ValueKind != JsonValueKind.Array) return products;

            foreach (var entry in array.EnumerateArray())
            {
                var product = entry;
                if (entry.ValueKind == JsonValueKind.String)
                {
                    // Reference to the primaryProduct of another promotion in the same array
                    var match = PrimaryProductRefRegex.Match(entry.GetString() ?? "");
                    if (!match.Success || !int.TryParse(match.Groups[1].Value, out int index) || index >= allPromotions.Count) continue;
                    if (!allPromotions[index].TryGetProperty("primaryProduct", out product)) continue;
                }
                if (product.ValueKind != JsonValueKind.Object) continue;

                string url = GetString(product, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;

                products.Add(new GearvnPromotionProduct
                {
                    Sku = GetString(product, "sku"),
                    Name = GetString(product, "name"),
                    Url = url,
                    Role = GetString(product, "role"),
                    DealLabel = GetString(product, "dealLabel")
                });
            }
            return products;
        }

        // Join the self.__next_f.push([1,"..."]) chunks – each one is a (escaped) JSON string
        private static string ReadFlightPayload(string html)
        {
            var sb = new StringBuilder();
            foreach (Match m in FlightChunkRegex.Matches(html))
            {
                try { sb.Append(JsonSerializer.Deserialize<string>(m.Groups[1].Value)); }
                catch (JsonException) { /* broken chunk → skip */ }
            }
            return sb.ToString();
        }

        // Cut one JSON value (array/object) starting at start by counting brackets, ignoring brackets inside strings
        private static string SliceJson(string text, int start)
        {
            int depth = 0;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    for (i++; i < text.Length && text[i] != '"'; i++)
                        if (text[i] == '\\') i++;
                    continue;
                }
                if (c == '[' || c == '{') depth++;
                else if (c == ']' || c == '}')
                {
                    depth--;
                    if (depth == 0) return text.Substring(start, i - start + 1);
                }
            }
            return null;
        }

        // React Server Components payload conventions: "$undefined" = no value, "$45:..." = reference, real strings starting
        // with "$" are written "$$..." → drop references/undefined (not displayable text)
        private static string GetString(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var p) || p.ValueKind != JsonValueKind.String) return null;
            string value = p.GetString();
            if (string.IsNullOrEmpty(value) || !value.StartsWith('$')) return value;
            return value.StartsWith("$$", StringComparison.Ordinal) ? value[1..] : null;
        }

        private static DateTimeOffset? GetDate(JsonElement element, string property)
            => DateTimeOffset.TryParse(GetString(element, property), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var value) ? value : null;
    }
}
