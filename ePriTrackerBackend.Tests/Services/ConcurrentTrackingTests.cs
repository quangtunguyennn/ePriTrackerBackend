using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>
    /// Several users tracking at the same moment. Each "request" has its own DbContext and connection to a temporary SQLite file
    /// (like separate HTTP requests); the fake platform holds the scrape open so the requests really overlap.
    /// </summary>
    public sealed class ConcurrentTrackingTests : IDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"epri-concurrency-{Guid.NewGuid():N}.db");
        private readonly DbContextOptions<ePriTrackerContext> _options;
        private readonly FakePlatformScraper _scraper = new();
        private readonly NewProductGate _gate = new();
        private readonly List<ePriTrackerContext> _contexts = new();

        public ConcurrentTrackingTests()
        {
            _options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlite($"Data Source={_file}").Options;
            using (var ctx = new ePriTrackerContext(_options)) ctx.Database.EnsureCreated();
            _scraper.Products[FakePlatformScraper.Normalized("5")] = new ScrapedProduct { ExternalId = "5", Name = "Laptop", Price = 15000000 };
        }

        public void Dispose()
        {
            foreach (var ctx in _contexts) ctx.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(_file); } catch (IOException) { /* temp file, removed later by the OS */ }
        }

        /// <summary>A service as one HTTP request would get it: own context, shared singleton gate.</summary>
        private ProductTrackingService NewRequest()
        {
            var ctx = new ePriTrackerContext(_options);
            _contexts.Add(ctx);
            return new ProductTrackingService(
                new UserRepository(ctx), new ProductRepository(ctx), new TrackedItemRepository(ctx), new EventRepository(ctx), new PriceHistoryRepository(ctx),
                new SingleScraperResolver(_scraper), new EfUnitOfWork(ctx), _gate, NullLogger<ProductTrackingService>.Instance);
        }

        private ePriTrackerContext Fresh() => new(_options);

        private Guid AddUser(string email)
        {
            using var ctx = Fresh();
            var user = new User { UserId = Guid.NewGuid(), FirstName = "T", LastName = "U", Email = email, Password = "x", IsActive = true };
            ctx.User.Add(user);
            ctx.SaveChanges();
            return user.UserId;
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition(), "timed out waiting for the requests to overlap");
        }

        [Fact]
        public async Task SameNewLink_ManyUsersAtOnce_ScrapesOnce_OneProduct_EveryoneTracks()
        {
            var emails = Enumerable.Range(1, 5).Select(i => $"u{i}@test.vn").ToList();
            emails.ForEach(e => AddUser(e));
            var release = new TaskCompletionSource();
            _scraper.Hold = release.Task;

            var requests = emails.Select(e => NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", e)).ToList();
            await WaitUntil(() => _scraper.RequestedUrls.Count >= 1);
            await Task.Delay(100); // the other requests arrive while the first scrape is still running
            release.SetResult();
            await Task.WhenAll(requests);

            using var fresh = Fresh();
            Assert.Single(_scraper.RequestedUrls);           // one scrape for the link, not one per user
            Assert.Single(fresh.Product);                    // no duplicate product rows
            Assert.Equal(5, fresh.Item.Count());
            Assert.Equal(5, fresh.Product.Single().ActiveTrackersCount);
            Assert.Single(fresh.PriceHistory);
            Assert.Equal(0, _gate.InProgress);
        }

        [Fact]
        public async Task SameUser_DoubleClick_OneTrackingRow()
        {
            AddUser("u@test.vn");
            var release = new TaskCompletionSource();
            _scraper.Hold = release.Task;

            var first = NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", "u@test.vn");
            var second = NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html?ref=x", "u@test.vn");
            await WaitUntil(() => _scraper.RequestedUrls.Count >= 1);
            release.SetResult();
            await Task.WhenAll(first, second);           // neither request fails

            using var fresh = Fresh();
            Assert.Single(fresh.Item);
            Assert.Equal(1, fresh.Product.Single().ActiveTrackersCount);
        }

        [Fact]
        public async Task ScrapeFails_EveryWaitingRequestGetsTheError_NothingSaved_LinkCanBeRetried()
        {
            AddUser("a@test.vn");
            AddUser("b@test.vn");
            _scraper.Products.Clear();                   // the platform does not answer for this link
            var release = new TaskCompletionSource();
            _scraper.Hold = release.Task;

            var a = NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", "a@test.vn");
            var b = NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", "b@test.vn");
            await WaitUntil(() => _scraper.RequestedUrls.Count >= 1);
            await Task.Delay(50);
            release.SetResult();

            await Assert.ThrowsAsync<HttpRequestException>(() => a);
            await Assert.ThrowsAsync<HttpRequestException>(() => b);
            using (var fresh = Fresh()) Assert.Empty(fresh.Product);
            Assert.Equal(0, _gate.InProgress);           // the failed creation does not block the link

            _scraper.Products[FakePlatformScraper.Normalized("5")] = new ScrapedProduct { ExternalId = "5", Name = "Laptop", Price = 1 };
            await NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", "a@test.vn");
            using (var fresh = Fresh()) Assert.Single(fresh.Product);
        }

        [Fact]
        public async Task TrackDeal_JoiningAFailedAddProduct_FallsBackToTheDealInfo()
        {
            var userA = AddUser("a@test.vn");
            var userB = AddUser("b@test.vn");
            _scraper.Products.Clear();
            var release = new TaskCompletionSource();
            _scraper.Hold = release.Task;

            var add = NewRequest().AddProductAsync("https://fake.vn/laptop-p5.html", "a@test.vn");
            await WaitUntil(() => _scraper.RequestedUrls.Count >= 1);
            var deal = NewRequest().TrackDealAsync(userB, new TrackDealDto
            {
                ProductLink = "https://fake.vn/laptop-p5.html", ProductName = "Laptop deal", CurrentPrice = 9000000, ImageURL = "d.jpg"
            });
            await Task.Delay(50);
            release.SetResult();

            await Assert.ThrowsAsync<HttpRequestException>(() => add);
            Assert.Equal(TrackDealResult.Added, await deal);
            using var fresh = Fresh();
            Assert.Equal("Laptop deal", fresh.Product.Single().ProductName);
            Assert.Equal(userB, fresh.Item.Single().UserId);
        }

        [Fact]
        public async Task SingleFlight_DifferentKeysRunSeparately_SameKeyRunsOnce()
        {
            var flights = new SingleFlight<string, int>();
            int runs = 0;
            var release = new TaskCompletionSource();
            async Task<int> Work() { Interlocked.Increment(ref runs); await release.Task; return runs; }

            var a1 = flights.RunAsync("a", Work);
            var a2 = flights.RunAsync("a", Work);
            var b = flights.RunAsync("b", Work);
            Assert.Equal(2, flights.RunningCount);
            release.SetResult();
            await Task.WhenAll(a1, a2, b);

            Assert.Equal(2, runs);
            Assert.Equal(await a1, await a2);
            Assert.Equal(0, flights.RunningCount);
            await flights.RunAsync("a", Work);           // finished keys run again
            Assert.Equal(3, runs);
        }
    }
}
