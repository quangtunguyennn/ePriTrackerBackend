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
        /// First tracker: schedule crawling (now, tier 3, daily) – only if the product is not scheduled yet (new: NextCrawlAt null,
        /// nobody tracked it: tier 4). Conditional UPDATE, so it happens once even when several users add the product together.
        /// </summary>
        Task ActivateCrawlingAsync(Guid productId, DateTimeOffset now);

        /// <summary>Raises MaxTargetPrice to <paramref name="targetPrice"/> when it is higher (or unset) – one conditional UPDATE.</summary>
        Task RaiseMaxTargetPriceAsync(Guid productId, decimal targetPrice);

        /// <summary>
        /// Nobody tracks the product any more: crawl monthly (tier 4) and clear MaxTargetPrice – only if no tracking row exists
        /// when the statement runs (someone may have just added it). True when the product was switched to tier 4.
        /// </summary>
        Task<bool> DeactivateIfUntrackedAsync(Guid productId, DateTimeOffset now);

        /// <summary>A tracker with the highest target left: crawl again now so the remaining targets are re-evaluated.</summary>
        Task CrawlNowIfMaxTargetAsync(Guid productId, decimal removedTargetPrice, DateTimeOffset now);
    }
}