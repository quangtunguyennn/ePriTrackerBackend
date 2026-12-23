using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>
    /// Flash sales are shorter than any polling interval: a tracked product listed on a live sale page below its stored price
    /// is checked in the price job's next run.
    /// </summary>
    public class SaleCrawlTriggerTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakePlatformScraper _scraper = new();
        private readonly MemoryCache _memory = new(new MemoryCacheOptions()); // shared like the app's IMemoryCache singleton
        private static readonly Guid Sale = Guid.NewGuid();

        public void Dispose()
        {
            _memory.Dispose();
            _db.Dispose();
        }

        private SaleCrawlTrigger Trigger()
            => new(new ProductRepository(_db.Context), new SingleScraperResolver(_scraper), _memory, NullLogger<SaleCrawlTrigger>.Instance);

        private static SaleListing L(string url, decimal price, Guid? sale = null, DateTimeOffset? endsAt = null)
            => new(sale ?? Sale, endsAt ?? DateTimeOffset.UtcNow.AddHours(2), url, price);

        /// <summary>The price job checked it and found its usual price (the product page does not show the sale price).</summary>
        private void CheckedWithoutChange(Product product, int minutesAgo = 20)
        {
            var stored = _db.Context.Product.Single(p => p.ProductId == product.ProductId);
            stored.LastCheckedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo);
            stored.NextCrawlAt = DateTimeOffset.UtcNow.AddHours(12);
            _db.Context.SaveChanges();
        }

        /// <summary>Tracked product checked an hour ago, next check in 10 hours (tier 3).</summary>
        private Product Scheduled(string id, decimal price, int trackers = 1)
        {
            var product = _db.AddProduct(FakePlatformScraper.Normalized(id), price: price);
            product.ActiveTrackersCount = trackers;
            product.LastCheckedAt = DateTimeOffset.UtcNow.AddHours(-1);
            product.NextCrawlAt = DateTimeOffset.UtcNow.AddHours(10);
            _db.Context.SaveChanges();
            return product;
        }

        private DateTimeOffset? NextCrawl(Product p) => _db.Fresh().Product.Single(x => x.ProductId == p.ProductId).NextCrawlAt;

        private static bool DueNow(DateTimeOffset? next) => next <= DateTimeOffset.UtcNow;

        [Fact]
        public async Task ListedBelowStoredPrice_CheckedInTheNextRun()
        {
            var onSale = Scheduled("1", price: 1000);
            var samePrice = Scheduled("2", price: 1000);
            var notListed = Scheduled("3", price: 1000);

            int count = await Trigger().CheckListedProductsAsync(new[]
            {
                L("https://fake.vn/flash-sale-p1.html?utm=x", 800m), // other spelling of the same link
                L(FakePlatformScraper.Normalized("2"), 1000m),        // listed, but not cheaper than what we know
            });

            Assert.Equal(1, count);
            Assert.True(DueNow(NextCrawl(onSale)));
            Assert.False(DueNow(NextCrawl(samePrice)));
            Assert.False(DueNow(NextCrawl(notListed)));
        }

        [Fact]
        public async Task FastSale_PriceDropsAgainAtTheNextSync_CheckedRightAway()
        {
            // Sync at 12:00 lists 800 → checked at 12:01. Sync at 12:15 lists 700 → checked again now, not at 12:30
            // (a sale whose price keeps falling is followed every sync)
            var product = Scheduled("1", price: 1000);
            await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m) });
            CheckedWithoutChange(product, minutesAgo: 14);

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 700m) }));
            Assert.True(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task CheckedJustBeforeTheSaleStarted_CheckedAgainRightAway()
        {
            // Its regular check ran at 19:58, the flash sale slot opened at 20:00, the sync at 20:03 lists it at 800:
            // checked now, not one sync (15 minutes) later
            var product = Scheduled("1", price: 1000);
            product.LastCheckedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            _db.Context.SaveChanges();

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m) }));
            Assert.True(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task SameSale_ProductPageWithoutTheSalePrice_CheckedOnce_NotOnEverySync()
        {
            // App-only / member price: the sale page shows 800, the product page keeps showing 1,000
            var product = Scheduled("1", price: 1000);
            var listing = new[] { L(FakePlatformScraper.Normalized("1"), 800m) };

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(listing));
            CheckedWithoutChange(product);

            // The next event syncs (every 15 minutes) list it again: no request every 15 minutes for the whole sale
            Assert.Equal(0, await Trigger().CheckListedProductsAsync(listing));
            Assert.False(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task SameSale_LowerPrice_CheckedAgain()
        {
            var product = Scheduled("1", price: 1000);
            await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m) });
            CheckedWithoutChange(product);

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 750m) }));
            Assert.True(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task NextSale_SamePrice_CheckedAgain()
        {
            // e.g. the next flash sale slot – another chance that the product page shows the price
            var product = Scheduled("1", price: 1000);
            await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m) });
            CheckedWithoutChange(product);

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m, sale: Guid.NewGuid()) }));
            Assert.True(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task UntrackedRemovedOrUnknownProducts_Ignored()
        {
            var untracked = Scheduled("1", price: 1000, trackers: 0);
            var removed = Scheduled("2", price: 1000);
            removed.IsDelisted = true;
            _db.Context.SaveChanges();

            int count = await Trigger().CheckListedProductsAsync(new[]
            {
                L(FakePlatformScraper.Normalized("1"), 500m),
                L(FakePlatformScraper.Normalized("2"), 500m),
                L("https://other.vn/x-p9.html", 500m),   // platform not supported
                L(FakePlatformScraper.Normalized("4"), 500m), // nobody tracks it (not in the database)
                L("", 500m),
            });

            Assert.Equal(0, count);
            Assert.False(DueNow(NextCrawl(untracked)));
            Assert.False(DueNow(NextCrawl(removed)));
        }

        [Fact]
        public async Task AlreadyDue_NotCountedTwice()
        {
            var product = Scheduled("1", price: 1000);
            product.NextCrawlAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            _db.Context.SaveChanges();

            Assert.Equal(0, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 800m) }));
        }

        [Fact]
        public async Task SameProductInSeveralSales_LowestPriceCounts()
        {
            var product = Scheduled("1", price: 1000);

            int count = await Trigger().CheckListedProductsAsync(new[]
            {
                L(FakePlatformScraper.Normalized("1"), 1200m),
                L(FakePlatformScraper.Normalized("1"), 950m, sale: Guid.NewGuid()),
            });

            Assert.Equal(1, count);
            Assert.True(DueNow(NextCrawl(product)));
        }

        [Fact]
        public async Task ProductWithoutAPriceYet_CheckedWhenListed()
        {
            var product = Scheduled("1", price: 0); // added while out of stock

            Assert.Equal(1, await Trigger().CheckListedProductsAsync(new[] { L(FakePlatformScraper.Normalized("1"), 900m) }));
            Assert.True(DueNow(NextCrawl(product)));
        }

        // ===== Wired into the event jobs =====

        private sealed class FakeSource : IAutoEventSource
        {
            public string Platform => "CellphoneS";
            public List<ScrapedEvent> Events { get; } = new();
            public Task<IReadOnlyList<ScrapedEvent>> GetLiveEventsAsync(CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<ScrapedEvent>>(Events);
        }

        private sealed class NoopAutoEventSync : IAutoEventLazySync
        {
            public Task<bool> EnsureSyncedAsync(string platform) => Task.FromResult(true);
        }

        private sealed class FailingTrigger : ISaleCrawlTrigger
        {
            public Task<int> CheckListedProductsAsync(IEnumerable<SaleListing> listings, CancellationToken cancellationToken = default)
                => throw new InvalidOperationException("database unavailable");
        }

        private static ScrapedEvent FlashSaleWith(params (string Id, decimal Price)[] products) => new()
        {
            Title = "FLASH SALE 12H",
            Url = "https://cellphones.com.vn/#flash-12h",
            EndsAt = DateTimeOffset.UtcNow.AddHours(1),
            Products = products.Select(p => new ScrapedProduct
            {
                ExternalId = p.Id, Name = $"Sản phẩm {p.Id}", Price = p.Price, OriginalPrice = 2000,
                ImageUrl = $"https://cdn/{p.Id}.png", Url = $"https://fake.vn/sale-p{p.Id}.html"
            }).ToList()
        };

        [Fact]
        public async Task AutoEventSync_TrackedProductInAFlashSale_CheckedInTheNextRun()
        {
            var tracked = Scheduled("1", price: 1000);
            var source = new FakeSource();
            source.Events.Add(FlashSaleWith(("1", 800), ("2", 500), ("3", 500), ("4", 500)));
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var sync = new AutoEventSyncService(new[] { source }, new EventRepository(_db.Context), new EfUnitOfWork(_db.Context), cache,
                NullLogger<AutoEventSyncService>.Instance, saleTrigger: Trigger());

            Assert.True(await sync.SyncPlatformAsync("CellphoneS"));

            Assert.True(DueNow(NextCrawl(tracked)));
            Assert.Single(_db.Fresh().Event);
        }

        [Fact]
        public async Task AutoEventSync_FailedSaleCheck_DoesNotBreakTheSync()
        {
            var source = new FakeSource();
            source.Events.Add(FlashSaleWith(("1", 800), ("2", 500), ("3", 500), ("4", 500)));
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var sync = new AutoEventSyncService(new[] { source }, new EventRepository(_db.Context), new EfUnitOfWork(_db.Context), cache,
                NullLogger<AutoEventSyncService>.Instance, saleTrigger: new FailingTrigger());

            Assert.True(await sync.SyncPlatformAsync("CellphoneS"));
            Assert.Single(_db.Fresh().Event);
        }

        [Fact]
        public async Task TikiEventRefresh_TrackedProductOnSale_CheckedInTheNextRun()
        {
            var tracked = Scheduled("7", price: 1000);
            var evt = _db.AddEvent("Tiki sale", "https://tiki.vn/khuyen-mai/sale");
            var scraper = new FakeEventScraper();
            scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/sale"] = new()
            {
                new ScrapedProduct { ExternalId = "7", Price = 850, Url = "https://fake.vn/deal-p7.html" }
            };
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var service = new EventService(new EventRepository(_db.Context), scraper, new NoopAutoEventSync(), new EfUnitOfWork(_db.Context), cache,
                NullLogger<EventService>.Instance, Trigger());

            await service.RefreshAllLiveProductsCacheAsync();

            Assert.True(DueNow(NextCrawl(tracked)));
        }
    }
}
