using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Suggestions;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class SuggestionServiceTests : IDisposable
    {
        private sealed class FakeFinder : ISuggestionFinder
        {
            public Func<Product, List<SuggestionProduct>> Behavior { get; set; } = _ => new();
            public int Calls { get; private set; }

            public Task<List<SuggestionProduct>> FindAsync(Product product, FetchOptions? options = null, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(Behavior(product));
            }
        }

        private readonly TestDb _db = new();
        private readonly FakeFinder _finder = new();
        private readonly SuggestionService _service;

        public SuggestionServiceTests()
        {
            var ctx = _db.Context;
            _service = new SuggestionService(new ProductRepository(ctx), new SuggestionRepository(ctx), _finder, new EfUnitOfWork(ctx), new SingleScraperResolver(new FakePlatformScraper()),
                new ConfigurationBuilder().Build(), NullLogger<SuggestionService>.Instance); // no configuration → default 30 minutes
        }

        public void Dispose() => _db.Dispose();

        /// <param name="ageMinutes">How many minutes ago the suggestion was scraped (default: just now).</param>
        private static SuggestionProduct Suggestion(Product product, string name, decimal price, int ageMinutes = 0) => new()
        {
            SuggestionProductId = Guid.NewGuid(), ProductId = product.ProductId, ProductName = name, Price = price, ImageURL = "i", ProductLink = "l",
            LastUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-ageMinutes)
        };

        private SuggestionService ServiceWith(ISuggestionRefreshQueue queue)
        {
            var ctx = _db.Context;
            return new SuggestionService(new ProductRepository(ctx), new SuggestionRepository(ctx), _finder, new EfUnitOfWork(ctx), new SingleScraperResolver(new FakePlatformScraper()),
                new ConfigurationBuilder().Build(), NullLogger<SuggestionService>.Instance, queue);
        }

        [Fact]
        public async Task StaleSuggestions_AreReturnedAtOnce_AndRefreshedInTheBackground()
        {
            var queue = new SuggestionRefreshQueue();
            var service = ServiceWith(queue);
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Old", 500, ageMinutes: 60));
            _db.Context.SaveChanges();
            _finder.Behavior = p => new() { Suggestion(p, "New", 400) };

            var result = await service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("Old", Assert.Single(result).ProductName);   // no waiting for the platforms
            Assert.Equal(0, _finder.Calls);
            Assert.Equal(1, queue.Count);

            await service.GetSuggestionsAsync(product.ProductId);       // opened again before the refresh ran: not queued twice
            Assert.Equal(1, queue.Count);

            await service.RefreshIfStaleAsync(product.ProductId);       // what the background worker does
            Assert.Equal("New", Assert.Single(await service.GetSuggestionsAsync(product.ProductId)).ProductName);
            Assert.Equal(1, _finder.Calls);
        }

        [Fact]
        public async Task FirstVisit_WithoutSuggestions_StillScrapesNow()
        {
            var queue = new SuggestionRefreshQueue();
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _finder.Behavior = p => new() { Suggestion(p, "New", 400) };

            var result = await ServiceWith(queue).GetSuggestionsAsync(product.ProductId);

            Assert.Equal("New", Assert.Single(result).ProductName);    // never an empty first page
            Assert.Equal(0, queue.Count);
        }

        [Fact]
        public async Task RefreshIfStale_SkipsSuggestionsThatAreFreshAgain()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Fresh", 500, ageMinutes: 1));
            _db.Context.SaveChanges();

            await ServiceWith(new SuggestionRefreshQueue()).RefreshIfStaleAsync(product.ProductId);

            Assert.Equal(0, _finder.Calls);   // someone refreshed it while it waited in the queue
        }

        [Fact]
        public void Queue_DropsDuplicatesAndOverflow()
        {
            var queue = new SuggestionRefreshQueue();
            var id = Guid.NewGuid();
            Assert.True(queue.Enqueue(id));
            Assert.False(queue.Enqueue(id));
            queue.Done(id);
            Assert.True(queue.Enqueue(id));                              // may be queued again once processed

            // No worker reads in this test, so the first id occupies two slots of the channel
            for (int i = 2; i < SuggestionRefreshQueue.Capacity; i++) Assert.True(queue.Enqueue(Guid.NewGuid()));
            Assert.False(queue.Enqueue(Guid.NewGuid()));                 // full → dropped, the next visit queues it again
        }

        private sealed class RecordingSuggestions : ISuggestionService
        {
            public readonly System.Collections.Concurrent.ConcurrentBag<Guid> Refreshed = new();
            public Task<List<ePriTrackerBackend.Models.DTOs.SuggestionProductDTO>> GetSuggestionsAsync(Guid productId) => throw new NotSupportedException();
            public Task<List<ePriTrackerBackend.Models.DTOs.SuggestionProductDTO>> RefreshSuggestionsAsync(Guid productId) => throw new NotSupportedException();
            public Task RefreshIfStaleAsync(Guid productId)
            {
                Refreshed.Add(productId);
                return productId == Guid.Empty ? throw new InvalidOperationException("boom") : Task.CompletedTask;
            }
        }

        [Fact]
        public async Task Worker_ProcessesTheQueue_AndSurvivesErrors()
        {
            var recorder = new RecordingSuggestions();
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<ISuggestionService>(services, _ => recorder);
            using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
            var queue = new SuggestionRefreshQueue();
            var worker = new SuggestionRefreshWorker(queue, provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(), NullLogger<SuggestionRefreshWorker>.Instance);

            var ids = new[] { Guid.Empty, Guid.NewGuid(), Guid.NewGuid() };   // the first one throws
            foreach (var id in ids) queue.Enqueue(id);
            await worker.StartAsync(default);
            for (int i = 0; i < 100 && (recorder.Refreshed.Count < ids.Length || queue.Count > 0); i++) await Task.Delay(20);
            await worker.StopAsync(default);

            Assert.Equal(ids.OrderBy(x => x), recorder.Refreshed.OrderBy(x => x));
            Assert.Equal(0, queue.Count);   // all marked done, even the failed one
        }

        [Fact]
        public async Task Dto_HasPlatform_DerivedFromLink()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            var onFake = Suggestion(product, "A", 500);
            onFake.ProductLink = "https://fake.vn/b-p2.html";
            var unknown = Suggestion(product, "B", 600); // link "l" – belongs to no platform
            _db.Context.SuggestionProduct.AddRange(onFake, unknown);
            _db.Context.SaveChanges();

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("Fake", result.Single(s => s.ProductName == "A").Platform);
            Assert.Null(result.Single(s => s.ProductName == "B").Platform);
        }

        [Fact]
        public async Task Get_StoredSuggestions_ReturnedCheapestFirst_WithoutScraping()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.AddRange(Suggestion(product, "B", 800), Suggestion(product, "A", 500));
            _db.Context.SaveChanges();

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal(new[] { "A", "B" }, result.Select(s => s.ProductName));
            Assert.Equal(0, _finder.Calls);
            Assert.All(result, s => Assert.Equal(TimeSpan.FromHours(7), s.LastUpdatedAt.Offset));
        }

        [Fact]
        public async Task Get_NoStoredSuggestions_LazyLoadsAndSaves()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _finder.Behavior = p => new() { Suggestion(p, "C", 700) };

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("C", Assert.Single(result).ProductName);
            Assert.Single(_db.Fresh().SuggestionProduct);
        }

        [Fact]
        public async Task Get_FinderFails_ReturnsEmpty_InsteadOfError()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _finder.Behavior = _ => throw new HttpRequestException("403");

            Assert.Empty(await _service.GetSuggestionsAsync(product.ProductId));
            Assert.Empty(_db.Fresh().SuggestionProduct);
        }

        [Fact]
        public async Task Get_StaleSuggestions_ScrapedAgain_AndReplaced()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Cũ", 600, ageMinutes: 31));
            _db.Context.SaveChanges();
            _finder.Behavior = p => new() { Suggestion(p, "Mới", 550) };

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("Mới", Assert.Single(result).ProductName);
            Assert.Equal("Mới", Assert.Single(_db.Fresh().SuggestionProduct).ProductName);
        }

        [Fact]
        public async Task Get_SuggestionsYoungerThan30Minutes_NotScrapedAgain()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Còn mới", 600, ageMinutes: 29));
            _db.Context.SaveChanges();

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("Còn mới", Assert.Single(result).ProductName);
            Assert.Equal(0, _finder.Calls);
        }

        [Theory]
        [InlineData(false)] // network error / blocked
        [InlineData(true)]  // scraped but no suggestions found
        public async Task Get_StaleSuggestions_ScrapeFailsOrEmpty_KeepsOldOnes(bool emptyResult)
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Cũ", 600, ageMinutes: 120));
            _db.Context.SaveChanges();
            _finder.Behavior = emptyResult ? _ => new() : _ => throw new HttpRequestException("403");

            var result = await _service.GetSuggestionsAsync(product.ProductId);

            Assert.Equal("Cũ", Assert.Single(result).ProductName);
            Assert.Single(_db.Fresh().SuggestionProduct);
        }

        [Fact]
        public async Task Get_ParallelRequests_ScrapeOnlyOnce()
        {
            // React StrictMode (dev) calls the API twice at once when the page opens
            // (Request 1 pauses while scraping – without touching the DB – so request 2 arrives and must wait for the lock; the test SQLite shares one connection.)
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            using var scraping = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            _finder.Behavior = p => { scraping.Set(); release.Wait(TimeSpan.FromSeconds(5)); return new() { Suggestion(p, "Mới", 550) }; };
            var ctx2 = _db.Fresh();
            var second = new SuggestionService(new ProductRepository(ctx2), new SuggestionRepository(ctx2), _finder, new EfUnitOfWork(ctx2),
                new SingleScraperResolver(new FakePlatformScraper()), new ConfigurationBuilder().Build(), NullLogger<SuggestionService>.Instance);

            var first = Task.Run(() => _service.GetSuggestionsAsync(product.ProductId));
            Assert.True(scraping.Wait(TimeSpan.FromSeconds(5)));
            var secondCall = Task.Run(() => second.GetSuggestionsAsync(product.ProductId));
            await Task.Delay(200); // request 2 reads the DB (no suggestions yet) and then waits for the lock
            release.Set();
            var results = await Task.WhenAll(first, secondCall);

            Assert.Equal(1, _finder.Calls);
            Assert.All(results, r => Assert.Equal("Mới", Assert.Single(r).ProductName));
            Assert.Single(_db.Fresh().SuggestionProduct);
        }

        [Fact]
        public async Task Get_CooldownComesFromConfiguration()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Suggestions:RefreshCooldownMinutes"] = "0" }).Build();
            var ctx = _db.Context;
            var alwaysScrape = new SuggestionService(new ProductRepository(ctx), new SuggestionRepository(ctx), _finder, new EfUnitOfWork(ctx),
                new SingleScraperResolver(new FakePlatformScraper()), config, NullLogger<SuggestionService>.Instance);
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Vừa cào", 600));
            _db.Context.SaveChanges();
            _finder.Behavior = p => new() { Suggestion(p, "Mới", 550) };

            await alwaysScrape.GetSuggestionsAsync(product.ProductId);

            Assert.Equal(1, _finder.Calls);
        }

        [Fact]
        public async Task Get_UnknownProduct_ReturnsEmpty()
        {
            Assert.Empty(await _service.GetSuggestionsAsync(Guid.NewGuid()));
            Assert.Equal(0, _finder.Calls);
        }

        [Fact]
        public async Task Refresh_ReplacesOldSuggestions()
        {
            var product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Context.SuggestionProduct.Add(Suggestion(product, "Cũ", 600));
            _db.Context.SaveChanges();
            _finder.Behavior = p => new() { Suggestion(p, "Mới 2", 900), Suggestion(p, "Mới 1", 400) };

            var result = await _service.RefreshSuggestionsAsync(product.ProductId);

            Assert.Equal(new[] { "Mới 1", "Mới 2" }, result.Select(s => s.ProductName));
            Assert.Equal(new[] { "Mới 1", "Mới 2" }, _db.Fresh().SuggestionProduct.Select(s => s.ProductName).OrderBy(n => n));
        }

        [Fact]
        public async Task Refresh_UnknownProduct_ThrowsLegacyMessage()
        {
            var ex = await Assert.ThrowsAsync<Exception>(() => _service.RefreshSuggestionsAsync(Guid.NewGuid()));
            Assert.Equal("Original product not found.", ex.Message);
        }
    }
}
