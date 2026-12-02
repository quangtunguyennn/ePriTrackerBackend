using System.Reflection;
using System.Security.Claims;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests
{
    /// <summary>Khách chưa đăng nhập xem được sự kiện (chỉ đọc cache); theo dõi và các API Admin vẫn cần đăng nhập.</summary>
    public class EventControllerAccessTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakeEventScraper _scraper = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());

        private sealed class NoopAutoEventSync : IAutoEventSyncService
        {
            public Task SyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<bool> SyncPlatformAsync(string platform, CancellationToken cancellationToken = default) => Task.FromResult(true);
        }

        public void Dispose()
        {
            _cache.Dispose();
            _db.Dispose();
        }

        private EventController Controller(bool signedIn)
        {
            var service = new EventService(new EventRepository(_db.Context), _scraper, new NoopAutoEventSync(), new EfUnitOfWork(_db.Context), _cache, NullLogger<EventService>.Instance);
            var identity = signedIn
                ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "User") }, "Test")
                : new ClaimsIdentity(); // không có kiểu xác thực = chưa đăng nhập
            return new EventController(service, tracking: null)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } }
            };
        }

        private static MethodInfo Action(string name) => typeof(EventController).GetMethod(name)!;

        [Theory]
        [InlineData(nameof(EventController.GetPublishedEvents))]
        [InlineData(nameof(EventController.GetPublishedEventsPaged))]
        [InlineData(nameof(EventController.GetPublishedEvent))]
        [InlineData(nameof(EventController.GetLiveEventProducts))]
        [InlineData(nameof(EventController.GetLiveEventProductsPaged))]
        public void ViewingEvents_IsOpenToGuests(string action)
        {
            Assert.NotNull(Action(action).GetCustomAttribute<AllowAnonymousAttribute>());
        }

        [Fact]
        public void TrackDeal_And_AdminActions_StillRequireSignIn()
        {
            Assert.Equal("User", Action(nameof(EventController.TrackDeal)).GetCustomAttribute<AuthorizeAttribute>()?.Roles);

            var others = typeof(EventController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.Name is not (
                    nameof(EventController.GetPublishedEvents)
                    or nameof(EventController.GetPublishedEventsPaged)
                    or nameof(EventController.GetPublishedEvent)
                    or nameof(EventController.GetLiveEventProducts)
                    or nameof(EventController.GetLiveEventProductsPaged)
                    or nameof(EventController.TrackDeal)));
            Assert.All(others, m =>
            {
                Assert.Null(m.GetCustomAttribute<AllowAnonymousAttribute>());
                Assert.Equal("Admin", m.GetCustomAttribute<AuthorizeAttribute>()?.Roles);
            });
        }

        [Fact]
        public async Task Guest_CacheMiss_Gets503_WithoutScraping()
        {
            var evt = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/sale"] = new() { new ScrapedProduct { ExternalId = "1", Price = 1000 } };

            var result = Assert.IsType<ObjectResult>(await Controller(signedIn: false).GetLiveEventProducts(evt.EventId));

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
            Assert.Equal(0, _scraper.ProductCalls);
        }

        [Fact]
        public async Task SignedIn_CacheMiss_ScrapesAsBefore_ThenGuestSeesCachedProducts()
        {
            var evt = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            _scraper.ProductsByEventUrl["https://tiki.vn/khuyen-mai/sale"] = new() { new ScrapedProduct { ExternalId = "1", Price = 1000 } };

            Assert.IsType<OkObjectResult>(await Controller(signedIn: true).GetLiveEventProducts(evt.EventId));
            Assert.IsType<OkObjectResult>(await Controller(signedIn: false).GetLiveEventProducts(evt.EventId));
            Assert.Equal(1, _scraper.ProductCalls);
        }

        [Fact]
        public async Task PublishedEventSearch_IsAccentInsensitiveAndExcludesUnpublishedEvents()
        {
            var published = _db.AddEvent("Đại tiệc điện máy", "https://tiki.vn/dai-tiec");
            _db.AddEvent("Đại tiệc điện máy riêng tư", "https://tiki.vn/an", published: false);

            var response = Assert.IsType<OkObjectResult>(await Controller(false).GetPublishedEventsPaged(
                search: "  dai tiec dien may  ", page: "1", pageSize: "10"));
            var page = Assert.IsType<PagedResponse<PublishedEventResponse>>(response.Value);

            Assert.Equal(1, page.Total);
            Assert.Equal(published.EventId, Assert.Single(page.Items).EventId);
        }

        [Fact]
        public async Task PublishedEventDetail_Returns404ForHiddenAndExpiredEvents()
        {
            var hidden = _db.AddEvent("Hidden", "https://tiki.vn/hidden", published: false);
            var expired = _db.AddEvent("Expired", "https://tiki.vn/expired", endsAt: DateTimeOffset.UtcNow.AddMinutes(-1));

            Assert.IsType<NotFoundObjectResult>(await Controller(false).GetPublishedEvent(hidden.EventId));
            Assert.IsType<NotFoundObjectResult>(await Controller(false).GetPublishedEvent(expired.EventId));
        }

        [Fact]
        public async Task PagedLiveProducts_Preserves503AndReturnsPagedEmptyWhenReadyEmpty()
        {
            var evt = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            var controller = Controller(signedIn: false);

            var loading = Assert.IsType<ObjectResult>(await controller.GetLiveEventProductsPaged(evt.EventId));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, loading.StatusCode);

            _cache.Set(EventService.EmptyLiveProductsCacheKey(evt.EventId), true);
            var empty = Assert.IsType<OkObjectResult>(await controller.GetLiveEventProductsPaged(evt.EventId));
            var page = Assert.IsType<PagedResponse<LiveEventProductDTO>>(empty.Value);
            Assert.Empty(page.Items);
            Assert.Equal(0, page.Total);
        }

        [Fact]
        public async Task PagedLiveProducts_SearchesWholeCachedListBeforePaging()
        {
            var evt = _db.AddEvent("Sale", "https://tiki.vn/khuyen-mai/sale");
            _cache.Set(EventService.LiveProductsCacheKey(evt.EventId), new List<LiveEventProductDTO>
            {
                new() { ProductId = "p1", ProductName = "Điện thoại mẫu A" },
                new() { ProductId = "p2", ProductName = "Dien thoai mau B" },
                new() { ProductId = "p3", ProductName = "Tai nghe" }
            });

            var response = Assert.IsType<OkObjectResult>(await Controller(false).GetLiveEventProductsPaged(
                evt.EventId, search: "DIE\u0323\u0302N THOAI", page: "2", pageSize: "1"));
            var page = Assert.IsType<PagedResponse<LiveEventProductDTO>>(response.Value);

            Assert.Equal(2, page.Total);
            Assert.Single(page.Items);
            Assert.Contains(page.Items[0].ProductId, new[] { "p1", "p2" });
        }

        [Fact]
        public async Task PagedEventList_RejectsInvalidPageParametersWithMessage()
        {
            var result = Assert.IsType<BadRequestObjectResult>(
                await Controller(false).GetPublishedEventsPaged(page: "0", pageSize: "20"));

            Assert.NotNull(result.Value?.GetType().GetProperty("message"));
        }
    }
}
