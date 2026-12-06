using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class EventServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakeEventScraper _scraper = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly FakeAutoEventSync _autoSync;
        private readonly EventService _service;

        /// <summary>Fake auto-event sync job: records calls, can "sync" by filling the cache.</summary>
        private sealed class FakeAutoEventSync : IAutoEventSyncService
        {
            private readonly IMemoryCache _cache;
            public FakeAutoEventSync(IMemoryCache cache) => _cache = cache;

            public List<string> SyncedPlatforms { get; } = new();
            public Dictionary<Guid, List<LiveEventProductDTO>> ProductsAfterSync { get; } = new();

            public Task SyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<bool> SyncPlatformAsync(string platform, CancellationToken cancellationToken = default)
            {
                SyncedPlatforms.Add(platform);
                foreach (var (eventId, products) in ProductsAfterSync) _cache.Set(EventService.LiveProductsCacheKey(eventId), products);
                return Task.FromResult(true);
            }
        }

        public EventServiceTests()
        {
            _autoSync = new FakeAutoEventSync(_cache);
            _service = new EventService(new EventRepository(_db.Context), _scraper, _autoSync, new EfUnitOfWork(_db.Context), _cache, NullLogger<EventService>.Instance);
        }

        public void Dispose()
        {
            _cache.Dispose();
            _db.Dispose();
        }

        [Fact]
        public async Task Preview_MergesWithDb_AndMarksExpired()
        {
            var publishedInDb = _db.AddEvent("Fonterra Chinh Hang", "https://tiki.vn/khuyen-mai/fonterra?old=1", published: true);
            var goneFromTiki = _db.AddEvent("Su Kien Cu", "https://tiki.vn/khuyen-mai/cu", published: true);
            _scraper.CurrentEvents.Add(new ScrapedEvent { ExternalId = 1, Title = "fonterra chinh hang ", Url = "https://tiki.vn/khuyen-mai/fonterra?new=2", ImageUrl = "a" });
            _scraper.CurrentEvents.Add(new ScrapedEvent { ExternalId = 2, Title = "Moi Toanh", Url = "https://tiki.vn/khuyen-mai/moi", ImageUrl = "b" });

            var preview = await _service.GetPreviewAsync();

            Assert.Equal(3, preview.Count);
            var matched = preview[0];
            Assert.Equal(publishedInDb.EventId, matched.EventId);  // matched by title (case and whitespace ignored)
            Assert.True(matched.IsPublished);
            Assert.False(matched.IsExpired);

            var brandNew = preview[1];
            Assert.Equal(Guid.Empty, brandNew.EventId);
            Assert.False(brandNew.IsPublished);

            var expired = preview[2];
            Assert.Equal(goneFromTiki.EventId, expired.EventId);
            Assert.True(expired.IsExpired);
        }

        [Fact]
        public async Task Publish_NewEvent_Created_ThenSameTitle_Republished()
        {
            var evt = new Event { Title = "Sale", EventLink = "https://tiki.vn/k/sale", ImageUrl = "x", TikiEventId = 5 };

            Assert.Equal(PublishEventResult.Created, await _service.PublishAsync(evt));
            await _service.TogglePublishAsync(evt.EventId); // unpublish
            Assert.Equal(PublishEventResult.Republished, await _service.PublishAsync(new Event { Title = "Sale", EventLink = "khac", ImageUrl = "x" }));

            var stored = Assert.Single(_db.Fresh().Event);
            Assert.True(stored.IsPublished);
        }

        [Fact]
        public async Task TogglePublish_FlipsState_OrNullWhenMissing()
        {
            var evt = _db.AddEvent("A", "https://tiki.vn/a", published: true);

            Assert.False(await _service.TogglePublishAsync(evt.EventId));
            Assert.True(await _service.TogglePublishAsync(evt.EventId));
            Assert.Null(await _service.TogglePublishAsync(Guid.NewGuid()));
        }

        [Fact]
        public async Task GetPublished_DeletesOlderThan14Days_ReturnsPublishedNewestFirst()
        {
            _db.AddEvent("Qua cu", "https://tiki.vn/old", published: true, createdAt: DateTime.UtcNow.AddDays(-15));
            var older = _db.AddEvent("Cu hon", "https://tiki.vn/b", published: true, createdAt: DateTime.UtcNow.AddDays(-3));
            var newer = _db.AddEvent("Moi hon", "https://tiki.vn/c", published: true, createdAt: DateTime.UtcNow.AddDays(-1));
            _db.AddEvent("An", "https://tiki.vn/d", published: false);

            var events = await _service.GetPublishedAsync();

            Assert.Equal(new[] { newer.EventId, older.EventId }, events.Select(e => e.EventId));
            Assert.Equal(3, _db.Fresh().Event.Count()); // the 15-day-old event was hard-deleted
        }

        [Fact]
        public async Task GetPublished_IsCached_AndDroppedWhenEventsChange()
        {
            var visible = _db.AddEvent("Dang chay", "https://tiki.vn/a", published: true, createdAt: DateTime.UtcNow.AddDays(-1));
            Assert.Single(await _service.GetPublishedAsync());

            // Written behind the service's back → not seen until the cache expires or an event changes through the service
            var hidden = _db.AddEvent("Vua an", "https://tiki.vn/b", published: false);
            _db.AddEvent("Moi them", "https://tiki.vn/c", published: true);
            Assert.Single(await _service.GetPublishedAsync());

            await _service.TogglePublishAsync(hidden.EventId);   // a change through the service invalidates the list
            Assert.Equal(3, (await _service.GetPublishedAsync()).Count);
            Assert.Contains(visible.EventId, (await _service.GetPublishedAsync()).Select(e => e.EventId));
        }

        [Fact]
        public async Task LiveProducts_ScrapesThenServesFromCache()
        {
            var evt = _db.AddEvent("A", "https://tiki.vn/a");
            _scraper.ProductsByEventUrl["https://tiki.vn/a"] = new() { new ScrapedProduct { ExternalId = "1", Name = "Sữa", Price = 90000 } };

            var first = await _service.GetLiveProductsAsync(evt.EventId);
            var second = await _service.GetLiveProductsAsync(evt.EventId);

            Assert.Equal(LiveProductsStatus.Ok, first.Status);
            Assert.Equal("Sữa", Assert.Single(first.Products).ProductName);
            Assert.Same(first.Products, second.Products);
            Assert.Equal(1, _scraper.ProductCalls); // 2nd call served from the cache
        }

        [Fact]
        public async Task LiveProducts_NotFound_And_NoProducts()
        {
            var evt = _db.AddEvent("A", "https://tiki.vn/het-han");

            Assert.Equal(LiveProductsStatus.EventNotFound, (await _service.GetLiveProductsAsync(Guid.NewGuid())).Status);
            Assert.Equal(LiveProductsStatus.NoProducts, (await _service.GetLiveProductsAsync(evt.EventId)).Status);
            Assert.False(_cache.TryGetValue(EventService.LiveProductsCacheKey(evt.EventId), out _)); // an empty list is not cached
        }

        [Fact]
        public async Task LiveProducts_EmptyResult_RememberedTenMinutes_NoRescrape()
        {
            // Coupon page / sale not open yet: next time "no products" is returned right away, no re-scrape on every visit
            var evt = _db.AddEvent("TikiVIP", "https://tiki.vn/khuyen-mai/tikivip");

            Assert.Equal(LiveProductsStatus.NoProducts, (await _service.GetLiveProductsAsync(evt.EventId)).Status);
            Assert.Equal(LiveProductsStatus.NoProducts, (await _service.GetLiveProductsAsync(evt.EventId)).Status);

            Assert.Equal(1, _scraper.ProductCalls);
            Assert.True(_cache.TryGetValue(EventService.EmptyLiveProductsCacheKey(evt.EventId), out _));
        }

        [Fact]
        public async Task LiveProducts_SlowScrape_ReturnsStillLoading_ThenCachedForNextVisit()
        {
            var evt = _db.AddEvent("Mom Club", "https://tiki.vn/khuyen-mai/mom");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/mom"] = new() { new ScrapedProduct { ExternalId = "1", Name = "Tã", Price = 300000 } };
            var gate = new TaskCompletionSource();
            _scraper.Gate = gate.Task;
            var impatient = new EventService(new EventRepository(_db.Context), _scraper, _autoSync, new EfUnitOfWork(_db.Context), _cache, NullLogger<EventService>.Instance)
            {
                UserWaitLimit = TimeSpan.FromMilliseconds(100)
            };

            var first = await impatient.GetLiveProductsAsync(evt.EventId);
            Assert.Equal(LiveProductsStatus.StillLoading, first.Status);

            gate.SetResult(); // the page finishes scraping in the background
            await WaitUntilAsync(() => _cache.TryGetValue(EventService.LiveProductsCacheKey(evt.EventId), out _));

            var second = await impatient.GetLiveProductsAsync(evt.EventId);
            Assert.Equal(LiveProductsStatus.Ok, second.Status);
            Assert.Equal(1, _scraper.ProductCalls); // the background scrape is reused, no extra scrape
        }

        [Fact]
        public async Task LiveProducts_ParallelVisitors_ShareOneScrape()
        {
            var evt = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/sale"] = new() { new ScrapedProduct { ExternalId = "1", Price = 1000 } };
            var gate = new TaskCompletionSource();
            _scraper.Gate = gate.Task;

            var a = _service.GetLiveProductsAsync(evt.EventId);
            var b = _service.GetLiveProductsAsync(evt.EventId);
            gate.SetResult();

            Assert.All(await Task.WhenAll(a, b), r => Assert.Equal(LiveProductsStatus.Ok, r.Status));
            Assert.Equal(1, _scraper.ProductCalls);
        }

        [Fact]
        public async Task Guest_CacheMiss_StillLoading_NeverScrapesOrSyncs()
        {
            // Anonymous visitors: anyone can call it → must not trigger scraping, wait for the job to fill the cache
            var tiki = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            var cps = _db.AddEvent("Flash sale", "https://cellphones.com.vn/#flash", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddHours(1));
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/sale"] = new() { new ScrapedProduct { ExternalId = "1", Price = 1000 } };

            Assert.Equal(LiveProductsStatus.StillLoading, (await _service.GetLiveProductsAsync(tiki.EventId, allowScrape: false)).Status);
            Assert.Equal(LiveProductsStatus.StillLoading, (await _service.GetLiveProductsAsync(cps.EventId, allowScrape: false)).Status);
            Assert.Equal(LiveProductsStatus.EventNotFound, (await _service.GetLiveProductsAsync(Guid.NewGuid(), allowScrape: false)).Status);

            Assert.Equal(0, _scraper.ProductCalls);
            Assert.Empty(_autoSync.SyncedPlatforms);
        }

        [Fact]
        public async Task Guest_ReadsCachedProducts_AndKnownEmpty()
        {
            var cached = _db.AddEvent("Co hang", "https://tiki.vn/khuyen-mai/co");
            var empty = _db.AddEvent("Rong", "https://tiki.vn/khuyen-mai/rong");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/co"] = new() { new ScrapedProduct { ExternalId = "1", Name = "Sữa", Price = 1000 } };
            await _service.GetLiveProductsAsync(cached.EventId); // a signed-in user opens it first → cached
            await _service.GetLiveProductsAsync(empty.EventId);  // scraped empty → remembered for 10 minutes

            var guestCached = await _service.GetLiveProductsAsync(cached.EventId, allowScrape: false);
            Assert.Equal(LiveProductsStatus.Ok, guestCached.Status);
            Assert.Equal("Sữa", Assert.Single(guestCached.Products).ProductName);
            Assert.Equal(LiveProductsStatus.NoProducts, (await _service.GetLiveProductsAsync(empty.EventId, allowScrape: false)).Status);
            Assert.Equal(2, _scraper.ProductCalls); // the visitor triggers no extra scrape
        }

        [Fact]
        public async Task RefreshCache_ProductsAppearLater_ClearsEmptyMark()
        {
            // Event not on sale yet (e.g. "product links available on 11.11") → the 30-minute job scrapes again; products show up as soon as they exist
            var evt = _db.AddEvent("11.11", "https://tiki.vn/khuyen-mai/1111");
            await _service.GetLiveProductsAsync(evt.EventId); // empty → flagged

            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/1111"] = new() { new ScrapedProduct { ExternalId = "9", Price = 11000 } };
            await _service.RefreshAllLiveProductsCacheAsync();

            Assert.False(_cache.TryGetValue(EventService.EmptyLiveProductsCacheKey(evt.EventId), out _));
            Assert.Equal(LiveProductsStatus.Ok, (await _service.GetLiveProductsAsync(evt.EventId)).Status);
        }

        [Fact]
        public async Task Admin_CheckCount_And_ListShowsCachedCount()
        {
            var withProducts = _db.AddEvent("Co hang", "https://tiki.vn/khuyen-mai/co");
            var empty = _db.AddEvent("Coupon", "https://tiki.vn/khuyen-mai/coupon");
            var neverScraped = _db.AddEvent("Chua cao", "https://tiki.vn/khuyen-mai/chua");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/co"] = new() { new ScrapedProduct { ExternalId = "1" }, new ScrapedProduct { ExternalId = "2" } };

            Assert.Equal(2, await _service.CheckLiveProductCountAsync(withProducts.EventId));
            Assert.Equal(0, await _service.CheckLiveProductCountAsync(empty.EventId));
            Assert.Null(await _service.CheckLiveProductCountAsync(Guid.NewGuid()));

            var list = await _service.GetAllForAdminAsync();
            Assert.Equal(2, list.Single(e => e.EventId == withProducts.EventId).LiveProductCount);
            Assert.Equal(0, list.Single(e => e.EventId == empty.EventId).LiveProductCount);
            Assert.Null(list.Single(e => e.EventId == neverScraped.EventId).LiveProductCount);
        }

        [Fact]
        public async Task Publish_ExistingEvent_ReportsItsId()
        {
            var existing = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale", published: false);
            var request = new Event { Title = "Sale", EventLink = "https://tiki.vn/khuyen-mai/sale?x=1", ImageUrl = "x" };

            Assert.Equal(PublishEventResult.Republished, await _service.PublishAsync(request));
            Assert.Equal(existing.EventId, request.EventId); // the controller uses this ID to check the product count
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
            Assert.True(condition());
        }

        [Fact]
        public async Task RefreshCache_OneEventFails_OthersStillCached_UnpublishedSkipped()
        {
            var ok = _db.AddEvent("OK", "https://tiki.vn/ok");
            var broken = _db.AddEvent("Loi", "https://tiki.vn/loi");
            var hidden = _db.AddEvent("An", "https://tiki.vn/an", published: false);
            _scraper.ProductsByEventUrl["https://tiki.vn/ok"] = new() { new ScrapedProduct { ExternalId = "1", Price = 1 } };
            _scraper.ProductsByEventUrl["https://tiki.vn/an"] = new() { new ScrapedProduct { ExternalId = "2", Price = 2 } };
            _scraper.FailingUrls.Add("https://tiki.vn/loi");

            await _service.RefreshAllLiveProductsCacheAsync();

            Assert.True(_cache.TryGetValue(EventService.LiveProductsCacheKey(ok.EventId), out List<LiveEventProductDTO>? cached));
            Assert.Single(cached!);
            Assert.False(_cache.TryGetValue(EventService.LiveProductsCacheKey(broken.EventId), out _));
            Assert.False(_cache.TryGetValue(EventService.LiveProductsCacheKey(hidden.EventId), out _));
        }

        [Fact]
        public async Task AdminFeatures_IgnoreAutoPublishedEvents()
        {
            var cps = _db.AddEvent("Flash sale", "https://cellphones.com.vn/#flash", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddHours(1));
            var tiki = _db.AddEvent("Tiki sale", "https://tiki.vn/k/sale");

            var preview = await _service.GetPreviewAsync();          // Tiki returns no events
            var adminList = await _service.GetAllForAdminAsync();

            Assert.Equal(tiki.EventId, Assert.Single(preview).EventId); // CellphoneS is not treated as "expired on Tiki"
            Assert.Equal(tiki.EventId, Assert.Single(adminList).EventId);
            Assert.Null(await _service.TogglePublishAsync(cps.EventId));
            Assert.False(await _service.DeleteAsync(cps.EventId));
            Assert.Equal(2, _db.Fresh().Event.Count());
        }

        [Fact]
        public async Task Publish_AlwaysAdminPlatform()
        {
            await _service.PublishAsync(new Event { Title = "Sale", EventLink = "https://tiki.vn/k/sale", ImageUrl = "x", Platform = "CellphoneS" });

            Assert.Equal("Tiki", Assert.Single(_db.Fresh().Event).Platform);
        }

        [Fact]
        public async Task GetPublished_HidesExpired_KeepsOldAutoEvents()
        {
            var running = _db.AddEvent("Dang chay", "https://cellphones.com.vn/#a", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddMinutes(30));
            _db.AddEvent("Het gio", "https://cellphones.com.vn/#b", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddMinutes(-1));
            // An auto-published event created long ago but still extended → not deleted by the Admin "14 days" rule
            var longRunning = _db.AddEvent("Deal soc", "https://cellphones.com.vn/#c", platform: "CellphoneS",
                createdAt: DateTime.UtcNow.AddDays(-20), endsAt: DateTimeOffset.UtcNow.AddHours(5));

            var events = await _service.GetPublishedAsync();

            Assert.Equal(new[] { running.EventId, longRunning.EventId }, events.Select(e => e.EventId));
            Assert.Equal(3, _db.Fresh().Event.Count()); // expired events are only hidden – the sync job deletes them
        }

        [Fact]
        public async Task LiveProducts_AutoEvent_CacheMiss_SyncsPlatform_NotTikiScraper()
        {
            var evt = _db.AddEvent("Flash", "https://cellphones.com.vn/#flash", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddHours(1));
            var missing = _db.AddEvent("Khac", "https://cellphones.com.vn/#khac", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddHours(1));
            _autoSync.ProductsAfterSync[evt.EventId] = new() { new LiveEventProductDTO { ProductName = "Laptop" } };

            var ok = await _service.GetLiveProductsAsync(evt.EventId);
            var none = await _service.GetLiveProductsAsync(missing.EventId);

            Assert.Equal("Laptop", Assert.Single(ok.Products).ProductName);
            Assert.Equal(LiveProductsStatus.NoProducts, none.Status);
            Assert.All(_autoSync.SyncedPlatforms, p => Assert.Equal("CellphoneS", p));
            Assert.Equal(0, _scraper.ProductCalls);
        }

        [Fact]
        public async Task RefreshCache_SkipsAutoEvents()
        {
            _db.AddEvent("Flash", "https://cellphones.com.vn/#flash", platform: "CellphoneS", endsAt: DateTimeOffset.UtcNow.AddHours(1));

            await _service.RefreshAllLiveProductsCacheAsync();

            Assert.Equal(0, _scraper.ProductCalls);
        }

        [Fact]
        public async Task Delete_RemovesEvent_OrFalseWhenMissing()
        {
            var evt = _db.AddEvent("A", "https://tiki.vn/a");

            Assert.True(await _service.DeleteAsync(evt.EventId));
            Assert.False(await _service.DeleteAsync(evt.EventId));
            Assert.Empty(_db.Fresh().Event);
        }
    }
}
