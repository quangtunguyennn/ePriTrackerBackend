using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Strategy Pattern context: receives every <see cref="IPlatformScraper"/> registered in DI
    /// and picks the first strategy that accepts the link.
    /// </summary>
    public class PlatformScraperResolver : IPlatformScraperResolver
    {
        private readonly IReadOnlyList<IPlatformScraper> _scrapers;

        public PlatformScraperResolver(IEnumerable<IPlatformScraper> scrapers)
        {
            _scrapers = scrapers?.ToList() ?? throw new ArgumentNullException(nameof(scrapers));
            SearchablePlatforms = _scrapers.OfType<ISearchablePlatformScraper>().ToList();
        }

        public IReadOnlyList<ISearchablePlatformScraper> SearchablePlatforms { get; }

        public bool TryResolve(string productUrl, out IPlatformScraper scraper)
        {
            scraper = string.IsNullOrWhiteSpace(productUrl)
                ? null
                : _scrapers.FirstOrDefault(s => s.CanHandle(productUrl));
            return scraper != null;
        }
    }
}
