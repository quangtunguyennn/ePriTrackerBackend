using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>
    /// Tier-based price job: keeps every rule of the old job (PriceCrawlerService) + picks due products and schedules the next crawl.
    /// </summary>
    public class PriceCrawlerWorkerTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakePlatformScraper _scraper = new();
        private readonly RecordingNotifications _notifications = new();

        public void Dispose() => _db.Dispose();

        /// <summary>Records calls instead of creating notifications / sending emails.</summary>
        private sealed class RecordingNotifications : INotificationService
        {
            public void AddProductAddedNotification(Guid userId, Product product) { }
            public void AddProductAddFailedNotification(Guid userId, string productLink, string reason) { }
            public List<(Guid ProductId, decimal Price)> Calls { get; } = new();
            public Task ProcessPriceDropNotificationsAsync(Product product, decimal newPrice)
            {
                Calls.Add((product.ProductId, newPrice));
                return Task.CompletedTask;
            }

            public List<(Guid ProductId, decimal Price)> Rearms { get; } = new();
            public Task RearmTargetAlertsAsync(Product product, decimal newPrice)
            {
                Rearms.Add((product.ProductId, newPrice));
                return Task.CompletedTask;
            }

            public int Publishes { get; private set; }
            public Task PublishPendingAsync()
            {
                Publishes++;
                return Task.CompletedTask;
            }

            public List<Guid> Delisted { get; } = new();
            public Task ProcessDelistedNotificationsAsync(Product product)
            {
                Delisted.Add(product.ProductId);
                return Task.CompletedTask;
            }
        }

        private PriceCrawlerWorker Job() => Job(_scraper);

        /// <summary>
        /// A tracked product (fake platform link "fake.vn"), with a gallery by default (ImageUrls = []) like every product
        /// after the feature was added; tests about older products set ImageUrls = null.
        /// </summary>
        private Product Tracked(string id, decimal price, bool inStock = true)
        {
            var user = _db.Context.User.FirstOrDefault() ?? _db.AddUser("u@test.vn");
            var product = _db.AddProduct(FakePlatformScraper.Normalized(id), price: price);
            product.ImageUrls = new List<string>();
            _db.Context.SaveChanges();
            if (!inStock)
            {
                product.IsInStock = false;
                product.OutOfStockSince = DateTimeOffset.UtcNow.AddDays(-3);
                _db.Context.SaveChanges();
            }
            _db.Track(user, product);
            return product;
        }

        /// <summary>Product with gallery images → the job uses batch prices as usual.</summary>
        private Product WithGallery(Product p)
        {
            p.ImageUrls = new List<string> { "https://cdn/a.jpg" };
            _db.Context.SaveChanges();
            return p;
        }

        private Product Reload(Product p) => _db.Fresh().Product.Single(x => x.ProductId == p.ProductId);

        [Fact]
        public async Task UpdatesOnlyChangedPrices_AddsHistory_SkipsUntrackedAndFailed()
        {
            var user = _db.AddUser("u@test.vn");
            var changed = _db.AddProduct(FakePlatformScraper.Normalized("1"), price: 1000);
            var same = _db.AddProduct(FakePlatformScraper.Normalized("2"), price: 500);
            var failing = _db.AddProduct(FakePlatformScraper.Normalized("3"), price: 300);   // not in the scraper → error
            var otherPlatform = _db.AddProduct("https://other.vn/x-p4.html", price: 100);    // unsupported platform
            var untracked = _db.AddProduct(FakePlatformScraper.Normalized("5"), price: 50);  // nobody tracks it
            foreach (var p in new[] { changed, same, failing, otherPlatform }) _db.Track(user, p);

            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 900 };
            _scraper.Products[FakePlatformScraper.Normalized("2")] = new ScrapedProduct { Price = 500 };
            _scraper.Products[FakePlatformScraper.Normalized("5")] = new ScrapedProduct { Price = 1 };

            await Job().ProcessPendingProductsAsync();

            using var fresh = _db.Fresh();
            Assert.Equal(900m, fresh.Product.Single(p => p.ProductId == changed.ProductId).LatestPrice);
            Assert.Equal(1000m, fresh.Item.Single(i => i.ProductId == changed.ProductId).InitialPrice); // the job does not change the initial price
            Assert.Equal(50m, fresh.Product.Single(p => p.ProductId == untracked.ProductId).LatestPrice);
            Assert.All(fresh.Product, p => Assert.True(p.IsInStock)); // network errors / unknown platforms are not treated as out of stock

            // A successful scrape is recorded even if the price did not change; failed scrapes are not
            Assert.NotNull(fresh.Product.Single(p => p.ProductId == same.ProductId).LastCheckedAt);
            Assert.NotNull(fresh.Product.Single(p => p.ProductId == changed.ProductId).LastCheckedAt);
            Assert.Null(fresh.Product.Single(p => p.ProductId == failing.ProductId).LastCheckedAt);

            var history = Assert.Single(fresh.PriceHistory);
            Assert.Equal(changed.ProductId, history.ProductId);
            Assert.Equal(900m, history.Price);
            Assert.DoesNotContain(FakePlatformScraper.Normalized("5"), _scraper.RequestedUrls);
        }

        [Theory]
        [InlineData(false, 16390000)] // platform says out of stock but still shows a price
        [InlineData(null, null)]      // platform has no price (CellphoneS returns 0 → null)
        [InlineData(false, null)]
        public async Task OutOfStock_KeepsLatestPrice_FlagsProduct_NoHistory(bool? available, int? price)
        {
            var product = Tracked("1", 20000000);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = price, IsAvailable = available };
            var before = DateTimeOffset.UtcNow.AddSeconds(-1);

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.False(stored.IsInStock);
            Assert.True(stored.OutOfStockSince >= before);
            Assert.Equal(20000000m, stored.LatestPrice); // keep the latest price
            Assert.Empty(_db.Fresh().PriceHistory);
            Assert.Single(_db.Fresh().Item);             // not untracked automatically
        }

        [Fact]
        public async Task StillOutOfStock_KeepsOriginalOutOfStockSince()
        {
            var product = Tracked("1", 1000, inStock: false);
            var since = Reload(product).OutOfStockSince;
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 900, IsAvailable = false };

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.False(stored.IsInStock);
            Assert.Equal(since, stored.OutOfStockSince);
            Assert.Equal(1000m, stored.LatestPrice);
        }

        [Fact]
        public async Task BackInStock_ClearsFlag_AndUpdatesPrice()
        {
            var product = Tracked("1", 1000, inStock: false);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 950, IsAvailable = true };

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.True(stored.IsInStock);
            Assert.Null(stored.OutOfStockSince);
            Assert.Equal(950m, stored.LatestPrice);
            Assert.Equal(950m, Assert.Single(_db.Fresh().PriceHistory).Price);
        }

        [Fact]
        public async Task BackInStock_SamePrice_ClearsFlag_WithoutHistory()
        {
            var product = Tracked("1", 1000, inStock: false);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 1000 };

            await Job().ProcessPendingProductsAsync();

            Assert.True(Reload(product).IsInStock);
            Assert.Empty(_db.Fresh().PriceHistory);
        }

        [Fact]
        public async Task NewDescription_IsSanitizedAndSaved_WithoutPriceHistory()
        {
            var product = Tracked("1", 1000);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct
            {
                Price = 1000,
                Description = "<p style=\"color:red\">Bài viết đầy đủ</p><script>alert(1)</script>"
            };

            await Job().ProcessPendingProductsAsync();

            Assert.Equal("<p>Bài viết đầy đủ</p>", Reload(product).Description);
            Assert.Empty(_db.Fresh().PriceHistory);
        }

        [Fact]
        public async Task MissingDescription_KeepsStoredOne()
        {
            var product = Tracked("1", 1000);
            product.Description = "<p>Mô tả cũ</p>";
            _db.Context.SaveChanges();
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 1000 };

            await Job().ProcessPendingProductsAsync();

            Assert.Equal("<p>Mô tả cũ</p>", Reload(product).Description);
        }

        /// <summary>Fake platform with batch prices; single products still go through <see cref="FakePlatformScraper"/>.</summary>
        private sealed class FakeBatchScraper : IBatchPriceScraper
        {
            private readonly FakePlatformScraper _inner;
            public FakeBatchScraper(FakePlatformScraper inner) => _inner = inner;

            public Dictionary<string, BatchPriceResult> Prices { get; } = new();
            public Exception? Failure { get; set; }
            public List<BatchPriceRequest> Requests { get; } = new();

            public string Platform => _inner.Platform;
            public bool CanHandle(string productUrl) => _inner.CanHandle(productUrl);
            public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl) => _inner.TryNormalizeProductUrl(productUrl, out normalizedUrl);
            public Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default) => _inner.GetProductAsync(productUrl, cancellationToken);

            public Task<IReadOnlyDictionary<string, BatchPriceResult>> GetCurrentPricesAsync(IReadOnlyList<BatchPriceRequest> items, CancellationToken cancellationToken = default)
            {
                Requests.AddRange(items);
                if (Failure != null) throw Failure;
                return Task.FromResult<IReadOnlyDictionary<string, BatchPriceResult>>(
                    items.Where(i => Prices.ContainsKey(i.ProductUrl)).ToDictionary(i => i.ProductUrl, i => Prices[i.ProductUrl]));
            }
        }

        private PriceCrawlerWorker Job(IPlatformScraper scraper, IPlatformBlockTracker? blocks = null)
        {
            var ctx = _db.Context;
            return new PriceCrawlerWorker(new ProductRepository(ctx), new PriceHistoryRepository(ctx), new TrackedItemRepository(ctx), new EfUnitOfWork(ctx),
                new SingleScraperResolver(scraper), _notifications, NullLogger<PriceCrawlerWorker>.Instance, blockTracker: blocks);
        }

        [Fact]
        public async Task BatchPrices_UsedFirst_MissingOnesFetchedSingly_PlatformIdSaved()
        {
            var inBatch = WithGallery(Tracked("1", 1000));
            var notInBatch = WithGallery(Tracked("2", 500));
            var batch = new FakeBatchScraper(_scraper);
            batch.Prices[FakePlatformScraper.Normalized("1")] = new BatchPriceResult { Product = new ScrapedProduct { Price = 900 }, PlatformProductId = "131954" };
            _scraper.Products[FakePlatformScraper.Normalized("2")] = new ScrapedProduct { Price = 450 };

            await Job(batch).ProcessPendingProductsAsync();

            var first = Reload(inBatch);
            Assert.Equal(900m, first.LatestPrice);
            Assert.Equal("131954", first.PlatformProductId); // no lookup needed next time
            Assert.Equal(450m, Reload(notInBatch).LatestPrice);
            Assert.Equal(new[] { FakePlatformScraper.Normalized("2") }, _scraper.RequestedUrls); // only missing products are scraped one by one
            Assert.Equal(2, _db.Fresh().PriceHistory.Count());
        }

        [Fact]
        public async Task BatchPrices_SendsStoredPlatformId()
        {
            var product = WithGallery(Tracked("1", 1000));
            product.PlatformProductId = "42";
            _db.Context.SaveChanges();
            var batch = new FakeBatchScraper(_scraper);
            batch.Prices[FakePlatformScraper.Normalized("1")] = new BatchPriceResult { Product = new ScrapedProduct { Price = 1000 }, PlatformProductId = "42" };

            await Job(batch).ProcessPendingProductsAsync();

            Assert.Equal("42", Assert.Single(batch.Requests).PlatformProductId);
        }

        [Fact]
        public async Task ProductWithoutGallery_SkipsBatchOnce_GetsImagesAndHighlights()
        {
            var old = Tracked("1", 1000);
            old.ImageUrls = null; // added before the gallery feature
            _db.Context.SaveChanges();
            var batch = new FakeBatchScraper(_scraper);
            batch.Prices[FakePlatformScraper.Normalized("1")] = new BatchPriceResult { Product = new ScrapedProduct { Price = 900 } };
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct
            {
                Price = 900,
                ImageUrls = new[] { "https://cdn/1.jpg", "https://cdn/2.jpg" },
                Highlights = new[] { "Pin 8000 mAh" }
            };

            await Job(batch).ProcessPendingProductsAsync();

            var saved = Reload(old);
            Assert.Empty(batch.Requests);                                  // not via batch
            Assert.Equal(new[] { FakePlatformScraper.Normalized("1") }, _scraper.RequestedUrls);
            Assert.Equal(new[] { "https://cdn/1.jpg", "https://cdn/2.jpg" }, saved.ImageUrls);
            Assert.Equal(new[] { "Pin 8000 mAh" }, saved.Highlights);
        }

        [Fact]
        public void ApplyGallery_PageWithoutImages_FirstTime_StoresEmpty_SoBatchIsUsedNextTime()
        {
            var product = new Product { ImageUrls = null };

            PriceCrawlerWorker.ApplyGallery(product, new ScrapedProduct { Price = 1 });

            Assert.NotNull(product.ImageUrls);
            Assert.Empty(product.ImageUrls);
            Assert.Empty(product.Highlights);
        }

        [Fact]
        public void ApplyGallery_EmptyResult_KeepsExistingGallery()
        {
            var product = new Product { ImageUrls = new List<string> { "https://cdn/a.jpg" }, Highlights = new List<string> { "Cũ" } };

            PriceCrawlerWorker.ApplyGallery(product, new ScrapedProduct { Price = 1 }); // batch result: no images

            Assert.Equal(new[] { "https://cdn/a.jpg" }, product.ImageUrls);
            Assert.Equal(new[] { "Cũ" }, product.Highlights);
        }

        [Fact]
        public void ApplyGallery_NewImages_Replace()
        {
            var product = new Product { ImageUrls = new List<string> { "https://cdn/a.jpg" }, Highlights = new List<string>() };

            PriceCrawlerWorker.ApplyGallery(product, new ScrapedProduct
            {
                ImageUrls = new[] { "https://cdn/b.jpg" },
                Highlights = new[] { "Mới" }
            });

            Assert.Equal(new[] { "https://cdn/b.jpg" }, product.ImageUrls);
            Assert.Equal(new[] { "Mới" }, product.Highlights);
        }

        [Fact]
        public async Task BatchFails_FallsBackToSingleFetch()
        {
            var product = Tracked("1", 1000);
            var batch = new FakeBatchScraper(_scraper) { Failure = new HttpRequestException("API đổi") };
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 800 };

            await Job(batch).ProcessPendingProductsAsync();

            Assert.Equal(800m, Reload(product).LatestPrice);
            Assert.Null(Reload(product).PlatformProductId);
        }

        [Fact]
        public async Task BatchResultWithoutDescription_KeepsStoredDescription()
        {
            var product = Tracked("1", 1000);
            product.Description = "<p>Mô tả đầy đủ</p>";
            _db.Context.SaveChanges();
            var batch = new FakeBatchScraper(_scraper);
            batch.Prices[FakePlatformScraper.Normalized("1")] = new BatchPriceResult { Product = new ScrapedProduct { Price = 990 }, PlatformProductId = "1" };

            await Job(batch).ProcessPendingProductsAsync();

            Assert.Equal("<p>Mô tả đầy đủ</p>", Reload(product).Description);
        }

        [Fact]
        public async Task ProductAddedWithoutPrice_FirstRealPriceBecomesInitialPrice()
        {
            var product = Tracked("1", 0, inStock: false);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 4890000, IsAvailable = true };

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.Equal(4890000m, _db.Fresh().Item.Single(i => i.ProductId == product.ProductId).InitialPrice);
            Assert.Equal(4890000m, stored.LatestPrice);
            Assert.True(stored.IsInStock);
        }

        // ===== Tier schedule =====

        [Fact]
        public async Task OnlyDueProducts_AreCrawled()
        {
            var due = Tracked("1", 1000);
            var notYet = Tracked("2", 1000);
            notYet.NextCrawlAt = DateTimeOffset.UtcNow.AddHours(1);
            _db.Context.SaveChanges();
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 1000 };
            _scraper.Products[FakePlatformScraper.Normalized("2")] = new ScrapedProduct { Price = 1000 };

            await Job().ProcessPendingProductsAsync();

            Assert.Equal(new[] { FakePlatformScraper.Normalized("1") }, _scraper.RequestedUrls);
        }

        [Fact]
        public async Task NotYetDue_ButNoGallery_CrawledNow_AfterDueProducts()
        {
            var old = Tracked("1", 1000);
            old.ImageUrls = null;                                  // older product without a gallery
            old.NextCrawlAt = DateTimeOffset.UtcNow.AddHours(5);   // price not due yet
            var due = Tracked("2", 1000);                          // really due
            var notYet = Tracked("3", 1000);
            notYet.NextCrawlAt = DateTimeOffset.UtcNow.AddHours(1); // has a gallery, not due → not crawled
            _db.Context.SaveChanges();
            foreach (var id in new[] { "1", "2", "3" })
                _scraper.Products[FakePlatformScraper.Normalized(id)] = new ScrapedProduct { Price = 1000, ImageUrls = new[] { "https://cdn/x.jpg" } };

            await Job().ProcessPendingProductsAsync();

            Assert.Equal(new[] { FakePlatformScraper.Normalized("2"), FakePlatformScraper.Normalized("1") }, _scraper.RequestedUrls.OrderBy(u => u == FakePlatformScraper.Normalized("1")));
            Assert.DoesNotContain(FakePlatformScraper.Normalized("3"), _scraper.RequestedUrls);
            Assert.Equal(new[] { "https://cdn/x.jpg" }, Reload(old).ImageUrls);
        }

        [Fact]
        public async Task AfterCrawl_NextCrawlScheduledByTier()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct(FakePlatformScraper.Normalized("1"), price: 1000);
            _db.Track(user, product, targetPrice: 980); // 2% from the target → Tier 1, 60 minutes
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 1000 };
            var before = DateTimeOffset.UtcNow;

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.Equal(1, stored.CurrentTier);
            Assert.Equal(60, stored.CrawlIntervalMinutes);
            // 60 minutes ± 10% jitter (spreads crawls of products that would otherwise stay due in the same minute)
            Assert.InRange(stored.NextCrawlAt!.Value, before.AddMinutes(54).AddSeconds(-1), DateTimeOffset.UtcNow.AddMinutes(66).AddSeconds(1));
        }

        [Fact]
        public async Task AfterCrawl_FarFromEveryTarget_CheckedTwiceADay_InAQuietWindow()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct(FakePlatformScraper.Normalized("1"), price: 1000);
            _db.Track(user, product, targetPrice: 700); // 30% below the price → tier 3
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 1000 };

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.Equal(3, stored.CurrentTier);
            Assert.Equal(CrawlSchedule.FarMinutes, stored.CrawlIntervalMinutes);
            var next = CrawlSchedule.ToVietnamTime(stored.NextCrawlAt!.Value);
            Assert.True(InWindow(next, CrawlSchedule.NightWindow) || InWindow(next, CrawlSchedule.AfternoonWindow), $"next crawl at {next:HH:mm}");
            // About 12 hours later, moved into a quiet window: never sooner than 6 hours, never later than 18 hours
            Assert.InRange(next, DateTimeOffset.UtcNow.AddHours(6).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(18).AddMinutes(1));
        }

        [Fact]
        public async Task AfterCrawl_OutOfStock_AtMostEveryTwoHours_EvenWhenTheTargetIsReached()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct(FakePlatformScraper.Normalized("1"), price: 1000);
            _db.Track(user, product, targetPrice: 1200); // target reached → tier 0 (30 minutes) …
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = null }; // … but nothing to buy

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.False(stored.IsInStock);
            Assert.Equal(0, stored.CurrentTier);
            Assert.Equal(CrawlSchedule.OutOfStockMinMinutes, stored.CrawlIntervalMinutes);
        }

        private static bool InWindow(DateTimeOffset time, (int StartHour, int EndHour) window)
            => time.Hour >= window.StartHour && time.Hour < window.EndHour;

        [Theory]
        [InlineData(2, 120, true, 20, 240)]    // tier 2, price unchanged for 20 days → half as often
        [InlineData(3, 720, true, 14, 1440)]   // tier 3, exactly 14 days → once a day
        [InlineData(3, 720, true, 13, 720)]    // changed 13 days ago → normal pace
        [InlineData(0, 30, true, 60, 30)]      // target reached: never slowed down
        [InlineData(1, 60, true, 60, 60)]      // close to a target: never slowed down
        [InlineData(0, 30, false, 0, 120)]     // out of stock: nothing to buy → at most every 2 hours
        [InlineData(1, 60, false, 0, 120)]
        [InlineData(3, 720, false, 0, 720)]    // already slower than that → unchanged
        [InlineData(3, 1000, true, 30, 1440)]  // never more than a day apart
        [InlineData(4, 0, true, 60, 0)]        // nobody tracks it: not crawled
        public void Interval_Adjustments(int tier, int interval, bool inStock, int daysSinceChange, int expected)
            => Assert.Equal(expected, CrawlSchedule.AdjustInterval(tier, interval, inStock, TimeSpan.FromDays(daysSinceChange)));

        [Fact]
        public void DailyChecks_AlwaysLandInTheNextNight_WhateverTheHourOfTheLastCheck()
        {
            // Checked on Dec 6 at any hour → checked again in the night of Dec 7 (01:00–06:00): no night skipped, never twice a
            // night, never sooner than 6 hours. E.g. a product whose price became stable at an afternoon check (17:30) is checked the
            // coming night, not left waiting until the night after (~35 hours) – the old "closest window" rule did that.
            var startOfDay = new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.FromHours(7));
            for (int minutes = 0; minutes < 24 * 60; minutes += 30)
            {
                var now = startOfDay.AddMinutes(minutes);
                for (int i = 0; i < 50; i++)
                {
                    var planned = CrawlSchedule.PlanNext(now, CrawlSchedule.MaxIntervalMinutes);
                    Assert.True(InWindow(planned, CrawlSchedule.NightWindow) && planned.Day == 7, $"{now:HH:mm} → {planned:dd HH:mm}");
                    Assert.True(planned >= now.AddHours(6), $"{now:HH:mm} → {planned:dd HH:mm}");
                }
            }
        }

        [Fact]
        public void TwiceDailyChecks_AlwaysInAQuietWindow_6To18HoursApart()
        {
            var startOfDay = new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.FromHours(7));
            for (int minutes = 0; minutes < 24 * 60; minutes += 30)
            {
                var now = startOfDay.AddMinutes(minutes);
                for (int i = 0; i < 50; i++)
                {
                    var planned = CrawlSchedule.PlanNext(now, CrawlSchedule.FarMinutes);
                    Assert.True(InWindow(planned, CrawlSchedule.NightWindow) || InWindow(planned, CrawlSchedule.AfternoonWindow),
                        $"{now:HH:mm} → {planned:dd HH:mm}");
                    Assert.InRange(planned, now.AddHours(6), now.AddHours(18));
                }
            }
        }

        [Theory]
        [InlineData(3, 13)]    // checked at night → due 15:30 → the afternoon window the same day
        [InlineData(17, 1)]    // checked in the afternoon → due 05:30 → the night window
        [InlineData(12, 1)]    // due 00:30, the afternoon window ends too soon after the check → the next window: the night
        [InlineData(7, 13)]    // checked in the morning (just added) → due 19:30 → this afternoon, at least 6 hours later
        [InlineData(21, 1)]    // checked in the evening (e.g. after a sale) → due 09:30 → the night before it, not the afternoon after
        public void TwiceDailyChecks_AlternateBetweenTheNightAndAfternoonWindows(int hourNow, int expectedWindowStart)
        {
            var now = new DateTimeOffset(2026, 12, 6, hourNow, 30, 0, TimeSpan.FromHours(7));
            var window = expectedWindowStart == CrawlSchedule.NightWindow.StartHour ? CrawlSchedule.NightWindow : CrawlSchedule.AfternoonWindow;

            for (int i = 0; i < 200; i++)
            {
                var planned = CrawlSchedule.PlanNext(now, CrawlSchedule.FarMinutes);
                Assert.True(InWindow(planned, window), $"{planned:dd HH:mm}");
                Assert.True(planned >= now.AddHours(6), $"{planned:dd HH:mm}");   // at least 6 hours after the last check
                Assert.True(planned <= now.AddHours(18), $"{planned:dd HH:mm}");
            }
        }

        [Fact]
        public void ShortIntervals_KeepTheirPaceWithJitter()
        {
            var now = new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.FromHours(7));
            var planned = CrawlSchedule.PlanNext(now, 60);
            Assert.InRange(planned, now.AddMinutes(54), now.AddMinutes(66));
        }

        [Fact]
        public void Jitter_StaysWithinTenPercent_AndActuallySpreads()
        {
            var values = Enumerable.Range(0, 2000).Select(_ => CrawlSchedule.Jittered(60)).ToList();
            Assert.All(values, v => Assert.InRange(v, 54, 66));
            Assert.True(values.Max() - values.Min() > 10);   // not all the same minute
        }

        [Fact]
        public void UnchangedDescription_IsNotSanitizedAgain()
        {
            PriceCrawlerWorker.ResetDescriptionFingerprints();
            var product = new Product { ProductId = Guid.NewGuid(), Description = null };
            var scraped = new ScrapedProduct { Price = 1, Description = "<p>Mô tả</p><script>alert(1)</script>" };

            PriceCrawlerWorker.ApplyDescription(product, scraped);
            Assert.Equal("<p>Mô tả</p>", product.Description);                   // first time: sanitized and stored

            product.Description = "edited";                                       // if it were sanitized again, this would be overwritten
            PriceCrawlerWorker.ApplyDescription(product, scraped);
            Assert.Equal("edited", product.Description);                         // same raw description → skipped

            PriceCrawlerWorker.ApplyDescription(product, new ScrapedProduct { Price = 1, Description = "<p>Mô tả mới</p>" });
            Assert.Equal("<p>Mô tả mới</p>", product.Description);              // changed on the platform → updated

            PriceCrawlerWorker.ApplyDescription(product, new ScrapedProduct { Price = 1, Description = null });
            Assert.Equal("<p>Mô tả mới</p>", product.Description);              // no description in the result → keep
        }

        [Fact]
        public async Task PlatformBlocking_403Repeated_PausesPlatform_RestPostponed_NotCountedAsDelisted()
        {
            // Platform blocks every product page (403): after 3 in a row → the whole platform is paused, remaining products send no request
            var products = Enumerable.Range(1, 8).Select(i => Tracked(i.ToString(), 1000)).ToList();
            _scraper.BlockAll = true;
            var blocks = new PlatformBlockTracker();
            var before = DateTimeOffset.UtcNow;

            await Job(_scraper, blocks).ProcessPendingProductsAsync();

            // The platform's queue is sequential: it stops right after the BlocksToPause-th refusal (previously a whole group of 5 went out in parallel)
            Assert.Equal(PlatformBlockTracker.BlocksToPause, _scraper.RequestedUrls.Count);
            Assert.True(blocks.IsPaused("Fake", out var until));
            Assert.InRange(until, before.Add(PlatformBlockTracker.FirstPause).AddMinutes(-1), DateTimeOffset.UtcNow.Add(PlatformBlockTracker.FirstPause));
            foreach (var p in products.Select(Reload))
            {
                Assert.Equal(1000m, p.LatestPrice);
                Assert.Equal(0, p.NotFoundCount);  // 403 is not "gone from the platform"
                Assert.False(p.IsDelisted);
                Assert.InRange(p.NextCrawlAt!.Value, until.AddSeconds(-1), until.AddSeconds(1)); // rescheduled exactly when the pause ends
            }
        }

        [Fact]
        public async Task PlatformAlreadyPaused_NoRequests_ProductsWaitForResume()
        {
            var product = Tracked("1", 1000);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { ExternalId = "1", Price = 900 };
            var blocks = new PlatformBlockTracker();
            for (int i = 0; i < PlatformBlockTracker.BlocksToPause; i++) blocks.RecordBlocked("Fake", "403");
            Assert.True(blocks.IsPaused("Fake", out var until));

            await Job(_scraper, blocks).ProcessPendingProductsAsync();

            Assert.Empty(_scraper.RequestedUrls);
            var stored = Reload(product);
            Assert.Equal(1000m, stored.LatestPrice);
            Assert.InRange(stored.NextCrawlAt!.Value, until.AddSeconds(-1), until.AddSeconds(1));
        }

        [Fact]
        public async Task SuccessfulFetch_ClearsBlockCount()
        {
            Tracked("1", 1000);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { ExternalId = "1", Price = 1000 };
            var blocks = new PlatformBlockTracker();
            blocks.RecordBlocked("Fake", "403");

            await Job(_scraper, blocks).ProcessPendingProductsAsync();

            Assert.Null(blocks.GetStatus("Fake"));
        }

        [Fact]
        public async Task FailedFetch_RetriedAfter30Minutes_KeepsPriceAndTier()
        {
            var product = Tracked("1", 1000); // the scraper does not have this link → error
            int tierBefore = Reload(product).CurrentTier;
            var before = DateTimeOffset.UtcNow;

            await Job().ProcessPendingProductsAsync();

            var stored = Reload(product);
            Assert.Equal(1000m, stored.LatestPrice);
            Assert.Equal(tierBefore, stored.CurrentTier);
            Assert.InRange(stored.NextCrawlAt!.Value, before.AddMinutes(29), DateTimeOffset.UtcNow.AddMinutes(31));
        }

        [Fact]
        public async Task PriceDrop_Notifies_PriceRise_RearmsTheAlerts()
        {
            var dropped = Tracked("1", 1000);
            var raised = Tracked("2", 1000);
            var unchanged = Tracked("3", 1000);
            _scraper.Products[FakePlatformScraper.Normalized("1")] = new ScrapedProduct { Price = 800 };
            _scraper.Products[FakePlatformScraper.Normalized("2")] = new ScrapedProduct { Price = 1200 };
            _scraper.Products[FakePlatformScraper.Normalized("3")] = new ScrapedProduct { Price = 1000 };

            await Job().ProcessPendingProductsAsync();

            Assert.Equal(new[] { (dropped.ProductId, 800m) }, _notifications.Calls);
            Assert.Equal(new[] { (raised.ProductId, 1200m) }, _notifications.Rearms); // alerted again when it comes back down
        }

        [Theory]
        [InlineData(1000, 1000, 1, 0, 30)]      // target reached
        [InlineData(1000, 1100, 1, 0, 30)]      // already below the target
        [InlineData(1000, 960, 1, 1, 60)]       // 4% away
        [InlineData(1000, 950, 1, 1, 60)]       // exactly 5%
        [InlineData(1000, 900, 1, 2, 120)]      // 10% away
        [InlineData(1000, 850, 1, 2, 120)]      // exactly 15%
        [InlineData(1000, 840, 1, 3, 720)]      // just over 15%
        [InlineData(1000, 500, 1, 3, 720)]      // far from the target
        [InlineData(1000, 500, 21, 2, 120)]     // far but tracked by many users
        [InlineData(1000, 500, 51, 1, 60)]      // far but tracked by very many users
        [InlineData(1000, null, 1, 2, 120)]     // nobody set a target: the shown price is their only signal
        [InlineData(1000, null, 51, 1, 60)]
        [InlineData(0, 900, 1, 2, 120)]         // no price yet (added while out of stock)
        [InlineData(1000, 900, 0, 4, 0)]        // nobody tracks it any more: not crawled
        public void CalculateTier_ByGapToTarget(int price, int? target, int trackers, int expectedTier, int expectedMinutes)
        {
            Assert.Equal((expectedTier, expectedMinutes), CrawlSchedule.CalculateTier(price, target, trackers));
        }

        [Fact]
        public void EveryTier_IsCheckedAtLeastOnceADay()
        {
            // Every combination of tier, stock and stability has an interval of at most a day (the Admin page flags 2 days as "stale")
            foreach (var tier in new[] { 0, 1, 2, 3 })
            foreach (var minutes in new[] { 30, 60, 120, 720 })
            foreach (var inStock in new[] { true, false })
            foreach (var days in new[] { 0, 14, 365 })
                Assert.InRange(CrawlSchedule.AdjustInterval(tier, minutes, inStock, TimeSpan.FromDays(days)), 1, CrawlSchedule.MaxIntervalMinutes);
        }

        [Fact]
        public void HangfireFilters_PreventOverlappingRunsAndRetries()
        {
            // The job runs every minute: if the previous run is not done the next one must wait, and errors must not pile up retries.
            // The attributes must be on the interface – Hangfire reads filters from the registered type's method (IPriceCrawlerWorker).
            var method = typeof(IPriceCrawlerWorker).GetMethod(nameof(IPriceCrawlerWorker.ProcessPendingProductsAsync))!;
            Assert.NotNull(method.GetCustomAttributes(typeof(Hangfire.DisableConcurrentExecutionAttribute), false).SingleOrDefault());
            var retry = (Hangfire.AutomaticRetryAttribute)method.GetCustomAttributes(typeof(Hangfire.AutomaticRetryAttribute), false).Single();
            Assert.Equal(0, retry.Attempts);
        }
    }
}
