using System.Net;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Scraping.Tiki;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>Gallery images + "key features": each platform has its own data format, normalised into one shape.</summary>
    public class ProductGalleryTests
    {
        private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

        // ---------- Normalisation ----------

        [Fact]
        public void NormalizeImages_KeepsOrder_DropsDuplicatesAndInvalid_AddsSchemeToProtocolRelative()
        {
            var result = ProductGallery.NormalizeImages(new[]
            {
                " https://cdn/a.jpg ", "https://cdn/a.jpg", "javascript:alert(1)", "/relative.jpg", "", null,
                "//cdn/b.jpg", "http://cdn/c.jpg", "https://cdn/x.jpg?w=1&amp;h=2"
            });

            Assert.Equal(new[] { "https://cdn/a.jpg", "https://cdn/b.jpg", "http://cdn/c.jpg", "https://cdn/x.jpg?w=1&h=2" }, result);
        }

        [Fact]
        public void NormalizeImages_LimitedToMax()
        {
            var many = Enumerable.Range(1, 30).Select(i => $"https://cdn/{i}.jpg");

            Assert.Equal(ProductGallery.MaxImages, ProductGallery.NormalizeImages(many).Count);
        }

        [Fact]
        public void NormalizeHighlights_DecodesCollapsesTrimsAndTruncates()
        {
            var longLine = new string('a', 500);
            var result = ProductGallery.NormalizeHighlights(new[] { "  Pin   8000&nbsp;mAh\n", "", "Pin 8000 mAh", "Chip &amp; RAM", longLine });

            Assert.Equal("Pin 8000 mAh", result[0]);
            Assert.Equal("Chip & RAM", result[1]);
            Assert.Equal(3, result.Count); // duplicate lines are dropped
            Assert.Equal(ProductGallery.MaxHighlightLength, result[2].Length);
            Assert.EndsWith("…", result[2]);
        }

        [Theory]
        [InlineData("{\"image\":\"https://cdn/a.jpg\"}", new[] { "https://cdn/a.jpg" })]
        [InlineData("{\"image\":[\"https://cdn/a.jpg\",\"https://cdn/b.jpg\"]}", new[] { "https://cdn/a.jpg", "https://cdn/b.jpg" })]
        [InlineData("{\"image\":{\"@type\":\"ImageObject\",\"url\":\"https://cdn/a.jpg\"}}", new[] { "https://cdn/a.jpg" })]
        [InlineData("{\"image\":[{\"url\":\"https://cdn/a.jpg\"},{\"contentUrl\":\"https://cdn/b.jpg\"}]}", new[] { "https://cdn/a.jpg", "https://cdn/b.jpg" })]
        [InlineData("{\"name\":\"không có ảnh\"}", new string[0])]
        public void JsonLdImages_AllShapes(string json, string[] expected)
        {
            Assert.Equal(expected, ProductGallery.JsonLdImages(Json(json)).ToArray());
        }

        // ---------- Tiki ----------

        [Fact]
        public void Tiki_PicksLargeUrl_FallsBackToBaseUrl_ReadsHighlightItems()
        {
            var root = Json("{\"images\":[{\"base_url\":\"https://salt/1.jpg\",\"large_url\":\"https://salt/w1200/1.jpg\"},{\"base_url\":\"https://salt/2.jpg\"},\"lạ\"]," +
                            "\"highlight\":{\"title\":\"Đặc điểm nổi bật\",\"items\":[\"Nút bấm nhạy\",\"800dpi\"]}}");

            Assert.Equal(new[] { "https://salt/w1200/1.jpg", "https://salt/2.jpg" }, TikiScraper.GetGalleryImages(root));
            Assert.Equal(new[] { "Nút bấm nhạy", "800dpi" }, TikiScraper.GetHighlights(root));
        }

        [Fact]
        public void Tiki_MissingFields_Empty()
        {
            var root = Json("{\"name\":\"SP\"}");

            Assert.Empty(TikiScraper.GetGalleryImages(root));
            Assert.Empty(TikiScraper.GetHighlights(root));
        }

        // ---------- CellphoneS: HTML gallery + key selling points ----------

        private sealed class StubHandler(string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }

        private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        }

        private sealed class FixedFetcher(JsonElement json) : IHybridFetcher
        {
            public Task<JsonElement> FetchJsonAsync(string path, FetchOptions? options = null, CancellationToken cancellationToken = default)
                => Task.FromResult(json);
        }

        // Trimmed from the real page (03/12/2026): the first slide is "Tính năng nổi bật" (key features), the following slides are images (data-src = original image).
        private const string CellphoneSHtml =
            "<html><head><script type=\"application/ld+json\">{\"@type\":\"Product\",\"name\":\"Sạc Anker 70W\"," +
            "\"image\":\"https://cdn2.cellphones.com.vn/200x/media/catalog/product/a.png\",\"offers\":{\"@type\":\"Offer\",\"price\":\"990000\"}}</script></head><body>" +
            "<div class=\"swiper-slide\"><div class=\"key-selling-points max-h-40 scrollbar-thin\"><ul>" +
            "<li>Công suất mạnh mẽ 70W</li><li>Hỗ trợ 4 cổng &amp; sạc nhanh</li></ul></div></div>" +
            "<div class=\"swiper-slide\"><div data-src=\"https://cellphones.com.vn/media/catalog/product/a.jpg\" class=\"spotlight flex h-full\"><img src=\"x\"/></div></div>" +
            "<div class=\"swiper-slide\"><div data-src=\"https://cellphones.com.vn/media/catalog/product/b.png\" class=\"spotlight flex h-full\"><img src=\"y\"/></div></div>" +
            "<div class=\"swiper-slide\"><div data-src=\"https://cellphones.com.vn/media/catalog/product/a.jpg\" class=\"spotlight\"></div></div>" + // swiper loop duplicate
            "<div class=\"spotlightx\" data-src=\"https://khac/z.jpg\"></div>" +                                                               // different class, not taken
            "</body></html>";

        private static Task<JsonElement> FetchCellphoneSAsync(string html)
        {
            var strategy = new HtmlJsonLdFetchStrategy(new StubFactory(new StubHandler(html)), CellphoneSScraper.PlatformName,
                listFields: new Dictionary<string, HtmlListField>
                {
                    [CellphoneSScraper.GalleryField] = CellphoneSScraper.GalleryList,
                    [CellphoneSScraper.HighlightsField] = CellphoneSScraper.HighlightsList
                });
            return strategy.FetchJsonAsync("https://cellphones.com.vn/sac-anker.html", FetchOptions.Default);
        }

        [Fact]
        public async Task CellphoneS_GalleryFromSpotlightDataSrc_HighlightsFromKeySellingPoints()
        {
            var json = await FetchCellphoneSAsync(CellphoneSHtml);
            var product = await new CellphoneSScraper(new FixedFetcher(json), new FakeCellphoneSApi(), NullLogger<CellphoneSScraper>.Instance)
                .GetProductAsync("https://cellphones.com.vn/sac-anker.html");

            Assert.Equal(new[]
            {
                "https://cellphones.com.vn/media/catalog/product/a.jpg",
                "https://cellphones.com.vn/media/catalog/product/b.png"
            }, product.ImageUrls);
            Assert.Equal(new[] { "Công suất mạnh mẽ 70W", "Hỗ trợ 4 cổng & sạc nhanh" }, product.Highlights);
        }

        [Fact]
        public async Task CellphoneS_OldLayout_CpsKsp_StillReadsHighlights_NoGallery_FallsBackToJsonLdImage()
        {
            const string html =
                "<html><script type=\"application/ld+json\">{\"@type\":\"Product\",\"name\":\"SP\",\"image\":[\"https://cdn/ld.png\"]," +
                "\"offers\":{\"@type\":\"Offer\",\"price\":\"1000\"}}</script><div id=\"cpsKsp\"><ul><li>Màn hình 6,59 inch</li></ul></div></html>";

            var json = await FetchCellphoneSAsync(html);
            var product = await new CellphoneSScraper(new FixedFetcher(json), new FakeCellphoneSApi(), NullLogger<CellphoneSScraper>.Instance)
                .GetProductAsync("https://cellphones.com.vn/sp.html");

            Assert.Equal(new[] { "https://cdn/ld.png" }, product.ImageUrls);
            Assert.Equal(new[] { "Màn hình 6,59 inch" }, product.Highlights);
        }

        [Fact]
        public async Task ListFields_MissingOnPage_NotAdded()
        {
            const string html =
                "<html><script type=\"application/ld+json\">{\"@type\":\"Product\",\"name\":\"SP\",\"offers\":{\"@type\":\"Offer\",\"price\":\"1\"}}</script></html>";

            var json = await FetchCellphoneSAsync(html);

            Assert.False(json.TryGetProperty(CellphoneSScraper.GalleryField, out _));
            Assert.False(json.TryGetProperty(CellphoneSScraper.HighlightsField, out _));
        }
    }
}
