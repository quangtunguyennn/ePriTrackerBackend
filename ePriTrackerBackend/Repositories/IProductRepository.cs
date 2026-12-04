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
    }
}