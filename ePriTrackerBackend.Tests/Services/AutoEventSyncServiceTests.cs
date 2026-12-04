using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class AutoEventSyncServiceTests : IDisposable
    {
        // Real "now" (rounded to seconds): MemoryCache expires by the real clock – a fixed point in the past would expire the cache immediately
        private static readonly DateTimeOffset Now = TruncateToSecond(DateTimeOffset.UtcNow);

        private static DateTimeOffset TruncateToSecond(DateTimeOffset t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

        private readonly TestDb _db = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly FakeSource _source = new();
        private readonly FixedTime _time = new(Now);

        private sealed class FixedTime : TimeProvider
        {
            public DateTimeOffset UtcNow { get; set; }
            public FixedTime(DateTimeOffset now) => UtcNow = now;
            public override DateTimeOffset GetUtcNow() => UtcNow;
        }

        private sealed class FakeSource : IAutoEventSource
        {
            public string Platform => "CellphoneS";
            public List<ScrapedEvent> Events { get; set; } = new();
            public Exception? Failure { get; set; }

            public Task<IReadOnlyList<ScrapedEvent>> GetLiveEventsAsync(CancellationToken cancellationToken = default)
                => Failure != null ? Task.FromException<IReadOnlyList<ScrapedEvent>>(Failure) : Task.FromResult<IReadOnlyList<ScrapedEvent>>(Events);
        }

        public void Dispose()
        {
            _cache.Dispose();
            _db.Dispose();
        }

        private AutoEventSyncService Service()
            => new(new[] { _source }, new EventRepository(_db.Context), new EfUnitOfWork(_db.Context), _cache,
                NullLogger<AutoEventSyncService>.Instance, _time);

        private static List<ScrapedProduct> Products(int count, decimal price = 1000, decimal? original = 2000)
            => Enumerable.Range(1, count).Select(i => new ScrapedProduct
            {
                ExternalId = $"sp{i}", Name = $"Sản phẩm {i}", Price = price, OriginalPrice = original,
                ImageUrl = $"https://cdn/{i}.png", Url = $"https://cellphones.com.vn/sp{i}.html"
            }).ToList();

        private static ScrapedEvent Flash(DateTimeOffset? endsAt = null, int products = 5) => new()
        {
            Title = "FLASHSALE TỰU TRƯỜNG (20-22h 21/10)",
            Url = "https://cellphones.com.vn/#flashsale-tuu-truong-20261021-20",
            EndsAt = endsAt ?? Now.AddHours(2),
            Products = Products(products)
        };

        private static ScrapedEvent Deal() => new()
        {
            Title = "DEAL SỐC MỖI NGÀY",
            Url = "https://cellphones.com.vn/#deal-soc-moi-ngay",
            Products = Products(6)
        };

        [Fact]
        public async Task NewEvents_PublishedImmediately_WithProductsCachedUntilEnd()
        {
            _source.Events = new() { Flash(), Deal() };

            Assert.True(await Service().SyncPlatformAsync("CellphoneS"));

            var events = _db.Fresh().Event.OrderBy(e => e.Title).ToList();
            Assert.Equal(2, events.Count);
            Assert.All(events, e => { Assert.True(e.IsPublished); Assert.Equal("CellphoneS", e.Platform); });

            var deal = events[0];
            Assert.Equal(Now + AutoEventSyncService.RollingLifetime, deal.EndsAt); // no end time → rolling deadline
            Assert.False(deal.EndsAtIsExact);
            var flash = events[1];
            Assert.Equal(Now.AddHours(2), flash.EndsAt);
            Assert.True(flash.EndsAtIsExact);
            Assert.Equal("https://cdn/1.png", flash.ImageUrl); // event image = first product image
            Assert.Equal(new[] { "https://cdn/1.png", "https://cdn/2.png", "https://cdn/3.png", "https://cdn/4.png" }, flash.PreviewImageUrls); // 5 products → 4 taken

            Assert.True(_cache.TryGetValue(EventService.LiveProductsCacheKey(flash.EventId), out List<LiveEventProductDTO>? cached));
            Assert.Equal(5, cached!.Count);
            Assert.Equal(2000m, cached[0].InitialPrice);
            Assert.Equal(1000m, cached[0].LatestPrice);
        }

        [Fact]
        public async Task EventWithOwnBanner_ShowsBanner_NoProductGrid()
        {
            // GearVN: each promotion has its own 16:9 banner → no product image grid
            var withBanner = Flash();
            _source.Events = new() { new ScrapedEvent { Title = withBanner.Title, Url = withBanner.Url, EndsAt = withBanner.EndsAt, Products = withBanner.Products,
                                                        ImageUrl = "https://cdn.gearvn.com/banner.jpg", ImageIsBanner = true } };

            await Service().SyncPlatformAsync("CellphoneS");

            var evt = Assert.Single(_db.Fresh().Event);
            Assert.Equal("https://cdn.gearvn.com/banner.jpg", evt.ImageUrl);
            Assert.Null(evt.PreviewImageUrls);
        }

        [Fact]
        public async Task SecondSync_UpdatesSameRow_ExtendsRollingDeadline()
        {
            _source.Events = new() { Deal() };
            await Service().SyncPlatformAsync("CellphoneS");
            var firstId = _db.Fresh().Event.Single().EventId;

            _time.UtcNow = Now.AddMinutes(15);
            await Service().SyncPlatformAsync("CellphoneS");

            var stored = _db.Fresh().Event.Single();
            Assert.Equal(firstId, stored.EventId); // no duplicate is created → links users have open still work
            Assert.Equal(Now.AddMinutes(15) + AutoEventSyncService.RollingLifetime, stored.EndsAt);
        }

        [Fact]
        public async Task EventGoneFromSite_OrExpired_IsDeleted_AndUncached()
        {
            _source.Events = new() { Flash(), Deal() };
            await Service().SyncPlatformAsync("CellphoneS");
            var flashId = _db.Fresh().Event.Single(e => e.Title.StartsWith("FLASH")).EventId;

            // 22h: the flash sale slot ends – the home page only has the daily deals
            _time.UtcNow = Now.AddHours(2);
            _source.Events = new() { Deal() };
            await Service().SyncPlatformAsync("CellphoneS");

            Assert.Equal("DEAL SỐC MỖI NGÀY", _db.Fresh().Event.Single().Title);
            Assert.False(_cache.TryGetValue(EventService.LiveProductsCacheKey(flashId), out _));
        }

        [Fact]
        public async Task RollingEventMissingFromOneRead_KeptUntilItExpires()
        {
            // The deal source is read less often (home page every 2 hours) – missing one run does not mean it ended
            _source.Events = new() { Deal() };
            await Service().SyncPlatformAsync("CellphoneS");

            _time.UtcNow = Now.AddMinutes(15);
            _source.Events = new() { Flash() };
            await Service().SyncPlatformAsync("CellphoneS");
            Assert.Contains(_db.Fresh().Event, e => e.Title == "DEAL SỐC MỖI NGÀY");

            _time.UtcNow = Now + AutoEventSyncService.RollingLifetime;
            await Service().SyncPlatformAsync("CellphoneS");
            Assert.DoesNotContain(_db.Fresh().Event, e => e.Title == "DEAL SỐC MỖI NGÀY");
        }

        [Fact]
        public async Task SourceFails_KeepsEverything()
        {
            _source.Events = new() { Flash(), Deal() };
            await Service().SyncPlatformAsync("CellphoneS");

            _source.Failure = new TimeoutException("Playwright timeout");
            Assert.False(await Service().SyncPlatformAsync("CellphoneS"));

            Assert.Equal(2, _db.Fresh().Event.Count());
        }

        [Fact]
        public async Task SuspiciousEvent_NotPublished_ButExistingOneKept()
        {
            _source.Events = new() { Deal() };
            await Service().SyncPlatformAsync("CellphoneS");

            // Next run reads the block but only 2 valid products (page loaded partially?) → keep the old version
            var broken = Deal();
            _source.Events = new() { new ScrapedEvent { Title = broken.Title, Url = broken.Url, Products = Products(2) } };
            await Service().SyncPlatformAsync("CellphoneS");

            Assert.Single(_db.Fresh().Event);
        }

        [Fact]
        public async Task InvalidProducts_AreDropped_TooFewMeansNotPublished()
        {
            var products = Products(3);
            products.Add(new ScrapedProduct { Name = "Giá 0", Price = 0, Url = "https://cellphones.com.vn/a.html" });
            products.Add(new ScrapedProduct { Name = "Gốc thấp hơn giá bán", Price = 5000, OriginalPrice = 100, Url = "https://cellphones.com.vn/b.html" });
            products.Add(new ScrapedProduct { Name = "Không link", Price = 5000 });
            _source.Events = new() { new ScrapedEvent { Title = "DEAL", Url = "https://cellphones.com.vn/#deal", Products = products } };

            await Service().SyncPlatformAsync("CellphoneS");

            Assert.Empty(_db.Fresh().Event);
        }

        [Fact]
        public async Task OtherPlatforms_AreUntouched()
        {
            var tiki = _db.AddEvent("Tiki sale", "https://tiki.vn/k/sale");
            _source.Events = new() { Deal() };

            await Service().SyncAllAsync();

            Assert.Contains(_db.Fresh().Event, e => e.EventId == tiki.EventId);
            Assert.False(await Service().SyncPlatformAsync("Tiki")); // Tiki has no auto source
        }
    }
}
