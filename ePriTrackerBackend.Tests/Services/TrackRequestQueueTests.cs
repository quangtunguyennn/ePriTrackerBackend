using System.Security.Claims;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>Track requests that need the platform read: answered at once (202), added in the background, bell notification after.</summary>
    public sealed class TrackRequestQueueTests : IDisposable
    {
        private sealed class RecordingPublisher : INotificationPublisher
        {
            public List<Guid> Users { get; } = new();
            public Task NotifyChangedAsync(IReadOnlyCollection<Guid> userIds)
            {
                lock (Users) Users.AddRange(userIds);
                return Task.CompletedTask;
            }
        }

        private const string NewLink = "https://fake.vn/laptop-p5.html";

        private readonly SqliteConnection _connection = new("DataSource=:memory:");
        private readonly DbContextOptions<ePriTrackerContext> _options;
        private readonly FakePlatformScraper _scraper = new();
        private readonly RecordingPublisher _publisher = new();
        private readonly TrackRequestQueue _queue = new();
        private readonly ServiceProvider _services;
        private readonly TrackRequestWorker _worker;
        private readonly User _user;

        public TrackRequestQueueTests()
        {
            _connection.Open();
            _options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlite(_connection).Options;
            using (var ctx = new ePriTrackerContext(_options)) ctx.Database.EnsureCreated();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddScoped(_ => new ePriTrackerContext(_options));
            services.AddRepositories();
            services.AddSingleton<IPlatformScraperResolver>(new SingleScraperResolver(_scraper));
            services.AddSingleton(new NewProductGate());
            services.AddScoped<IProductTrackingService, ProductTrackingService>();
            services.AddScoped<INotificationService>(sp => new NotificationService(
                sp.GetRequiredService<ePriTrackerContext>(), null, NullLogger<NotificationService>.Instance, _publisher));
            _services = services.BuildServiceProvider();
            _worker = new TrackRequestWorker(_queue, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TrackRequestWorker>.Instance);

            using (var ctx = Fresh())
            {
                _user = new User { UserId = Guid.NewGuid(), FirstName = "T", LastName = "U", Email = "u@test.vn", Password = "x", IsActive = true };
                ctx.User.Add(_user);
                ctx.SaveChanges();
            }
            _scraper.Products[FakePlatformScraper.Normalized("5")] = new ScrapedProduct { ExternalId = "5", Name = "Laptop", Price = 15000000 };
        }

        public void Dispose()
        {
            _services.Dispose();
            _connection.Dispose();
        }

        private ePriTrackerContext Fresh() => new(_options);

        private TrackRequest Request(string link = NewLink, Guid? userId = null)
            => new(userId ?? _user.UserId, _user.Email, link, link, 9000000);

        private ProductController Controller(IServiceScope scope)
        {
            var claims = new[] { new Claim(ClaimTypes.Name, _user.Email), new Claim(ClaimTypes.NameIdentifier, _user.UserId.ToString()), new Claim(ClaimTypes.Role, "User") };
            return new ProductController(scope.ServiceProvider.GetRequiredService<IProductTrackingService>(), null, null, _queue)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), RequestServices = _services }
                }
            };
        }

        private static string Message(IActionResult result) => JsonSerializer.Serialize(((ObjectResult)result).Value);

        // ---------- queue ----------

        [Fact]
        public void Queue_SameUserSameLink_QueuedOnce()
        {
            Assert.Equal(TrackEnqueueResult.Queued, _queue.TryEnqueue(Request()));
            Assert.Equal(TrackEnqueueResult.AlreadyQueued, _queue.TryEnqueue(Request()));
            Assert.Equal(TrackEnqueueResult.Queued, _queue.TryEnqueue(Request(userId: Guid.NewGuid()))); // other user: own request
            Assert.Equal(2, _queue.Count);
        }

        [Fact]
        public void Queue_CapPerUser_FreedWhenDone()
        {
            var requests = Enumerable.Range(0, _queue.MaxPendingPerUser).Select(i => Request($"https://fake.vn/x-p{i}.html")).ToList();
            Assert.All(requests, r => Assert.Equal(TrackEnqueueResult.Queued, _queue.TryEnqueue(r)));

            Assert.Equal(TrackEnqueueResult.TooManyPending, _queue.TryEnqueue(Request("https://fake.vn/y-p99.html")));
            Assert.Equal(TrackEnqueueResult.Queued, _queue.TryEnqueue(Request("https://fake.vn/y-p99.html", Guid.NewGuid()))); // other users unaffected

            _queue.Done(requests[0]);
            Assert.Equal(TrackEnqueueResult.Queued, _queue.TryEnqueue(Request("https://fake.vn/y-p99.html")));
        }

        // ---------- worker ----------

        [Fact]
        public async Task Worker_AddsProduct_NotifiesUser_PushesRealtime()
        {
            await _worker.ProcessAsync(Request());

            using var fresh = Fresh();
            var product = fresh.Product.Single();
            var item = fresh.Item.Single();
            Assert.Equal(_user.UserId, item.UserId);
            Assert.Equal(9000000, item.TargetPrice);
            Assert.Equal(1, product.ActiveTrackersCount);

            var notification = fresh.Notification.Single();
            Assert.Equal(NotificationTypes.ProductAdded, notification.Type);
            Assert.Equal(product.ProductId, notification.ProductId);
            Assert.Contains("Laptop", notification.Data);
            Assert.Equal(new[] { _user.UserId }, _publisher.Users);
        }

        [Fact]
        public async Task Worker_PlatformFails_FailedNotification_NothingElseSaved()
        {
            _scraper.Products.Clear(); // the store does not answer

            await _worker.ProcessAsync(Request());

            using var fresh = Fresh();
            Assert.Empty(fresh.Product);
            Assert.Empty(fresh.Item);
            var notification = fresh.Notification.Single();
            Assert.Equal(NotificationTypes.ProductAddFailed, notification.Type);
            Assert.Null(notification.ProductId);
            Assert.Contains(ProductAddFailedReasons.FetchFailed, notification.Data);
            Assert.Contains(NewLink, notification.Data);
        }

        [Fact]
        public async Task Worker_ProductRemovedFromStore_DelistedReason()
        {
            _scraper.NotFoundUrls.Add(FakePlatformScraper.Normalized("5"));
            using (var ctx = Fresh())
            {
                ctx.Product.Add(new Product { ProductId = Guid.NewGuid(), ProductName = "Old", ProductLink = FakePlatformScraper.Normalized("5"), ImageURL = "i", LatestPrice = 1, IsDelisted = true });
                ctx.SaveChanges();
            }

            await _worker.ProcessAsync(Request(FakePlatformScraper.Normalized("5")));

            using var fresh = Fresh();
            Assert.Contains(ProductAddFailedReasons.Delisted, fresh.Notification.Single().Data);
            Assert.Empty(fresh.Item);
        }

        [Fact]
        public async Task Worker_RunsQueuedRequests_ThenFreesThem()
        {
            using var cts = new CancellationTokenSource();
            await _worker.StartAsync(cts.Token);
            _queue.TryEnqueue(Request());

            for (int i = 0; i < 200 && _queue.Count > 0; i++) await Task.Delay(10);
            await _worker.StopAsync(CancellationToken.None);

            Assert.Equal(0, _queue.Count);
            using var fresh = Fresh();
            Assert.Single(fresh.Item);
        }

        // ---------- controller ----------

        [Fact]
        public async Task Controller_NewLink_202Queued_NothingScrapedYet()
        {
            using var scope = _services.CreateScope();

            var result = await Controller(scope).AddProduct(new ProductController.AddProductRequest { ProductLink = NewLink });

            var accepted = Assert.IsType<AcceptedResult>(result);
            Assert.Contains("\"status\":\"queued\"", Message(accepted));
            Assert.Empty(_scraper.RequestedUrls); // the request did not wait for the store
            Assert.Equal(1, _queue.Count);
        }

        [Fact]
        public async Task Controller_ProductAlreadyInDatabase_AddedAtOnce_200SameMessage()
        {
            using (var ctx = Fresh())
            {
                ctx.Product.Add(new Product { ProductId = Guid.NewGuid(), ProductName = "Laptop", ProductLink = FakePlatformScraper.Normalized("5"), ImageURL = "i", LatestPrice = 1 });
                ctx.SaveChanges();
            }
            using var scope = _services.CreateScope();

            var result = await Controller(scope).AddProduct(new ProductController.AddProductRequest { ProductLink = NewLink });

            Assert.IsType<OkObjectResult>(result);
            Assert.Contains("Product added to your tracking list!", Message(result));
            Assert.Equal(0, _queue.Count);
            using var fresh = Fresh();
            Assert.Single(fresh.Item);
        }

        [Fact]
        public async Task Controller_InvalidLink_400AtOnce_SameMessage()
        {
            using var scope = _services.CreateScope();

            var result = await Controller(scope).AddProduct(new ProductController.AddProductRequest { ProductLink = "https://other.vn/abc" });

            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Contains(ProductTrackingService.InvalidLinkMessage, Message(result));
            Assert.Equal(0, _queue.Count);
        }

        [Fact]
        public async Task Controller_TooManyWaiting_429()
        {
            for (int i = 0; i < _queue.MaxPendingPerUser; i++) _queue.TryEnqueue(Request($"https://fake.vn/x-p{i}.html"));
            using var scope = _services.CreateScope();

            var result = await Controller(scope).AddProduct(new ProductController.AddProductRequest { ProductLink = NewLink });

            Assert.Equal(StatusCodes.Status429TooManyRequests, ((ObjectResult)result).StatusCode);
        }
    }
}
