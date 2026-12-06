using System.Text.RegularExpressions;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Tests.Helpers
{
    /// <summary>
    /// Fake platform "fake.vn" for service tests: links like https://fake.vn/abc-p123.html, no network calls.
    /// </summary>
    internal sealed class FakePlatformScraper : ISearchablePlatformScraper
    {
        private static readonly Regex IdRegex = new(@"-p(\d+)\.html");

        /// <summary>Products by canonical link. A link missing here → GetProductAsync throws (as if blocked).</summary>
        public Dictionary<string, ScrapedProduct> Products { get; } = new();
        public List<string> RequestedUrls { get; } = new();

        /// <summary>Canonical links for which the platform returns 404 – the product was removed.</summary>
        public HashSet<string> NotFoundUrls { get; } = new();

        /// <summary>true: every product page returns 403 (the platform blocks automated requests).</summary>
        public bool BlockAll { get; set; }

        public static string Normalized(string id) => $"https://fake.vn/product-p{id}.html";

        public string Platform => "Fake";

        public bool CanHandle(string productUrl) => productUrl != null && productUrl.StartsWith("https://fake.vn/");

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            var match = IdRegex.Match(productUrl ?? "");
            normalizedUrl = match.Success ? Normalized(match.Groups[1].Value) : null!;
            return match.Success;
        }

        /// <summary>When set, every product page waits for it – keeps a scrape "in flight" while other requests arrive.</summary>
        public Task? Hold { get; set; }

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            lock (RequestedUrls) RequestedUrls.Add(productUrl);
            if (Hold != null) await Hold;
            TryNormalizeProductUrl(productUrl, out var normalized);
            if (BlockAll)
                throw new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).", null, System.Net.HttpStatusCode.Forbidden);
            if (NotFoundUrls.Contains(normalized ?? ""))
                throw new HttpRequestException("Response status code does not indicate success: 404 (Not Found).", null, System.Net.HttpStatusCode.NotFound);
            return Products.TryGetValue(normalized ?? "", out var product)
                ? product
                : throw new HttpRequestException("Lấy dữ liệu thất bại.");
        }

        public Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ScrapedProduct>>(Array.Empty<ScrapedProduct>());
    }

    internal sealed class SingleScraperResolver : IPlatformScraperResolver
    {
        private readonly IPlatformScraper _scraper;
        public SingleScraperResolver(IPlatformScraper scraper) => _scraper = scraper;

        public bool TryResolve(string productUrl, out IPlatformScraper scraper)
        {
            scraper = _scraper.CanHandle(productUrl) ? _scraper : null!;
            return scraper != null;
        }

        public IReadOnlyList<ISearchablePlatformScraper> SearchablePlatforms
            => _scraper is ISearchablePlatformScraper s ? new[] { s } : Array.Empty<ISearchablePlatformScraper>();
    }

    internal sealed class FakeEventScraper : IEventScraper
    {
        public string Platform => "Tiki";

        public List<ScrapedEvent> CurrentEvents { get; } = new();

        /// <summary>Products by event link. A link in <see cref="FailingUrls"/> → throws.</summary>
        public Dictionary<string, List<ScrapedProduct>> ProductsByEventUrl { get; } = new();
        public HashSet<string> FailingUrls { get; } = new();
        public int ProductCalls => _productCalls;
        private int _productCalls;

        /// <summary>Slow scraping: the scrape waits for this Task before returning (simulates an event page that hangs).</summary>
        public Task? Gate { get; set; }

        public Task<IReadOnlyList<ScrapedEvent>> GetCurrentEventsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ScrapedEvent>>(CurrentEvents);

        public async Task<IReadOnlyList<ScrapedProduct>> GetEventProductsAsync(string eventUrl, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _productCalls);
            if (Gate != null) await Gate;
            if (FailingUrls.Contains(eventUrl)) throw new TimeoutException("Playwright timeout");
            return ProductsByEventUrl.TryGetValue(eventUrl, out var products) ? products : new List<ScrapedProduct>();
        }
    }
}
