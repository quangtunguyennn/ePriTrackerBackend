namespace ePriTrackerBackend.Scraping.Abstractions
{
    /// <summary>
    /// Per-platform STRATEGY. Each platform (Tiki, CellphoneS, ...) is one class implementing this interface;
    /// adding a platform only needs a new class plus one DI registration, no service changes (OCP).
    /// </summary>
    public interface IPlatformScraper
    {
        /// <summary>Platform name, e.g. "Tiki".</summary>
        string Platform { get; }

        /// <summary>Whether this link belongs to the strategy's platform (based on the host).</summary>
        bool CanHandle(string productUrl);

        /// <summary>
        /// Normalizes a product link to a single canonical form so the database has no duplicates.
        /// Returns false when the link does not contain a product ID.
        /// </summary>
        bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl);

        /// <summary>Gets product information (name, price, images, ...) from the link.</summary>
        /// <exception cref="ArgumentException">The link does not contain a product ID.</exception>
        Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Platform that allows keyword search (used for cheaper product suggestions). Kept separate (ISP) because some
    /// platforms disallow their search page in robots.txt – those only implement <see cref="IPlatformScraper"/>.
    /// </summary>
    public interface ISearchablePlatformScraper : IPlatformScraper
    {
        Task<IReadOnlyList<ScrapedProduct>> SearchAsync(string keyword, int limit, FetchOptions options = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Platform that returns prices of MANY products in few requests (price job). Separate (ISP): without it the job fetches products one by one.
    /// </summary>
    public interface IBatchPriceScraper : IPlatformScraper
    {
        /// <summary>
        /// Current prices keyed by normalized link. Products missing from the result are fetched individually by the caller via <see cref="IPlatformScraper.GetProductAsync"/>.
        /// Does not throw for individual products; throws on a complete failure (network / API change) so the caller falls back to single fetches.
        /// </summary>
        Task<IReadOnlyDictionary<string, BatchPriceResult>> GetCurrentPricesAsync(IReadOnlyList<BatchPriceRequest> items, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Platform with promotional event pages. Separate from <see cref="IPlatformScraper"/> (ISP):
    /// not every platform needs or supports events.
    /// </summary>
    public interface IEventScraper
    {
        /// <summary>Platform name – events reviewed and published by the Admin belong to this platform.</summary>
        string Platform { get; }

        /// <summary>Currently running events. Throws with the platform's response when no event can be read.</summary>
        Task<IReadOnlyList<ScrapedEvent>> GetCurrentEventsAsync(CancellationToken cancellationToken = default);

        /// <summary>Products on sale in the event page. Returns an empty list on error.</summary>
        Task<IReadOnlyList<ScrapedProduct>> GetEventProductsAsync(string eventUrl, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Platform whose events are AUTO-PUBLISHED (no Admin review): every read returns ALL running events with their products.
    /// </summary>
    public interface IAutoEventSource
    {
        string Platform { get; }

        /// <summary>
        /// Events currently running on the platform. Throws when the page cannot be read – callers must NOT treat that as "no events".
        /// </summary>
        Task<IReadOnlyList<ScrapedEvent>> GetLiveEventsAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Picks the right <see cref="IPlatformScraper"/> for a product link.
    /// </summary>
    public interface IPlatformScraperResolver
    {
        /// <returns>false when no platform supports this link yet.</returns>
        bool TryResolve(string productUrl, out IPlatformScraper scraper);

        /// <summary>Platforms that support search – used to find suggested products.</summary>
        IReadOnlyList<ISearchablePlatformScraper> SearchablePlatforms { get; }
    }
}
