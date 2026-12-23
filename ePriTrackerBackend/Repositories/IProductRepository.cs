using ePriTrackerBackend.Models.Entities;

namespace ePriTrackerBackend.Repositories
{
    /// <summary>
    /// Access to the Product table. Database work only – scraping lives in the Service/Scraping layers.
    /// </summary>
    public interface IProductRepository
    {
        /// <summary>Read-only (no change tracking).</summary>
        Task<Product> FindByIdAsync(Guid productId);

        /// <summary>With change tracking – modify, then save with IUnitOfWork.</summary>
        Task<Product> FindForUpdateAsync(Guid productId);

        /// <summary>With change tracking.</summary>
        Task<Product> FindByLinkAsync(string productLink);

        void Add(Product product);

        // Marks the product as modified; save with IUnitOfWork.
        void Update(Product product);

        /// <summary>Products the user tracks, newest first.</summary>
        Task<List<Product>> GetTrackedByUserAsync(Guid userId);

        /// <summary>Every product tracked by at least one user (for Hangfire jobs).</summary>
        /// <param name="asTracking">true when the job will update prices and save.</param>
        Task<List<Product>> GetAllTrackedAsync(bool asTracking, CancellationToken cancellationToken = default);

        /// <summary>
        /// Products due for tier crawling (tracked, NextCrawlAt ≤ <paramref name="now"/>), earliest first.
        /// With change tracking – the job updates price + schedule and saves.
        /// </summary>
        Task<List<Product>> GetDueForCrawlAsync(DateTimeOffset now, int take, CancellationToken cancellationToken = default);

        // ---- Tracker counter: single UPDATE statements, never "read, add 1, write back" – users adding / removing the same
        // product at the same moment would overwrite each other's change (the count drifts, and at 0 crawling stops for everyone).

        /// <summary>Sets ActiveTrackersCount to the real number of tracking rows (Item) in one statement and returns it.</summary>
        Task<int> RecountTrackersAsync(Guid productId);

        /// <summary>
        /// Sets MaxTargetPrice to the highest target of the current tracking rows (null when nobody set one) – after a tracker is
        /// added AND removed, so it also goes DOWN when the user with the highest target leaves. Conditional UPDATE (retried when
        /// another request changed it at the same moment).
        /// </summary>
        Task RefreshMaxTargetPriceAsync(Guid productId);

        /// <summary>
        /// Nobody tracks the product any more: tier 4, no next crawl, MaxTargetPrice cleared – only if no tracking row exists when
        /// the statement runs (someone may have just added it). True when crawling was stopped.
        /// </summary>
        Task<bool> StopCrawlingIfUntrackedAsync(Guid productId);

        /// <summary>Stores the tier, the interval and the next crawl time in one statement.</summary>
        Task SetScheduleAsync(Guid productId, int tier, int intervalMinutes, DateTimeOffset? nextCrawlAt);

        /// <summary>Products with one of these (normalized) links that the price job crawls: tracked, not removed, scheduled.</summary>
        Task<List<SaleCheckCandidate>> GetScheduledByLinksAsync(IReadOnlyCollection<string> productLinks, CancellationToken cancellationToken = default);

        /// <summary>Makes these products due at <paramref name="when"/> (the price job picks them in its next run).</summary>
        Task<int> MarkDueAsync(IReadOnlyCollection<Guid> productIds, DateTimeOffset when, CancellationToken cancellationToken = default);
    }

    /// <summary>What the sale check needs to know about a tracked product (see <see cref="IProductRepository.GetScheduledByLinksAsync"/>).</summary>
    public sealed record SaleCheckCandidate(Guid ProductId, string ProductLink, decimal? LatestPrice, DateTimeOffset? NextCrawlAt, DateTimeOffset? LastCheckedAt);
}