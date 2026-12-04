using ePriTrackerBackend.Services.Suggestions;

namespace ePriTrackerBackend.Tests.Suggestions
{
    /// <summary>
    /// Suggestion algorithm after merging (phase 2). Expected keyword/similarity/diacritic results are KEPT from
    /// the characterization tests of the job version (SuggestionCrawlService, captured 17/10/2026) – proving the class split did not change behaviour.
    /// </summary>
    public class SuggestionMatcherTests
    {
        private readonly ISuggestionMatcher _matcher = new SuggestionMatcher();

        [Theory]
        [InlineData("Điện thoại Apple iPhone 15 Pro Max 256GB - Chính hãng VN/A", "điện thoại apple iphone 15")]
        [InlineData("Tai nghe Bluetooth Sony WH-1000XM5 (Hàng chính hãng)", "tai nghe bluetooth sony wh")]
        [InlineData("Sách - Đắc Nhân Tâm (Tái bản)", "sách đắc nhân tâm tái")]
        [InlineData("Nồi chiên không dầu Philips HD9200/90 4.1L", "nồi chiên không dầu philips")]
        [InlineData("Laptop ASUS Vivobook 15 X1504ZA i5 1235U/8GB/512GB", "laptop asus vivobook 15 x1504za")]
        [InlineData("Ốp lưng iPhone 15 Pro Max silicon trong suốt", "ốp lưng iphone 15 pro")]
        [InlineData("Sữa bột Fonterra Anlene Gold 800g [Mới 100%]", "sữa bột fonterra anlene gold")]
        [InlineData("TV", "tv")]
        [InlineData("", "")]
        [InlineData(null, "")]
        [InlineData("---", "")]
        // Bug 6b (fixed): previously returned "" because the part before "-" was only marketing words → now the whole name is used
        [InlineData("Freeship - Bàn phím cơ AKKO 3068B Plus Chính Hãng", "bàn phím cơ akko 3068b")]
        [InlineData("Chính hãng - Nồi chiên không dầu Philips", "nồi chiên không dầu philips")]
        public void ExtractSearchKeyword(string? productName, string expected)
        {
            Assert.Equal(expected, _matcher.ExtractSearchKeyword(productName!));
        }

        [Theory]
        [InlineData("Điện thoại Apple iPhone 15 Pro Max 256GB - Chính hãng VN/A", "Điện thoại iPhone 15 128GB", true)]
        [InlineData("Ốp lưng iPhone 15 Pro Max silicon trong suốt", "Ốp lưng iPhone 15 dẻo", true)]
        [InlineData("Tai nghe Bluetooth Sony WH-1000XM5 (Hàng chính hãng)", "Tai nghe Sony WH-1000XM4", true)]
        [InlineData("Sách - Đắc Nhân Tâm (Tái bản)", "Sách Đắc Nhân Tâm bản đặc biệt", true)]
        [InlineData("Nồi chiên không dầu Philips HD9200/90 4.1L", "Nồi chiên không dầu Lock&Lock 5.2L", true)]
        [InlineData("Điện thoại Apple iPhone 15 Pro Max 256GB - Chính hãng VN/A", "Ốp lưng iPhone 15 Pro Max", false)]
        [InlineData("Điện thoại Apple iPhone 15 Pro Max 256GB - Chính hãng VN/A", "Samsung Galaxy S24 Ultra", false)]
        [InlineData("Tai nghe Bluetooth Sony WH-1000XM5 (Hàng chính hãng)", "Loa Bluetooth Sony SRS-XB13", false)]
        [InlineData("Laptop ASUS Vivobook 15 X1504ZA i5 1235U/8GB/512GB", "Balo laptop 15.6 inch", false)]
        [InlineData("Máy lọc không khí Xiaomi 4 Lite", "Đế tản nhiệt laptop", false)]
        [InlineData("", "abc", false)]
        [InlineData("abc", null, false)]
        // Bug 6c (fixed): match ≥ 50% of the keyword's words instead of only the first word
        [InlineData("Điện thoại Apple iPhone 15 Pro Max 256GB - Chính hãng VN/A", "Apple iPhone 15 Pro Max 512GB", true)]  // before: missed
        [InlineData("Sách - Đắc Nhân Tâm (Tái bản)", "Đắc Nhân Tâm - bìa cứng", true)]                                         // before: missed
        [InlineData("Nồi chiên không dầu Philips HD9200/90 4.1L", "Nồi cơm điện Philips HD3132", false)]                       // before: wrongly matched
        [InlineData("Ổ cứng SSD Samsung 970", "Ổ cắm điện Điện Quang", false)]                                                // before: wrongly matched
        [InlineData("Laptop ASUS Vivobook 15 X1504ZA i5 1235U/8GB/512GB", "Laptop Dell Inspiron 15 3520", false)]              // approved trade-off: different brands are dropped
        [InlineData("Laptop ASUS Vivobook 15 X1504ZA i5 1235U/8GB/512GB", "Laptop ASUS Vivobook 14 X1404ZA", true)]
        [InlineData("TV", "Smart TV Samsung 43 inch", true)]
        // Bug 6a (fixed): "de tan nhiet" in the blacklist used to have diacritics so it never matched
        [InlineData("Laptop ASUS Vivobook 15 X1504ZA", "Đế tản nhiệt Laptop ASUS Vivobook 15", false)]
        public void IsSimilarProduct(string? originalName, string? candidateName, bool expected)
        {
            Assert.Equal(expected, _matcher.IsSimilarProduct(originalName!, candidateName!));
        }

        [Theory]
        [InlineData(500, 1000, true)]    // 50%
        [InlineData(1000, 1000, true)]   // equal to the original price
        [InlineData(400, 1000, true)]    // exactly the 40% threshold (the job version uses >=)
        [InlineData(399, 1000, false)]   // below the threshold
        [InlineData(1001, 1000, false)]  // more expensive
        [InlineData(0, 1000, false)]     // no price
        [InlineData(0, 0, true)]         // original price unknown → no filter
        [InlineData(999999, 0, true)]
        public void IsPriceAcceptable(decimal candidatePrice, decimal referencePrice, bool expected)
        {
            Assert.Equal(expected, _matcher.IsPriceAcceptable(candidatePrice, referencePrice));
        }

        [Theory]
        [InlineData(1000, 800d, 1000)]  // prefer the initial price
        [InlineData(0, 800d, 800)]      // no initial price → latest price
        [InlineData(0, null, 0)]
        public void GetReferencePrice(decimal initialPrice, double? latestPrice, decimal expected)
        {
            Assert.Equal(expected, _matcher.GetReferencePrice(initialPrice, (decimal?)latestPrice));
        }

        [Theory]
        [InlineData("Điện thoại Đắc Nhân Tâm", "Dien thoai Dac Nhan Tam")]
        [InlineData("Ốp lưng KÍNH CƯỜNG LỰC", "Op lung KINH CUONG LUC")]
        [InlineData("abc 123", "abc 123")]
        [InlineData("", "")]
        [InlineData(null, null)]
        public void VietnameseText_RemoveDiacritics(string? input, string? expected)
        {
            Assert.Equal(expected, VietnameseText.RemoveDiacritics(input!));
        }

        [Fact]
        public void DecomposedUnicodeName_GivesSameKeywordAsComposed()
        {
            // Names from Tiki store "ộ" in decomposed form (ô + U+0323) → previously gave "chuô t logitech mx master"
            const string composed = "Chuột Logitech MX Master 3S không dây Bluetooth/Wireless - Hàng Chính Hãng";
            string decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
            Assert.NotEqual(composed, decomposed);

            Assert.Equal("chuột logitech mx master 3s", _matcher.ExtractSearchKeyword(decomposed));
            Assert.Equal(_matcher.ExtractSearchKeyword(composed), _matcher.ExtractSearchKeyword(decomposed));
        }

        [Fact]
        public void DecomposedUnicode_MarketingWordsStillRemoved_AndSimilarityWorks()
        {
            string decomposed = "Tai nghe Sony WH-1000XM5 chính hãng".Normalize(System.Text.NormalizationForm.FormD);
            Assert.DoesNotContain("chính", _matcher.ExtractSearchKeyword("Sony WH-1000XM5 chính hãng".Normalize(System.Text.NormalizationForm.FormD)));

            Assert.True(_matcher.IsSimilarProduct(
                "Chuột Logitech MX Master 3S".Normalize(System.Text.NormalizationForm.FormD),
                "Chuột Logitech MX Master 3S Pale Grey"));
            Assert.True(_matcher.IsSimilarProduct(decomposed, "Tai nghe chụp tai Sony WH-1000XM5"));
        }
    }
}
