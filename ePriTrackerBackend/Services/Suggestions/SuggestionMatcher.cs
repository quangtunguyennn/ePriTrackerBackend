using System.Text;
using System.Text.RegularExpressions;

namespace ePriTrackerBackend.Services.Suggestions
{
    /// <summary>
    /// The single suggestion algorithm (previously duplicated in ProductRepository and SuggestionCrawlService,
    /// unified on the Hangfire job's version).
    /// </summary>
    public class SuggestionMatcher : ISuggestionMatcher
    {
        private const decimal MinPriceRatioThreshold = 0.4m; // Candidates must be ≥ 40% of the original price (drops knock-offs/cheap accessories)
        private const int MaxKeywordWords = 5;
        private const int MinCoreNameLength = 5;

        private static readonly char[] SplitChars = { '-', '|', '(', ')', '[', ']', ',', '/', ':' };

        // Compiled regexes for performance
        private static readonly Regex SpecialCharRegex = new(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled);
        private static readonly Regex WhiteSpaceRegex = new(@"\s+", RegexOptions.Compiled);

        // Compared on diacritic-free strings → the words in this list must be written WITHOUT diacritics
        private static readonly HashSet<string> AccessoriesBlacklist = new(StringComparer.OrdinalIgnoreCase)
        {
            "op lung", "bao da", "kinh cuong luc", "mieng dan", "dan man hinh",
            "cap sac", "cu sac", "tai nghe", "day deo", "vo boc", "balo", "tui chong soc",
            "chandock", "fidget", "moc khoa", "de tan nhiet"
        };

        // Word splitting for matching: every non-letter/digit character is a separator ("WH-1000XM4" → "wh", "1000xm4")
        private static readonly Regex TokenSeparatorRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

        private static readonly string[] MarketingWords =
        {
            "chính hãng", "chinh hang", "nhập khẩu", "nhap khau",
            "bản quốc tế", "ban quoc te", "nguyên seal", "nguyen seal",
            "mới 100%", "moi 100%", "freeship", "tặng kèm", "tang kem",
            "vn/a", "ll/a", "fullbox", "giá rẻ", "gia re", "hàng cty"
        };

        // Pre-built regex per marketing word (same pattern as the old code, just not rebuilt on every call)
        private static readonly Regex[] MarketingWordRegexes = MarketingWords
            .Select(word => new Regex($@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
            .ToArray();

        public string ExtractSearchKeyword(string productName)
        {
            if (string.IsNullOrWhiteSpace(productName)) return string.Empty;

            productName = ToComposed(productName);
            var parts = productName.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries);

            // Take the part before the first separator if it is long enough, otherwise use the whole name
            bool usePrefix = parts.Length > 0 && parts[0].Trim().Length >= MinCoreNameLength;
            string keyword = CleanKeyword(usePrefix ? parts[0] : productName);

            // The part before the separator is only marketing words (e.g. "Freeship - Bàn phím cơ ...") → use the whole name
            if (keyword.Length == 0 && usePrefix) keyword = CleanKeyword(productName);

            return keyword;
        }

        private static string CleanKeyword(string text)
        {
            string cleaned = text.ToLowerInvariant();

            foreach (var regex in MarketingWordRegexes)
            {
                cleaned = regex.Replace(cleaned, "");
            }

            cleaned = SpecialCharRegex.Replace(cleaned, " ");
            cleaned = WhiteSpaceRegex.Replace(cleaned, " ").Trim();

            var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", words.Take(MaxKeywordWords));
        }

        public bool IsSimilarProduct(string originalName, string candidateName)
        {
            if (string.IsNullOrWhiteSpace(originalName) || string.IsNullOrWhiteSpace(candidateName)) return false;

            originalName = ToComposed(originalName);
            candidateName = ToComposed(candidateName);
            var lowerOriginalNoMark = VietnameseText.RemoveDiacritics(originalName.ToLowerInvariant());
            var lowerCandidateNoMark = VietnameseText.RemoveDiacritics(candidateName.ToLowerInvariant());

            // If the original product is not an accessory, drop candidates that are accessories
            bool originalIsAccessory = AccessoriesBlacklist.Any(x => lowerOriginalNoMark.Contains(x));
            bool candidateIsAccessory = AccessoriesBlacklist.Any(x => lowerCandidateNoMark.Contains(x));

            if (!originalIsAccessory && candidateIsAccessory) return false;

            // At least half of the words in the original product's keyword must appear in the candidate name.
            // (Previously only the first word was compared → missed "Apple iPhone..." vs "Điện thoại Apple iPhone...",
            //  and wrongly matched "Nồi cơm điện" as similar to "Nồi chiên không dầu".)
            var keywordTokens = Tokenize(VietnameseText.RemoveDiacritics(ExtractSearchKeyword(originalName))).Distinct().ToList();
            if (keywordTokens.Count == 0) return true;

            var candidateTokens = Tokenize(lowerCandidateNoMark).ToHashSet();
            int matched = keywordTokens.Count(candidateTokens.Contains);

            return matched * 2 >= keywordTokens.Count;
        }

        // Some platforms (e.g. Tiki) return names in decomposed form (Unicode NFD: "ô" + a separate combining dot U+0323). Combining marks are not \p{L}
        // so the special-character regex split "chuột" into "chuô t" and accented marketing words did not match → normalise to the composed form (NFC).
        private static string ToComposed(string text)
            => text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);

        private static IEnumerable<string> Tokenize(string text)
            => TokenSeparatorRegex.Split(text.ToLowerInvariant()).Where(t => t.Length > 0);

        public bool IsPriceAcceptable(decimal candidatePrice, decimal referencePrice)
        {
            // Original price unknown → no price filter
            if (referencePrice <= 0) return true;

            return candidatePrice > 0
                && candidatePrice <= referencePrice
                && candidatePrice >= referencePrice * MinPriceRatioThreshold;
        }

        public decimal GetReferencePrice(decimal initialPrice, decimal? latestPrice)
            => (initialPrice > 0 ? initialPrice : latestPrice) ?? 0m;
    }
}
