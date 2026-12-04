using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ePriTrackerBackend.Scraping.Abstractions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Reads the product list from the search page HTML of platforms without a JSON API (HACOM, GearVN).
    /// Does not depend on each platform's CSS classes. Starts from the PRICE: find elements containing a price, then for each one climb to
    /// the smallest ancestor that contains a product page link (recognised by the platform scraper) = the "product card",
    /// and read the name / price / image inside that card. Cards without a name or price are skipped.
    /// (The previous version started from links; it broke when a card also had category/brand links – HACOM uses the same slug format for
    /// products and categories, so category links were also treated as product links.)
    /// </summary>
    public static class SearchResultHtmlParser
    {
        private const int MaxCardDepth = 8;
        private const int MaxLinksPerCard = 6;   // a card with more links than this → we climbed too high, up to the whole product grid
        private const int MinNameLength = 5;
        private const decimal MinPlausiblePrice = 1000m;

        // "26.990.000đ", "26,990,000 ₫", "40.890.000 VND". A number after "giảm / tiết kiệm / trả góp..." is a discount amount, not the selling price.
        private static readonly Regex PriceRegex = new(
            @"(?<prefix>giảm|tiết kiệm|trả góp|trả trước)?\s*(?<num>\d{1,3}(?:[.,]\d{3})+)\s*(?:đ|₫|vnđ|vnd)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex WhiteSpaceRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex ClassTokenSplitRegex = new(@"[\s_\-]+", RegexOptions.Compiled);

        // CSS class tokens meaning this is NOT the current selling price (old price, instalment price...)
        private static readonly HashSet<string> NotCurrentPriceTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "old", "del", "regular", "origin", "original", "through", "strike", "install", "installment", "tragop", "compare"
        };

        // CSS class tokens of STRUCK-THROUGH text (original price): Tailwind "line-through", "old-price", "price-del"...
        // – skipped when reading visible text, like <del>/<s> (HACOM strikes prices with CSS, not <del>)
        private static readonly HashSet<string> StrikeThroughTokens = new(StringComparer.OrdinalIgnoreCase) { "through", "strike", "del", "old" };

        // The title attribute holds button text, not the product name
        private static readonly HashSet<string> CallToActionTitles = new(StringComparer.OrdinalIgnoreCase)
        {
            "Xem chi tiết", "Chi tiết", "Xem thêm", "Mua ngay", "Thêm vào giỏ", "Thêm vào giỏ hàng", "So sánh", "Xem nhanh"
        };

        // "Mã: MELO0271", "SKU: ABC" – product code labels placed inside the heading
        private static readonly Regex CodeLabelRegex = new(@"^(mã|ma|sku|code)\s*(sp|sản phẩm)?\s*[:#]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] ImageAttributes = { "data-src", "data-lazy-src", "data-original", "src" };
        private static readonly string[] ImagePlaceholderHints = { "placeholder", "placehoder", "loading", "blank" };

        /// <summary>Inserts the (URL-encoded) keyword into a URL template containing "{0}".</summary>
        public static string BuildSearchUrl(string template, string keyword)
            => string.Format(template, Uri.EscapeDataString(keyword.Trim()));

        /// <summary>
        /// No product could be read → save the HTML to the temp folder to see what the real page looks like
        /// (wrong search URL? blocked? page rendered by JavaScript? or simply no results?).
        /// </summary>
        public static void DumpForDebug(ILogger logger, string platform, string searchUrl, string html)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), $"scrape-debug-{platform}.html");
                File.WriteAllText(path, html ?? "");
                logger.LogWarning("[{Platform}] Could not read any product from {Url} (HTML {Length} chars). HTML saved for inspection: {Path}",
                    platform, searchUrl, html?.Length ?? 0, path);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not save the debug HTML.");
            }
        }

        /// <param name="html">Search page HTML.</param>
        /// <param name="pageUrl">Search page URL – used to turn relative links into absolute ones.</param>
        /// <param name="resolveProduct">
        /// Receives an absolute URL; returns (canonical URL, external ID) if it is a product page of the platform, otherwise null.
        /// </param>
        /// <param name="limit">Maximum number of products.</param>
        public static IReadOnlyList<ScrapedProduct> Parse(
            string html,
            string pageUrl,
            Func<string, (string Url, string ExternalId)?> resolveProduct,
            int limit)
        {
            var results = new List<ScrapedProduct>();
            if (string.IsNullOrWhiteSpace(html) || limit <= 0) return results;
            if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri)) return results;

            var document = new HtmlDocument();
            document.LoadHtml(html);

            // 1) Every <a> tag pointing to a product page (decode the link exactly once)
            var anchors = document.DocumentNode.SelectNodes("//a[@href]");
            if (anchors == null) return results;

            var productByAnchor = new Dictionary<HtmlNode, (string Url, string ExternalId)>();
            foreach (var anchor in anchors)
            {
                if (!TryResolveUrl(baseUri, anchor.GetAttributeValue("href", ""), out var absolute)) continue;

                var resolved = resolveProduct(absolute);
                if (resolved != null) productByAnchor[anchor] = resolved.Value;
            }
            if (productByAnchor.Count == 0) return results;

            // 2) Elements containing a selling price (in page order)
            var priceNodes = new List<HtmlNode>();
            CollectPriceNodes(document.DocumentNode, priceNodes);

            // 3) Each price → nearest product card
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var priceNode in priceNodes)
            {
                if (!TryFindCard(priceNode, productByAnchor, out var card, out var product)) continue;
                if (seen.Contains(product.Url)) continue;

                var item = BuildProduct(card, product.Url, product.ExternalId, productByAnchor, baseUri);
                if (item == null) continue;

                seen.Add(product.Url);
                results.Add(item);
                if (results.Count >= limit) break;
            }

            return results;
        }

        // Climb from the price element to the smallest ancestor containing a product link. If the card has several links (product + category/brand),
        // pick the link with the most <a> tags pointing to it (image + title), that has an image/title, and the longest text.
        private static bool TryFindCard(
            HtmlNode priceNode,
            Dictionary<HtmlNode, (string Url, string ExternalId)> productByAnchor,
            out HtmlNode card,
            out (string Url, string ExternalId) product)
        {
            card = null;
            product = default;

            var node = priceNode;
            for (int depth = 0; depth <= MaxCardDepth && node != null; depth++, node = node.ParentNode)
            {
                if (node.NodeType == HtmlNodeType.Document || node.Name is "body" or "html") break;

                var links = node.DescendantsAndSelf("a").Where(productByAnchor.ContainsKey).ToList();
                if (links.Count == 0) continue;

                var groups = links.GroupBy(a => productByAnchor[a].Url, StringComparer.OrdinalIgnoreCase).ToList();
                if (groups.Count > MaxLinksPerCard) break;

                var best = groups.OrderByDescending(Score).First();
                card = node;
                product = productByAnchor[best.First()];
                return true;
            }

            return false;
        }

        private static int Score(IGrouping<string, HtmlNode> group)
        {
            int score = group.Count() * 100;

            if (group.Any(a => a.GetAttributeValue("title", "").Length > 0
                               || a.Descendants("img").Any()
                               || a.Descendants().Any(n => n.Name is "h1" or "h2" or "h3" or "h4")))
                score += 50;

            score += Math.Min(group.Max(a => Clean(a.InnerText).Length), 49);
            return score;
        }

        private static ScrapedProduct BuildProduct(
            HtmlNode card,
            string url,
            string externalId,
            Dictionary<HtmlNode, (string Url, string ExternalId)> productByAnchor,
            Uri baseUri)
        {
            // The name/image may sit outside the price element (HACOM: price in one <a>, name in another <a> of the same card) → search in
            // a wider scope: climb up to MaxNameScopeLevels levels, as long as the parent only contains links of THIS same product.
            var scope = ExpandToSameProduct(card, url, productByAnchor);

            var productAnchors = scope.DescendantsAndSelf()
                .Where(n => n.Name == "a" && productByAnchor.TryGetValue(n, out var p) && string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase))
                .ToList();

            string name = FindName(scope, productAnchors);
            decimal? price = FindPrice(card);
            if (string.IsNullOrEmpty(name) || price == null) return null;

            return new ScrapedProduct
            {
                ExternalId = externalId,
                Name = name,
                Price = price,
                ImageUrl = FindImage(scope, productAnchors, baseUri),
                Url = url
            };
        }

        private const int MaxNameScopeLevels = 3;

        private static HtmlNode ExpandToSameProduct(HtmlNode card, string url, Dictionary<HtmlNode, (string Url, string ExternalId)> productByAnchor)
        {
            var scope = card;
            for (int i = 0; i < MaxNameScopeLevels; i++)
            {
                var parent = scope.ParentNode;
                if (parent == null || parent.NodeType == HtmlNodeType.Document || parent.Name is "body" or "html") break;

                bool onlyThisProduct = parent.Descendants("a")
                    .Where(productByAnchor.ContainsKey)
                    .All(a => string.Equals(productByAnchor[a].Url, url, StringComparison.OrdinalIgnoreCase));
                if (!onlyThisProduct) break;

                scope = parent;
            }
            return scope;
        }

        // ---------- Price elements ----------

        // Walk the tree once: collect the "smallest" elements whose text contains a selling price.
        // Returns (visible text, whether a price exists further down).
        private static (string Text, bool Matched) CollectPriceNodes(HtmlNode node, List<HtmlNode> found)
        {
            if (node.Name is "script" or "style" or "noscript" or "head" or "del" or "s" or "strike")
                return ("", false);

            if (node.NodeType == HtmlNodeType.Text)
                return (WebUtility.HtmlDecode(node.InnerText) + " ", false);

            if (node.NodeType != HtmlNodeType.Element && node.NodeType != HtmlNodeType.Document)
                return ("", false);

            var sb = new StringBuilder();
            bool childMatched = false;
            foreach (var child in node.ChildNodes)
            {
                var (text, matched) = CollectPriceNodes(child, found);
                sb.Append(text);
                childMatched |= matched;
            }

            string all = sb.ToString();
            if (childMatched) return (all, true);

            if (node.NodeType == HtmlNodeType.Element && ParsePrice(all) != null)
            {
                found.Add(node);
                return (all, true);
            }

            return (all, false);
        }

        // ---------- Name ----------

        private static string FindName(HtmlNode card, List<HtmlNode> productAnchors)
        {
            // 1) title attribute of the product link or an element inside it (HACOM: <a title="Xem chi tiết"><h3 title="Real name">),
            //    skipping button text
            foreach (var a in productAnchors)
            {
                var title = a.DescendantsAndSelf()
                    .Select(n => Clean(n.GetAttributeValue("title", "")))
                    .FirstOrDefault(t => t.Length >= MinNameLength && !CallToActionTitles.Contains(t));
                if (title != null) return title;
            }

            // 2) heading tag – preferably inside the product link; skip product code labels ("Mã: MELO0271")
            var heading = productAnchors.SelectMany(a => a.Descendants()).Concat(card.DescendantsAndSelf())
                .Where(n => n.Name is "h1" or "h2" or "h3" or "h4")
                .Select(n => Clean(n.InnerText))
                .FirstOrDefault(t => t.Length >= MinNameLength && !CodeLabelRegex.IsMatch(t));
            if (heading != null) return heading;

            // 3) leaf element whose class contains "name"/"title" (e.g. GearVN: <p class="product-card-name">) – the link wraps the whole card
            //    so its text mixes in labels like "Giảm 15%", colours... Placed after headings so platforms using h3 (HACOM) are unchanged.
            var named = card.Descendants()
                .Where(n => n.NodeType == HtmlNodeType.Element && HasNameClass(n) && !n.Descendants().Any(HasNameClass))
                .Select(n => Clean(n.InnerText))
                .FirstOrDefault(t => t.Length >= MinNameLength && ParsePrice(t) == null);
            if (named != null) return named;

            // 4) link text (without the price if the link wraps the whole card)
            var anchorText = productAnchors
                .Select(a => Clean(PriceRegex.Replace(a.InnerText ?? "", " ")))
                .OrderByDescending(t => t.Length)
                .FirstOrDefault();
            if (anchorText != null && anchorText.Length >= MinNameLength) return anchorText;

            // 5) image alt
            return card.DescendantsAndSelf("img")
                .Select(i => Clean(i.GetAttributeValue("alt", "")))
                .FirstOrDefault(t => t.Length >= MinNameLength) ?? "";
        }

        private static bool HasNameClass(HtmlNode node)
            => node.NodeType == HtmlNodeType.Element
               && ClassTokenSplitRegex.Split(node.GetAttributeValue("class", ""))
                   .Any(t => t.Equals("name", StringComparison.OrdinalIgnoreCase) || t.Equals("title", StringComparison.OrdinalIgnoreCase));

        // ---------- Price ----------

        private static decimal? FindPrice(HtmlNode card)
        {
            // 1) "Leaf" element whose class contains "price" (skip old/instalment prices; skip wrappers that contain another price element)
            foreach (var node in card.DescendantsAndSelf())
            {
                if (!HasPriceClass(node) || IsNotCurrentPrice(node)) continue;
                if (node.Descendants().Any(HasPriceClass)) continue;

                var price = ParsePrice(VisibleText(node));
                if (price != null) return price;
            }

            // 2) First price in the card text (with <del>/<s>/<strike> removed)
            return ParsePrice(VisibleText(card));
        }

        private static bool HasPriceClass(HtmlNode node)
            => node.NodeType == HtmlNodeType.Element
               && node.GetAttributeValue("class", "").Contains("price", StringComparison.OrdinalIgnoreCase);

        private static bool IsNotCurrentPrice(HtmlNode node)
        {
            var tokens = ClassTokenSplitRegex.Split(node.GetAttributeValue("class", ""));
            if (tokens.Any(NotCurrentPriceTokens.Contains)) return true;

            return node.Ancestors().Any(a => a.Name is "del" or "s" or "strike");
        }

        private static decimal? ParsePrice(string text)
        {
            foreach (Match m in PriceRegex.Matches(text))
            {
                if (m.Groups["prefix"].Success) continue;

                string digits = m.Groups["num"].Value.Replace(".", "").Replace(",", "");
                if (decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= MinPlausiblePrice)
                    return value;
            }
            return null;
        }

        // Visible text of the node, without script/style and struck-through prices
        private static string VisibleText(HtmlNode node)
        {
            var sb = new StringBuilder();
            AppendText(node, sb);
            return sb.ToString();
        }

        private static void AppendText(HtmlNode node, StringBuilder sb)
        {
            if (node.Name is "script" or "style" or "del" or "s" or "strike") return;
            if (node.NodeType == HtmlNodeType.Element && ClassTokenSplitRegex.Split(node.GetAttributeValue("class", "")).Any(StrikeThroughTokens.Contains)) return;

            if (node.NodeType == HtmlNodeType.Text)
            {
                sb.Append(WebUtility.HtmlDecode(node.InnerText)).Append(' ');
                return;
            }

            foreach (var child in node.ChildNodes)
                AppendText(child, sb);
        }

        // ---------- Image ----------

        private static string FindImage(HtmlNode card, List<HtmlNode> productAnchors, Uri baseUri)
        {
            // Prefer images inside the product link (avoids promo badges/icons outside the link)
            var images = productAnchors.SelectMany(a => a.DescendantsAndSelf("img"))
                .Concat(card.DescendantsAndSelf("img"));

            foreach (var img in images)
            {
                foreach (var attribute in ImageAttributes)
                {
                    if (TryGetImageUrl(baseUri, img.GetAttributeValue(attribute, ""), out var url)) return url;
                }

                foreach (var attribute in new[] { "data-srcset", "srcset" })
                {
                    string first = img.GetAttributeValue(attribute, "").Split(',')[0].Trim().Split(' ')[0];
                    if (TryGetImageUrl(baseUri, first, out var url)) return url;
                }
            }

            return null;
        }

        private static bool TryGetImageUrl(Uri baseUri, string value, out string url)
        {
            url = null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
            if (ImagePlaceholderHints.Any(h => value.Contains(h, StringComparison.OrdinalIgnoreCase))) return false;

            return TryResolveUrl(baseUri, value, out url);
        }

        // ---------- Helpers ----------

        private static bool TryResolveUrl(Uri baseUri, string href, out string absolute)
        {
            absolute = null;
            href = href?.Trim();
            if (string.IsNullOrEmpty(href) || href.StartsWith('#')
                || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(href), out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

            absolute = uri.AbsoluteUri;
            return true;
        }

        private static string Clean(string text)
            => WebUtility.HtmlDecode(WhiteSpaceRegex.Replace(text ?? "", " ")).Trim();
    }
}