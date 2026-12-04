using ePriTrackerBackend.Scraping.CellphoneS;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>Link forms taken from a real CellphoneS survey (20/10/2026).</summary>
    public class CellphoneSUrlParserTests
    {
        private const string Slug = "dien-thoai-honor-x9c-smart-5g-12gb-256gb-cu-dep";
        private const string Normalized = "https://cellphones.com.vn/" + Slug + ".html";

        [Theory]
        [InlineData("https://cellphones.com.vn/" + Slug + ".html")]
        [InlineData("https://cellphones.com.vn/" + Slug + ".html?utm_source=zalo&ref=abc#thong-so")] // query + #
        [InlineData("https://cellphones.com.vn/" + Slug + ".html/")]                                 // trailing "/"
        [InlineData("https://cellphones.com.vn/DIEN-THOAI-HONOR-X9C-SMART-5G-12GB-256GB-CU-DEP.html")] // upper case
        [InlineData("http://cellphones.com.vn/" + Slug + ".html")]
        [InlineData("https://www.cellphones.com.vn/" + Slug + ".html")]
        [InlineData("cellphones.com.vn/" + Slug + ".html")]                                          // missing https://
        public void ProductLinks_NormalizeToSameUrl(string url)
        {
            Assert.True(CellphoneSUrlParser.TryGetSlug(url, out var slug));
            Assert.Equal(Slug, slug);
            Assert.Equal(Normalized, CellphoneSUrlParser.NormalizeProductUrl(slug));
        }

        [Theory]
        [InlineData("https://cellphones.com.vn/" + Slug)]          // missing .html → 404 page
        [InlineData("https://cellphones.com.vn/laptop/asus.html")]  // multi-segment category page
        [InlineData("https://cellphones.com.vn/")]
        [InlineData("https://cellphones.com.vn/.html")]
        [InlineData("https://cellphones.com.vn/iphone_17.html")]    // unexpected character
        [InlineData("https://tiki.vn/" + Slug + ".html")]
        [InlineData("https://cellphones.com.vn.evil.com/" + Slug + ".html")]
        [InlineData("")]
        [InlineData(null)]
        public void InvalidLinks_AreRejected(string? url)
        {
            Assert.False(CellphoneSUrlParser.TryGetSlug(url!, out var slug));
            Assert.Null(slug);
        }

        [Theory]
        [InlineData("https://cellphones.com.vn/mobile.html", true)]   // correct host (even though it is a category – JSON-LD rejects it later)
        [InlineData("https://www.cellphones.com.vn/x.html", true)]
        [InlineData("https://sforum.cellphones.com.vn/x", false)]     // news site, not the store
        [InlineData("https://tiki.vn/x-p1.html", false)]
        [InlineData(null, false)]
        public void IsCellphoneSUrl(string? url, bool expected)
        {
            Assert.Equal(expected, CellphoneSUrlParser.IsCellphoneSUrl(url!));
        }
    }
}
