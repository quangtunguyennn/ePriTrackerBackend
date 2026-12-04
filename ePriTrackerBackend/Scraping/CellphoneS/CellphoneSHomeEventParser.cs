using System.Globalization;
using System.Text.RegularExpressions;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Suggestions;
using HtmlAgilityPack;

namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>
    /// Extracts events from the RENDERED CellphoneS home page (data is loaded by JavaScript):
    /// - "FLASHSALE ..." – split into time slots ("20-22h 21/10"); only the slot RUNNING NOW, which expires at the slot end.
    /// - "DEAL SỐC MỖI NGÀY" (daily deals) – no end time (the caller sets a rolling deadline).
    /// Blocks are recognised by their TITLE TEXT, not CSS classes (Tailwind classes change all the time).
    /// </summary>
    public static class CellphoneSHomeEventParser
    {
        public const string HomeUrl = "https://cellphones.com.vn/";
        private const string BaseUrl = "https://cellphones.com.vn";
        private const int MinCardsPerBlock = 4;
        // Observed: the product list is 4 (daily deals) to 6 (flash sale) levels above the title. Climbing further reaches page-wide containers.
        private const int MaxTitleDepth = 8;

        private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
        private static readonly Regex FlashSaleTitle = new(@"^FLASH\s*SALE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DealTitle = new(@"^DEAL SỐC\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Price = new(@"^\d{1,3}(?:\.\d{3})+\s*đ$", RegexOptions.Compiled);
        private static readonly Regex Slot = new(@"^(\d{1,2})\s*-\s*(\d{1,2})\s*h\s+(\d{1,2})/(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SoldQuota = new(@"^Đã bán (\d+)/(\d+) suất$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex NonSlug = new(@"[^a-z0-9]+", RegexOptions.Compiled);

        /// <param name="now">Current time – used to pick the running flash sale slot.</param>
        /// <exception cref="InvalidOperationException">No event block found → the page loaded partially or CellphoneS changed its layout.</exception>
        public static IReadOnlyList<ScrapedEvent> Parse(string html, DateTimeOffset now)
        {
            var document = new HtmlDocument();
            document.LoadHtml(html ?? "");

            var flashBlock = FindBlock(document, FlashSaleTitle);
            var dealBlock = FindBlock(document, DealTitle);
            if (flashBlock == null && dealBlock == null)
                throw new InvalidOperationException("No event blocks recognized on the CellphoneS home page.");

            var events = new List<ScrapedEvent>();

            if (flashBlock is { } flash && FindActiveSlot(flash.Box, now) is { } slot)
            {
                var products = ParseCards(flash.Box);
                events.Add(new ScrapedEvent
                {
                    Title = $"{flash.Title} ({slot.Label})",
                    Url = $"{HomeUrl}#{Slugify(flash.Title)}-{slot.Start:yyyyMMdd-HH}",
                    ImageUrl = products.FirstOrDefault()?.ImageUrl,
                    EndsAt = slot.End,
                    Products = products
                });
            }

            if (dealBlock is { } deal)
            {
                var products = ParseCards(deal.Box);
                events.Add(new ScrapedEvent
                {
                    Title = deal.Title,
                    Url = $"{HomeUrl}#{Slugify(deal.Title)}",
                    ImageUrl = products.FirstOrDefault()?.ImageUrl,
                    Products = products
                });
            }

            return events;
        }

        /// <summary>
        /// Leaf element whose text matches the title → climb to the NEAREST ancestor that contains enough product cards.
        /// Several matches (e.g. the menu item "Deal sốc đến 50%" matches too) → pick the block with the FEWEST cards: menu text must climb
        /// up to page-wide containers before meeting products, while the real title sits right next to its list.
        /// </summary>
        private static (string Title, HtmlNode Box)? FindBlock(HtmlDocument document, Regex title)
        {
            (string Title, HtmlNode Box, int Cards)? best = null;

            foreach (var leaf in Leaves(document.DocumentNode))
            {
                string text = Text(leaf);
                // Text inside a link is a menu item ("Deal sốc đến 50%"), not a block title
                if (text == null || !title.IsMatch(text) || leaf.Ancestors("a").Any()) continue;

                int depth = 0;
                for (var box = leaf.ParentNode; box != null && depth < MaxTitleDepth; box = box.ParentNode, depth++)
                {
                    int cards = ProductCards(box).Count();
                    if (cards < MinCardsPerBlock) continue;

                    if (best == null || cards < best.Value.Cards) best = (text, box, cards);
                    break;
                }
            }
            return best is { } b ? (b.Title, b.Box) : null;
        }

        private static (string Label, DateTimeOffset Start, DateTimeOffset End)? FindActiveSlot(HtmlNode box, DateTimeOffset now)
        {
            var nowVn = now.ToOffset(VietnamOffset);
            foreach (var leaf in Leaves(box))
            {
                string text = Text(leaf);
                if (text == null) continue;

                var m = Slot.Match(text);
                if (!m.Success) continue;

                int fromHour = int.Parse(m.Groups[1].Value), toHour = int.Parse(m.Groups[2].Value);
                int day = int.Parse(m.Groups[3].Value), month = int.Parse(m.Groups[4].Value);
                if (month is < 1 or > 12 || day < 1 || day > 31 || fromHour > 24 || toHour > 24 || toHour <= fromHour) continue;

                // Labels have no year → pick the year closest to "now" (a 31/12 slot viewed on 01/01 still works)
                var date = SafeDate(nowVn.Year, month, day);
                if (date == null) continue;
                if ((date.Value - nowVn.Date).TotalDays > 180) date = SafeDate(nowVn.Year - 1, month, day);
                else if ((nowVn.Date - date.Value).TotalDays > 180) date = SafeDate(nowVn.Year + 1, month, day);
                if (date == null) continue;

                var start = new DateTimeOffset(date.Value, VietnamOffset).AddHours(fromHour);
                var end = new DateTimeOffset(date.Value, VietnamOffset).AddHours(toHour);
                if (start <= now && now < end) return (text, start, end);
            }
            return null;
        }

        private static DateTime? SafeDate(int year, int month, int day)
            => day <= DateTime.DaysInMonth(year, month) ? new DateTime(year, month, day) : null;

        private static List<ScrapedProduct> ParseCards(HtmlNode box)
        {
            var products = new List<ScrapedProduct>();
            var seen = new HashSet<string>();

            foreach (var card in ProductCards(box))
            {
                string href = HtmlEntity.DeEntitize(card.GetAttributeValue("href", "")).Trim();
                string absolute = href.StartsWith('/') ? BaseUrl + href : href;
                if (!CellphoneSUrlParser.TryGetSlug(absolute, out var slug) || !seen.Add(slug)) continue;

                var prices = PriceLeaves(card).ToList();
                if (prices.Count == 0) continue;

                // Selling price = first price; original price = the <del> tag (flash sale) or the other, higher price (deals)
                decimal price = prices[0].Value;
                decimal? original = prices.Where(p => p.Struck).Select(p => (decimal?)p.Value).FirstOrDefault()
                    ?? prices.Skip(1).Select(p => (decimal?)p.Value).FirstOrDefault(v => v > price);

                var image = card.Descendants("img").FirstOrDefault();
                string name = Text(card.Descendants("h3").FirstOrDefault())
                    ?? Attr(card.Descendants("p").FirstOrDefault(p => p.Attributes.Contains("title")), "title")
                    ?? Attr(image, "alt");

                products.Add(new ScrapedProduct
                {
                    ExternalId = slug,
                    Name = name,
                    Price = price,
                    OriginalPrice = original,
                    ImageUrl = ProductImage(image),
                    Url = CellphoneSUrlParser.NormalizeProductUrl(slug),
                    // Flash sale "Đã bán 1/10 suất" → shown with the product (converted to "Sold 1/10")
                    Description = SoldLabel(Leaves(card).Select(Text).FirstOrDefault(t => t != null && SoldQuota.IsMatch(t)))
                });
            }

            return products;
        }

        /// <summary>
        /// Placeholder images (failed loads are replaced by "placehoder.png") or inline data: images → treated as no image,
        /// so users do not see empty pictures.
        /// </summary>
        /// <summary>"Đã bán 3/10 suất" (CellphoneS page text) → "Sold 3/10" (English UI); null stays null.</summary>
        private static string SoldLabel(string text)
        {
            var match = text == null ? null : SoldQuota.Match(text);
            return match is { Success: true } ? $"Sold {match.Groups[1].Value}/{match.Groups[2].Value}" : null;
        }

        private static string ProductImage(HtmlNode image)
        {
            string src = Attr(image, "src");
            if (src == null || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
            return src.Contains("placehoder", StringComparison.OrdinalIgnoreCase) || src.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
                ? null
                : src;
        }

        /// <summary>Product card = link to a .html page that shows a price.</summary>
        private static IEnumerable<HtmlNode> ProductCards(HtmlNode box)
            => box.Descendants("a").Where(a =>
                a.GetAttributeValue("href", "").Split('?', '#')[0].EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && PriceLeaves(a).Any());

        /// <summary>Price numbers inside a card, skipping "Smember giảm đến 14.000đ" (a price next to the word "giảm" = discount).</summary>
        private static IEnumerable<(decimal Value, bool Struck)> PriceLeaves(HtmlNode card)
        {
            foreach (var leaf in Leaves(card))
            {
                string text = Text(leaf);
                if (text == null || !Price.IsMatch(text)) continue;
                if (Text(leaf.ParentNode)?.Contains("giảm", StringComparison.OrdinalIgnoreCase) == true) continue;

                string digits = new string(text.Where(char.IsDigit).ToArray());
                if (!decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0) continue;

                bool struck = leaf.Name is "del" or "s" || leaf.Ancestors().TakeWhile(a => a != card).Any(a => a.Name is "del" or "s");
                yield return (value, struck);
            }
        }

        private static IEnumerable<HtmlNode> Leaves(HtmlNode root)
            => root.Descendants().Where(n => n.NodeType == HtmlNodeType.Element
                && n.Name is not ("script" or "style")
                && !n.ChildNodes.Any(c => c.NodeType == HtmlNodeType.Element && c.Name != "br"));

        private static string Text(HtmlNode node)
        {
            if (node == null) return null;
            string text = Whitespace.Replace(HtmlEntity.DeEntitize(node.InnerText), " ").Trim();
            return text.Length == 0 ? null : text;
        }

        private static string Attr(HtmlNode node, string name)
        {
            string value = node?.GetAttributeValue(name, null);
            return string.IsNullOrWhiteSpace(value) ? null : HtmlEntity.DeEntitize(value).Trim();
        }

        private static string Slugify(string text)
            => NonSlug.Replace(VietnameseText.RemoveDiacritics(text).ToLowerInvariant(), "-").Trim('-');
    }
}
