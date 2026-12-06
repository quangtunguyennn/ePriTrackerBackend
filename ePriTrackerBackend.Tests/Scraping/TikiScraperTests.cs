using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Tiki;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Scraping
{
    public class TikiScraperTests
    {
        private sealed class FakeFetcher : IHybridFetcher
        {
            private readonly Func<string, JsonElement> _respond;
            public FakeFetcher(Func<string, JsonElement> respond) => _respond = respond;
            public List<(string Path, FetchOptions? Options)> Calls { get; } = new();

            public Task<JsonElement> FetchJsonAsync(string path, FetchOptions? options = null, CancellationToken cancellationToken = default)
            {
                Calls.Add((path, options));
                return Task.FromResult(_respond(path));
            }
        }

        private sealed class FakeBrowser : ITikiBrowserService
        {
            private readonly Func<JsonElement> _eventPage;
            public FakeBrowser(Func<JsonElement> eventPage) => _eventPage = eventPage;
            public Task<JsonElement> FetchTikiApiAsync(string apiPath) => throw new NotSupportedException();
            public Task<JsonElement> ScrapeEventPageAsync(string eventUrl) => Task.FromResult(_eventPage());
        }

        private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

        private static TikiScraper Create(FakeFetcher? fetcher = null, FakeBrowser? browser = null)
            => new TikiScraper(fetcher ?? new FakeFetcher(_ => Json("{}")), browser ?? new FakeBrowser(() => Json("{}")), NullLogger<TikiScraper>.Instance);

        private static BatchPriceRequest Req(string id) => new() { ProductUrl = TikiUrlParser.NormalizeProductUrl(id) };

        // Listing API item for one ID (subset of the real fields, checked 06/12/2026)
        private static string Item(string id, int price, string status = "available")
            => $$"""{"id":{{id}},"name":"P{{id}}","price":{{price}},"original_price":{{price + 1000}},"thumbnail_url":"https://salt.tikicdn.com/{{id}}.jpg","inventory_status":"{{status}}"}""";

        private static IEnumerable<string> IdsIn(string path)
            => path.Split("ids=")[1].Split('&')[0].Split(',');

        [Fact]
        public async Task BatchPrices_OneRequestForManyProducts_AndMapsFields()
        {
            var fetcher = new FakeFetcher(path => Json($$"""{"data":[{{Item("1", 100000)}},{{Item("2", 200000, "out_of_stock")}}]}"""));
            var scraper = Create(fetcher);

            var result = await scraper.GetCurrentPricesAsync(new[] { Req("1"), Req("2"), Req("3") });

            var call = Assert.Single(fetcher.Calls);
            Assert.Equal(new[] { "1", "2", "3" }, IdsIn(call.Path));
            Assert.Contains("limit=3", call.Path);
            var first = result[Req("1").ProductUrl].Product;
            Assert.Equal(100000m, first.Price);
            Assert.Equal(101000m, first.OriginalPrice);
            Assert.True(first.IsInStock);
            Assert.Equal(TikiUrlParser.NormalizeProductUrl("1"), first.Url);
            Assert.False(result[Req("2").ProductUrl].Product.IsInStock);     // inventory_status out_of_stock
            Assert.False(result.ContainsKey(Req("3").ProductUrl));           // not returned → the price job fetches it alone
            Assert.Equal("1", result[Req("1").ProductUrl].PlatformProductId);
        }

        [Fact]
        public async Task BatchPrices_SplitIntoBatchesOf40()
        {
            var fetcher = new FakeFetcher(path => Json("{\"data\":[" + string.Join(",", IdsIn(path).Select(id => Item(id, 1000))) + "]}"));
            var ids = Enumerable.Range(1, 45).Select(i => i.ToString()).ToList();

            var result = await Create(fetcher).GetCurrentPricesAsync(ids.Select(Req).ToList());

            Assert.Equal(2, fetcher.Calls.Count);
            Assert.Equal(TikiScraper.BatchSize, IdsIn(fetcher.Calls[0].Path).Count());
            Assert.Equal(45, result.Count);
        }

        [Fact]
        public async Task BatchPrices_OneFailedBatchIsSkipped_AllFailedThrows()
        {
            var calls = 0;
            var partly = new FakeFetcher(path => ++calls == 1 ? throw new HttpRequestException("403", null, System.Net.HttpStatusCode.Forbidden)
                : Json("{\"data\":[" + string.Join(",", IdsIn(path).Select(id => Item(id, 1000))) + "]}"));
            var ids = Enumerable.Range(1, 45).Select(i => Req(i.ToString())).ToList();

            var result = await Create(partly).GetCurrentPricesAsync(ids);
            Assert.Equal(5, result.Count);                                     // second batch only

            var broken = new FakeFetcher(_ => throw new HttpRequestException("timeout"));
            await Assert.ThrowsAsync<HttpRequestException>(() => Create(broken).GetCurrentPricesAsync(ids));
        }

        [Fact]
        public void IdentifiesItselfAsTiki()
        {
            var scraper = Create();
            Assert.Equal("Tiki", scraper.Platform);
            Assert.True(scraper.CanHandle("https://tiki.vn/abc-p1.html"));
            Assert.False(scraper.CanHandle("https://shopee.vn/abc-p1.html"));
        }

        [Theory]
        [InlineData("https://tiki.vn/dien-thoai-iphone-15-p184036446.html?spid=1", true, "https://tiki.vn/product-p184036446.html")]
        [InlineData("https://tiki.vn/khuyen-mai", false, null)]
        public void TryNormalizeProductUrl(string link, bool ok, string? expected)
        {
            Assert.Equal(ok, Create().TryNormalizeProductUrl(link, out var normalized));
            Assert.Equal(expected, normalized);
        }

        [Fact]
        public async Task GetProductAsync_CallsDetailApiWithSpid_AndMapsFields()
        {
            var fetcher = new FakeFetcher(_ => Json("{\"name\":\"iPhone 15\",\"price\":20000000,\"original_price\":25000000,\"thumbnail_url\":\"img.jpg\",\"description\":\"mô tả\"}"));

            var product = await Create(fetcher).GetProductAsync("https://tiki.vn/iphone-p123.html?spid=456");

            Assert.Equal("/api/v2/products/123?spid=456", fetcher.Calls.Single().Path);
            Assert.Equal("123", product.ExternalId);
            Assert.Equal("iPhone 15", product.Name);
            Assert.Equal(20000000m, product.Price);
            Assert.Equal(25000000m, product.OriginalPrice);
            Assert.Equal("img.jpg", product.ImageUrl);
            Assert.Equal("mô tả", product.Description);
            Assert.Equal("https://tiki.vn/product-p123.html", product.Url);
            Assert.Null(product.IsAvailable); // the API does not return inventory_status → no conclusion
        }

        [Fact]
        public async Task GetProductAsync_ReadsInventoryStatus()
        {
            // Like the sample iPhone 11 at the time of checking: "upcoming" but still priced
            var fetcher = new FakeFetcher(_ => Json("{\"name\":\"Apple iPhone 11\",\"price\":15999000,\"inventory_status\":\"upcoming\"}"));

            var product = await Create(fetcher).GetProductAsync("https://tiki.vn/iphone-p184036446.html");

            Assert.False(product.IsAvailable);
            Assert.False(product.IsInStock);
            Assert.Equal(15999000m, product.Price);
            Assert.False(product.IsDiscontinued); // coming soon ≠ discontinued
        }

        [Theory]
        [InlineData("discontinue", true)]
        [InlineData("Discontinued", true)]
        [InlineData("out_of_stock", false)]
        [InlineData("upcoming", false)]
        [InlineData("available", false)]
        public async Task GetProductAsync_FlagsDiscontinued(string status, bool discontinued)
        {
            var fetcher = new FakeFetcher(_ => Json($"{{\"name\":\"SP\",\"price\":100000,\"inventory_status\":\"{status}\"}}"));

            var product = await Create(fetcher).GetProductAsync("https://tiki.vn/sp-p1.html");

            Assert.Equal(discontinued, product.IsDiscontinued);
            if (discontinued) Assert.False(product.IsInStock); // still counted as out of stock as before
        }

        [Fact]
        public async Task GetProductAsync_MissingFields_AreNull()
        {
            // The caller (AddProduct / PriceCrawler) applies default values like the old code
            var product = await Create(new FakeFetcher(_ => Json("{\"price\":\"không phải số\"}"))).GetProductAsync("https://tiki.vn/x-p1.html");

            Assert.Null(product.Name);
            Assert.Null(product.Price);
            Assert.Null(product.ImageUrl);
        }

        [Fact]
        public async Task SearchAsync_BuildsPath_PassesOptions_AndParsesList()
        {
            var options = new FetchOptions { Timeout = TimeSpan.FromSeconds(5) };
            var fetcher = new FakeFetcher(_ => Json(
                "{\"data\":[" +
                "{\"id\":1,\"name\":\"A\",\"price\":100,\"thumbnail_url\":\"a.jpg\",\"url_path\":\"a-p1.html?spid=9\"}," +
                "{\"name\":\"không có id – bị bỏ\"}," +
                "{\"id\":2,\"name\":\"B\"}" +
                "]}"));

            var results = await Create(fetcher).SearchAsync("iphone 15", 10, options);

            Assert.Equal("/api/v2/products?limit=10&q=iphone%2015", fetcher.Calls.Single().Path);
            Assert.Same(options, fetcher.Calls.Single().Options);
            Assert.Equal(2, results.Count);
            Assert.Equal("1", results[0].ExternalId);
            Assert.Equal(100m, results[0].Price);
            Assert.Equal("https://tiki.vn/a-p1.html?spid=9", results[0].Url);
            Assert.Null(results[1].Price);
            Assert.Equal("", results[1].Url);
        }

        [Fact]
        public async Task SearchAsync_NoDataArray_ReturnsEmpty()
        {
            Assert.Empty(await Create(new FakeFetcher(_ => Json("{\"error\":\"x\"}"))).SearchAsync("a", 10));
        }

        [Fact]
        public async Task GetCurrentEventsAsync_ParsesBanners_AndFormatsTitle()
        {
            var fetcher = new FakeFetcher(_ => Json(
                "{\"data\":[{\"banners\":[" +
                "{\"id\":11,\"title\":\"https://tiki.vn/khuyen-mai/fonterra-chinh-hang\",\"image_url\":\"b.jpg\",\"url\":\"https://tiki.vn/khuyen-mai/fonterra-chinh-hang?itm=1\"}," +
                "{\"id\":0,\"title\":\"bị bỏ vì id = 0\",\"url\":\"https://x\"}," +
                "{\"id\":12,\"title\":\"bị bỏ vì không có url\"}" +
                "]}]}"));

            var events = await Create(fetcher).GetCurrentEventsAsync();

            Assert.Equal("https://tka.tiki.vn/widget/api/v1/banners-group?group=banner_carousel_2_8", fetcher.Calls.Single().Path);
            var evt = Assert.Single(events);
            Assert.Equal(11, evt.ExternalId);
            Assert.Equal("Fonterra Chinh Hang", evt.Title);
            Assert.Equal("https://tiki.vn/khuyen-mai/fonterra-chinh-hang?itm=1", evt.Url);
            Assert.Equal("b.jpg", evt.ImageUrl);
        }

        [Fact]
        public async Task GetCurrentEventsAsync_NoEvents_ThrowsWithRawJson()
        {
            // Original behaviour: the Admin sees Tiki's JSON right in Swagger/UI to know whether the WAF blocked it or the structure changed
            var ex = await Assert.ThrowsAsync<Exception>(() => Create(new FakeFetcher(_ => Json("{\"data\":[]}"))).GetCurrentEventsAsync());

            Assert.Equal("Tiki returned: {\"data\":[]}", ex.Message);
        }

        [Fact]
        public async Task GetEventProductsAsync_ParsesDomResult()
        {
            var browser = new FakeBrowser(() => Json(
                "{\"data\":[{\"id\":5,\"name\":\"Sữa\",\"price\":90000,\"original_price\":120000,\"thumbnail_url\":\"s.jpg\",\"url_path\":\"sua-p5.html\"}]}"));

            var product = Assert.Single(await Create(browser: browser).GetEventProductsAsync("https://tiki.vn/khuyen-mai/x"));

            Assert.Equal("5", product.ExternalId);
            Assert.Equal(90000m, product.Price);
            Assert.Equal(120000m, product.OriginalPrice);
            Assert.Equal("https://tiki.vn/sua-p5.html", product.Url);
        }

        [Fact]
        public async Task GetEventProductsAsync_BrowserError_ReturnsEmpty()
        {
            var browser = new FakeBrowser(() => throw new TimeoutException());

            Assert.Empty(await Create(browser: browser).GetEventProductsAsync("https://tiki.vn/khuyen-mai/x"));
        }
    }
}
