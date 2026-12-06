using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class ProductTrackingServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakePlatformScraper _scraper = new();
        private readonly ProductTrackingService _service;

        public ProductTrackingServiceTests()
        {
            var ctx = _db.Context;
            _service = new ProductTrackingService(
                new UserRepository(ctx), new ProductRepository(ctx), new TrackedItemRepository(ctx), new EventRepository(ctx), new PriceHistoryRepository(ctx),
                new SingleScraperResolver(_scraper), new EfUnitOfWork(ctx), new NewProductGate(), NullLogger<ProductTrackingService>.Instance);

            _scraper.Products[FakePlatformScraper.Normalized("123")] = new ScrapedProduct
            {
                ExternalId = "123", Name = "iPhone 15", Price = 20000000, ImageUrl = "i.jpg", Description = "mô tả"
            };
        }

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task AddProduct_NewLink_ScrapesSavesNormalizedProduct_AndTracks()
        {
            var user = _db.AddUser("u@test.vn");

            await _service.AddProductAsync("https://fake.vn/iphone-15-p123.html?spid=9", "u@test.vn");

            using var fresh = _db.Fresh();
            var product = fresh.Product.Single();
            Assert.Equal("https://fake.vn/product-p123.html", product.ProductLink);
            Assert.Equal("iPhone 15", product.ProductName);
            Assert.Equal(20000000m, fresh.Item.Single().InitialPrice); // the initial price is stored per tracker
            Assert.Equal(20000000m, product.LatestPrice);
            Assert.Equal(20000000m, fresh.PriceHistory.Single().Price); // first point of the price chart
            Assert.Equal("mô tả", product.Description);
            Assert.Single(fresh.Item.Where(i => i.UserId == user.UserId && i.ProductId == product.ProductId));
            Assert.Equal(new[] { "https://fake.vn/product-p123.html" }, _scraper.RequestedUrls);
        }

        [Fact]
        public async Task AddProduct_SameProductTwice_NoDuplicateProductOrItem_AndNoSecondScrape()
        {
            _db.AddUser("u@test.vn");

            await _service.AddProductAsync("https://fake.vn/iphone-15-p123.html", "u@test.vn");
            await _service.AddProductAsync("https://fake.vn/khac-ten-p123.html?x=1", "u@test.vn");

            using var fresh = _db.Fresh();
            Assert.Single(fresh.Product);
            Assert.Single(fresh.Item);
            Assert.Single(_scraper.RequestedUrls);
        }

        [Fact]
        public async Task AddProduct_MissingScrapedFields_UsesLegacyDefaults()
        {
            _db.AddUser("u@test.vn");
            _scraper.Products[FakePlatformScraper.Normalized("7")] = new ScrapedProduct { ExternalId = "7" };

            await _service.AddProductAsync("https://fake.vn/x-p7.html", "u@test.vn");

            var product = _db.Fresh().Product.Single();
            Assert.Equal("Unknown product", product.ProductName);
            Assert.Null(_db.Fresh().Item.Single().InitialPrice);  // no price → null (the price job fills it once there is a price)
            Assert.Empty(_db.Fresh().PriceHistory);               // a price of 0 is never written to history
            Assert.Equal("", product.ImageURL);
            Assert.False(product.IsInStock); // no price → counts as out of stock, tracking still allowed
            Assert.NotNull(product.OutOfStockSince);
            Assert.Single(_db.Fresh().Item);
        }

        [Fact]
        public async Task AddProduct_OutOfStockWithPrice_IsTracked_KeepsShownPrice()
        {
            _db.AddUser("u@test.vn");
            _scraper.Products[FakePlatformScraper.Normalized("8")] = new ScrapedProduct { Name = "iPhone 15 Pro cũ", Price = 16390000, IsAvailable = false };

            await _service.AddProductAsync("https://fake.vn/iphone-p8.html", "u@test.vn");

            var product = _db.Fresh().Product.Single();
            Assert.False(product.IsInStock);
            Assert.Equal(16390000m, product.LatestPrice);
            Assert.Equal(16390000m, _db.Fresh().Item.Single().InitialPrice);
            Assert.Single(_db.Fresh().Item);
        }

        [Fact]
        public async Task AddProduct_InStock_HasNoOutOfStockDate()
        {
            _db.AddUser("u@test.vn");

            await _service.AddProductAsync("https://fake.vn/iphone-15-p123.html", "u@test.vn");

            var product = _db.Fresh().Product.Single();
            Assert.True(product.IsInStock);
            Assert.Null(product.OutOfStockSince);
        }

        [Theory]
        [InlineData("https://other.vn/x-p123.html")]   // unsupported platform
        [InlineData("https://fake.vn/khuyen-mai")]     // no product ID
        public async Task AddProduct_InvalidLink_ThrowsGenericMessage(string link)
        {
            _db.AddUser("u@test.vn");

            var ex = await Assert.ThrowsAsync<Exception>(() => _service.AddProductAsync(link, "u@test.vn"));
            // One message for every platform (previously "Link Tiki không hợp lệ..." – wrong once a second platform existed)
            Assert.Equal("Invalid product link or unsupported platform.", ex.Message);
        }

        [Fact]
        public async Task AddProduct_UnknownUser_ThrowsLegacyMessage()
        {
            var ex = await Assert.ThrowsAsync<Exception>(() => _service.AddProductAsync("https://fake.vn/x-p123.html", "ai@test.vn"));
            Assert.Equal("User not found.", ex.Message);
        }

        [Fact]
        public async Task AddProduct_ScrapeFails_PropagatesError_AndSavesNothing()
        {
            _db.AddUser("u@test.vn");

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _service.AddProductAsync("https://fake.vn/x-p999.html", "u@test.vn"));
            Assert.Equal("Lấy dữ liệu thất bại.", ex.Message);
            Assert.Empty(_db.Fresh().Product);
        }

        [Fact]
        public async Task AddProduct_WithCampaignLink_LinksProductToMatchingEvent()
        {
            _db.AddUser("u@test.vn");
            var evt = _db.AddEvent("Sale", "https://fake.vn/khuyen-mai/sale?itm_campaign=SALE_11");

            await _service.AddProductAsync("https://fake.vn/iphone-p123.html?itm_campaign=sale_11&src=x", "u@test.vn");

            using var fresh = _db.Fresh();
            var link = Assert.Single(fresh.EventProduct);
            Assert.Equal(evt.EventId, link.EventId);
            Assert.Equal(fresh.Product.Single().ProductId, link.ProductId);
        }

        [Fact]
        public async Task TrackDeal_NormalizesLink_UsesRegularPriceFromProductPage_ThenReportsAlreadyTracking()
        {
            var user = _db.AddUser("u@test.vn");
            // Flash sale price 15M – the product page (regular price) says 20M
            var deal = new TrackDealDto { ProductLink = "https://fake.vn/iphone-p123.html?spid=1", ProductName = "iPhone", CurrentPrice = 15000000, ImageURL = "s.jpg" };

            Assert.Equal(TrackDealResult.Added, await _service.TrackDealAsync(user.UserId, deal));
            Assert.Equal(TrackDealResult.AlreadyTracking, await _service.TrackDealAsync(user.UserId, deal));

            using var fresh = _db.Fresh();
            var product = fresh.Product.Single();
            Assert.Equal(FakePlatformScraper.Normalized("123"), product.ProductLink); // same link as when added manually → no duplicate
            Assert.Equal(20000000m, fresh.Item.Single().InitialPrice); // regular price, not the deal price
            Assert.Equal("iPhone 15", product.ProductName);
            Assert.Single(fresh.Item);
        }

        [Fact]
        public async Task TrackDeal_SameProductAddedManually_ReusesIt()
        {
            var user = _db.AddUser("u@test.vn");
            var other = _db.AddUser("o@test.vn");
            await _service.AddProductAsync("https://fake.vn/iphone-p123.html", "o@test.vn");

            await _service.TrackDealAsync(user.UserId, new TrackDealDto { ProductLink = "https://fake.vn/x-p123.html?itm=1", ProductName = "iPhone", CurrentPrice = 1 });

            using var fresh = _db.Fresh();
            Assert.Single(fresh.Product);
            Assert.Equal(2, fresh.Item.Count());
        }

        [Fact]
        public async Task TrackDeal_ScrapeFails_FallsBackToDealInfo()
        {
            var user = _db.AddUser("u@test.vn");
            var deal = new TrackDealDto { ProductLink = "https://fake.vn/sua-p5.html?spid=1", ProductName = "Sữa", CurrentPrice = 90000, ImageURL = "s.jpg" };

            Assert.Equal(TrackDealResult.Added, await _service.TrackDealAsync(user.UserId, deal)); // the fake scraper has no p5 → error

            var product = _db.Fresh().Product.Single();
            Assert.Equal(FakePlatformScraper.Normalized("5"), product.ProductLink);
            Assert.Equal("Sữa", product.ProductName);
            Assert.Equal(90000m, _db.Fresh().Item.Single().InitialPrice);
        }

        [Fact]
        public async Task TrackDeal_UnsupportedLink_Throws()
        {
            var user = _db.AddUser("u@test.vn");

            var ex = await Assert.ThrowsAsync<Exception>(() => _service.TrackDealAsync(user.UserId,
                new TrackDealDto { ProductLink = "https://shopee.vn/abc", ProductName = "x", CurrentPrice = 1 }));

            Assert.Equal(ProductTrackingService.InvalidLinkMessage, ex.Message);
            Assert.Empty(_db.Fresh().Product);
        }

        [Fact]
        public async Task GetTrackedProducts_OnlyUsersProducts_NewestFirst()
        {
            var user = _db.AddUser("u@test.vn");
            var other = _db.AddUser("o@test.vn");
            var older = _db.AddProduct("https://fake.vn/a-p1.html", addedAt: DateTime.UtcNow.AddDays(-2));
            var newer = _db.AddProduct("https://fake.vn/b-p2.html", addedAt: DateTime.UtcNow);
            var notMine = _db.AddProduct("https://fake.vn/c-p3.html");
            _db.Track(user, older);
            _db.Track(user, newer);
            _db.Track(other, notMine);

            var products = await _service.GetTrackedProductsAsync("u@test.vn");

            Assert.Equal(new[] { newer.ProductId, older.ProductId }, products.Select(p => p.ProductId));
            Assert.Empty(await _service.GetTrackedProductsAsync("ai@test.vn"));
        }

        [Theory]
        [InlineData("dien thoai")]
        [InlineData(" ĐIỆN THOẠI ")]
        [InlineData("DIE\u0323\u0302N THOA\u0323I")]
        [InlineData("dIEn")]
        public async Task GetTrackedProducts_SearchesNamesIgnoringVietnameseAccentsAndCase(string search)
        {
            var user = _db.AddUser("u@test.vn");
            var other = _db.AddUser("o@test.vn");
            var match = _db.AddProduct("https://fake.vn/a-p1.html", name: "Điện thoại mới");
            var noMatch = _db.AddProduct("https://fake.vn/b-p2.html", name: "Máy tính");
            var otherMatch = _db.AddProduct("https://fake.vn/c-p3.html", name: "Điện thoại riêng");
            _db.Track(user, match, targetPrice: 900);
            _db.Track(user, noMatch);
            _db.Track(other, otherMatch);

            var product = Assert.Single(await _service.GetTrackedProductsAsync("u@test.vn", search));

            Assert.Equal(match.ProductId, product.ProductId);
            Assert.Equal(900m, product.TargetPrice);
        }

        [Fact]
        public async Task GetTrackedProducts_SearchHandlesEmptyAndUnmatchedQueries()
        {
            var user = _db.AddUser("u@test.vn");
            var older = _db.AddProduct("https://fake.vn/a-p1.html", addedAt: DateTime.UtcNow.AddDays(-1), name: "Điện thoại");
            var newer = _db.AddProduct("https://fake.vn/b-p2.html", addedAt: DateTime.UtcNow, name: "Tai nghe");
            _db.Track(user, older);
            _db.Track(user, newer);

            var expected = new[] { newer.ProductId, older.ProductId };
            Assert.Equal(expected, (await _service.GetTrackedProductsAsync("u@test.vn", "")).Select(p => p.ProductId));
            Assert.Equal(expected, (await _service.GetTrackedProductsAsync("u@test.vn", "  ")).Select(p => p.ProductId));
            Assert.Empty(await _service.GetTrackedProductsAsync("u@test.vn", "không khớp"));
            Assert.Empty(await _service.GetTrackedProductsAsync("u@test.vn", "\u0301"));
        }

        [Fact]
        public async Task GetTrackedProductsPage_FiltersBeforePagingAndKeepsUserScope()
        {
            var user = _db.AddUser("u@test.vn");
            var other = _db.AddUser("o@test.vn");
            var moreExpensive = _db.AddProduct("https://fake.vn/a-p1.html", price: 1000, name: "Đại tiệc điện máy");
            var cheaper = _db.AddProduct("https://fake.vn/b-p2.html", price: 900, name: "Đại tiệc điện máy");
            var otherUsersProduct = _db.AddProduct("https://fake.vn/c-p3.html", price: 1, name: "Đại tiệc điện máy");
            _db.Track(user, moreExpensive, targetPrice: 750);
            _db.Track(user, cheaper, targetPrice: 650);
            _db.Track(other, otherUsersProduct, targetPrice: 1);
            moreExpensive.LatestPrice = 800;
            cheaper.LatestPrice = 700;
            _db.Context.SaveChanges();

            var firstPage = await _service.GetTrackedProductsPageAsync(
                "u@test.vn", "dai tiec", "all", "below-initial", "all", "price-asc", 1, 1);
            var secondPage = await _service.GetTrackedProductsPageAsync(
                "u@test.vn", "dai tiec", "all", "below-initial", "all", "price-asc", 2, 1);
            var pastLastPage = await _service.GetTrackedProductsPageAsync(
                "u@test.vn", "dai tiec", "all", "below-initial", "all", "price-asc", 3, 1);
            var noSearchMatches = await _service.GetTrackedProductsPageAsync(
                "u@test.vn", "khong co", "all", "all", "all", "default", 1, 20);

            Assert.Equal(2, firstPage.Total);
            Assert.True(firstPage.HasTrackedProducts);
            Assert.Equal(cheaper.ProductId, Assert.Single(firstPage.Items).ProductId);
            Assert.Equal(moreExpensive.ProductId, Assert.Single(secondPage.Items).ProductId);
            Assert.Empty(pastLastPage.Items);
            Assert.Equal(2, pastLastPage.Total);
            Assert.Equal(0, noSearchMatches.Total);
            Assert.True(noSearchMatches.HasTrackedProducts);
        }

        [Fact]
        public async Task GetTrackedProductsPage_UsesProductIdToBreakSortTies()
        {
            var user = _db.AddUser("u@test.vn");
            var first = _db.AddProduct("https://fake.vn/a-p1.html", price: 1000);
            var second = _db.AddProduct("https://fake.vn/b-p2.html", price: 1000);
            _db.Track(user, first);
            _db.Track(user, second);

            var pageOne = await _service.GetTrackedProductsPageAsync(
                user.Email, null, "all", "all", "all", "price-asc", 1, 1);
            var pageTwo = await _service.GetTrackedProductsPageAsync(
                user.Email, null, "all", "all", "all", "price-asc", 2, 1);
            var expected = new[] { first.ProductId, second.ProductId }.OrderBy(id => id).ToArray();

            Assert.Equal(expected, new[] { pageOne.Items[0].ProductId, pageTwo.Items[0].ProductId });
        }

        [Fact]
        public async Task InitialPrice_IsPerUser_PriceAtTheTimeEachStartedTracking()
        {
            _db.AddUser("a@test.vn");
            _db.AddUser("b@test.vn");
            await _service.AddProductAsync("https://fake.vn/iphone-p123.html", "a@test.vn"); // price at this time 20M

            // The price job updates the price, then a second user starts tracking (changed through the service's own context)
            _db.Context.Product.Single().LatestPrice = 18000000;
            _db.Context.SaveChanges();
            await _service.AddProductAsync("https://fake.vn/iphone-p123.html", "b@test.vn");

            var a = Assert.Single(await _service.GetTrackedProductsAsync("a@test.vn"));
            var b = Assert.Single(await _service.GetTrackedProductsAsync("b@test.vn"));
            Assert.Equal(20000000m, a.InitialPrice);
            Assert.Equal(18000000m, b.InitialPrice);
            Assert.Equal(18000000m, a.LatestPrice);
            Assert.Equal("iPhone 15", a.ProductName); // the Product fields are all still there as before
        }

        [Fact]
        public async Task Lists_LeaveOutDescriptionAndHighlights_DetailKeepsEverything()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 5000);
            product.Description = "<p>" + new string('x', 50_000) + "</p>";   // a large CellphoneS-like description
            product.Highlights = new List<string> { "Chip A17", "Camera 48MP" };
            product.ImageUrls = Enumerable.Range(1, 10).Select(i => $"https://cdn/{i}.jpg").ToList();
            _db.Context.SaveChanges();
            _db.Track(user, product);

            var fromList = Assert.Single(await _service.GetTrackedProductsAsync("u@test.vn"));
            var fromPage = Assert.Single((await _service.GetTrackedProductsPageAsync("u@test.vn", null, "all", "all", "all", "default", 1, 20)).Items);
            foreach (var item in new[] { fromList, fromPage })
            {
                Assert.Null(item.Description);
                Assert.Empty(item.Highlights);
                Assert.Equal(TrackedProductDTO.ListImageLimit, item.ImageUrls.Count);
                Assert.Equal(5000m, item.LatestPrice);   // what the card shows is still there
            }

            var detail = await _service.GetTrackedProductAsync(product.ProductId, "u@test.vn");
            Assert.Equal(product.Description, detail.Description);
            Assert.Equal(2, detail.Highlights.Count);
            Assert.Equal(10, detail.ImageUrls.Count);
        }

        [Fact]
        public async Task GetTrackedProduct_ForOwner_HasInitialPrice_AdminNotTracking_GetsNull()
        {
            var owner = _db.AddUser("u@test.vn");
            _db.AddUser("admin@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 5000);
            _db.Track(owner, product);

            Assert.Equal(5000m, (await _service.GetTrackedProductAsync(product.ProductId, "u@test.vn"))!.InitialPrice);
            var adminView = await _service.GetTrackedProductAsync(product.ProductId, "admin@test.vn");
            Assert.Null(adminView!.InitialPrice);
            Assert.Equal(5000m, adminView.LatestPrice);
            Assert.Null(await _service.GetTrackedProductAsync(Guid.NewGuid(), "u@test.vn"));
        }

        [Fact]
        public async Task Untrack_RemovesItem_KeepsProduct()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Track(user, product);

            Assert.True(await _service.UntrackProductAsync(product.ProductId, "u@test.vn"));

            using var fresh = _db.Fresh();
            Assert.Empty(fresh.Item);
            Assert.Single(fresh.Product);
        }

        // ---- Tracker counter: recounted from the Item table in one statement, so a drifted value is corrected

        [Fact]
        public async Task AddProduct_ExistingProductWithDriftedCounter_CountsRealTrackers()
        {
            var first = _db.AddUser("a@test.vn");
            _db.AddUser("b@test.vn");
            var product = _db.AddProduct(FakePlatformScraper.Normalized("1"));
            _db.Track(first, product);
            SetCounter(product.ProductId, 0); // lost update from two simultaneous adds (old read-add-write code)

            await _service.AddProductAsync("https://fake.vn/x-p1.html", "b@test.vn");

            Assert.Equal(2, _db.Fresh().Product.Single().ActiveTrackersCount);
            Assert.Empty(_scraper.RequestedUrls); // existing product → no scraping
        }

        [Fact]
        public async Task AddProduct_SeveralUsers_SchedulesCrawlOnce_AndKeepsHighestTarget()
        {
            foreach (var email in new[] { "a@test.vn", "b@test.vn", "c@test.vn" }) _db.AddUser(email);

            await _service.AddProductAsync("https://fake.vn/x-p123.html", "a@test.vn", targetPrice: 100);
            await _service.AddProductAsync("https://fake.vn/x-p123.html", "b@test.vn", targetPrice: 300);
            await _service.AddProductAsync("https://fake.vn/x-p123.html", "c@test.vn", targetPrice: 200);

            var product = _db.Fresh().Product.Single();
            Assert.Equal(3, product.ActiveTrackersCount);
            Assert.Equal(300m, product.MaxTargetPrice);
            Assert.Equal(3, product.CurrentTier);
            Assert.Equal(1440, product.CrawlIntervalMinutes);
            Assert.NotNull(product.NextCrawlAt);
        }

        [Fact]
        public async Task Untrack_UsesRealCount_LastTrackerSwitchesToTier4()
        {
            var a = _db.AddUser("a@test.vn");
            var b = _db.AddUser("b@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Track(a, product, targetPrice: 500);
            _db.Track(b, product);
            SetCounter(product.ProductId, 1); // drifted: 2 users track it but the counter says 1

            await _service.UntrackProductAsync(product.ProductId, "a@test.vn");

            var afterFirst = _db.Fresh().Product.Single();
            Assert.Equal(1, afterFirst.ActiveTrackersCount); // old code: 1 - 1 = 0 → crawling stopped for user b
            Assert.NotEqual(4, afterFirst.CurrentTier);

            await _service.UntrackProductAsync(product.ProductId, "b@test.vn");

            var afterLast = _db.Fresh().Product.Single();
            Assert.Equal(0, afterLast.ActiveTrackersCount);
            Assert.Equal(4, afterLast.CurrentTier);
            Assert.Equal(43200, afterLast.CrawlIntervalMinutes);
            Assert.Null(afterLast.MaxTargetPrice);
        }

        [Fact]
        public async Task Untrack_HighestTargetRemoved_CrawlsAgainNow()
        {
            var a = _db.AddUser("a@test.vn");
            var b = _db.AddUser("b@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Track(a, product, targetPrice: 900);
            _db.Track(b, product, targetPrice: 100);
            using (var ctx = _db.Fresh())
            {
                ctx.Product.Single().NextCrawlAt = DateTimeOffset.UtcNow.AddDays(1);
                ctx.SaveChanges();
            }

            await _service.UntrackProductAsync(product.ProductId, "a@test.vn");

            Assert.True(_db.Fresh().Product.Single().NextCrawlAt <= DateTimeOffset.UtcNow.AddMinutes(1));
        }

        private void SetCounter(Guid productId, int value)
        {
            using var ctx = _db.Fresh();
            ctx.Product.Single(p => p.ProductId == productId).ActiveTrackersCount = value;
            ctx.SaveChanges();
        }

        [Fact]
        public async Task Untrack_NotTracked_ThrowsLegacyMessage()
        {
            _db.AddUser("u@test.vn");

            var ex = await Assert.ThrowsAsync<Exception>(() => _service.UntrackProductAsync(Guid.NewGuid(), "u@test.vn"));
            Assert.Equal("This product is not in your tracking list.", ex.Message);
        }
    }
}
