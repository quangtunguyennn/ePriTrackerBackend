using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;

namespace ePriTrackerBackend.Tests.Scraping
{
    public class PlatformScraperResolverTests
    {
        /// <summary>Fake strategy: accepts links containing the given host – simulates adding a platform without changing the resolver (OCP).</summary>
        private sealed class FakeScraper : IPlatformScraper
        {
            private readonly string _host;
            public FakeScraper(string platform, string host) { Platform = platform; _host = host; }

            public string Platform { get; }
            public bool CanHandle(string productUrl) => productUrl.Contains(_host);
            public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl) { normalizedUrl = productUrl; return true; }
            public Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        /// <summary>Fake strategy that can also search.</summary>
        private sealed class SearchableFakeScraper : ISearchablePlatformScraper
        {
            private readonly FakeScraper _inner;
            public SearchableFakeScraper(string platform, string host) => _inner = new FakeScraper(platform, host);

            public string Platform => _inner.Platform;
            public bool CanHandle(string productUrl) => _inner.CanHandle(productUrl);
            public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl) => _inner.TryNormalizeProductUrl(productUrl, out normalizedUrl);
            public Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private static readonly PlatformScraperResolver Resolver = new(new IPlatformScraper[]
        {
            new SearchableFakeScraper("Tiki", "tiki.vn"),
            new FakeScraper("Shopee", "shopee.vn")
        });

        [Fact]
        public void SearchablePlatforms_OnlyThoseWithSearch()
        {
            Assert.Equal(new[] { "Tiki" }, Resolver.SearchablePlatforms.Select(s => s.Platform));
        }

        [Theory]
        [InlineData("https://tiki.vn/a-p1.html", "Tiki")]
        [InlineData("https://shopee.vn/a-i.1.2", "Shopee")]
        public void PicksMatchingStrategy(string url, string expectedPlatform)
        {
            Assert.True(Resolver.TryResolve(url, out var scraper));
            Assert.Equal(expectedPlatform, scraper.Platform);
        }

        [Theory]
        [InlineData("https://lazada.vn/x")]
        [InlineData("")]
        [InlineData(null)]
        public void UnsupportedOrEmpty_ReturnsFalse(string? url)
        {
            Assert.False(Resolver.TryResolve(url!, out var scraper));
            Assert.Null(scraper);
        }
    }
}
