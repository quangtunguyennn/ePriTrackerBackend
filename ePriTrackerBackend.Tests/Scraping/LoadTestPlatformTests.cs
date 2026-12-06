using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.LoadTest;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>The fake store used by k6: off unless configured, never opens a network connection.</summary>
    public class LoadTestPlatformTests
    {
        private static ServiceProvider Build(params (string Key, string Value)[] settings)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLoadTestPlatform(config);
            return services.BuildServiceProvider();
        }

        [Fact]
        public void OffByDefault_NothingRegistered()
        {
            using var sp = Build();
            Assert.Empty(sp.GetServices<IPlatformScraper>());
        }

        [Fact]
        public async Task Enabled_NormalizesLinks_AnswersFromTheFakeStore()
        {
            using var sp = Build(("LoadTest:FakePlatform", "true"), ("LoadTest:FakeLatencyMs", "0"));
            var scraper = Assert.Single(sp.GetServices<IPlatformScraper>());

            Assert.True(scraper.TryNormalizeProductUrl("https://shop.loadtest.test/product-42.html?ref=k6", out var link));
            Assert.Equal("https://shop.loadtest.test/product-42.html", link);
            Assert.False(scraper.CanHandle("https://tiki.vn/product-p42.html"));

            var product = await scraper.GetProductAsync(link);
            Assert.Equal("42", product.ExternalId);
            Assert.Equal("Load test product 42", product.Name);
            Assert.True(product.Price > 0);
        }
    }
}
