using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    /// <summary>
    /// Item table: the "user tracks product" relation.
    /// </summary>
    public interface ITrackedItemRepository
    {
        Task<bool> ExistsAsync(Guid userId, Guid productId);
        Task<Item> FindAsync(Guid userId, Guid productId);
        void Add(Item item);
        void Remove(Item item);

        /// <summary>
        /// The user's tracking list with products, newest first, for LIST pages: the product's HTML description and key features
        /// are not loaded (up to ~50 KB per product that a list never shows – the detail page reads them separately).
        /// </summary>
        Task<List<Item>> GetByUserForListAsync(Guid userId);

        /// <summary>A product just got its first price (added while out of stock) → fill the initial price of tracking entries that have none.</summary>
        Task<int> FillMissingInitialPriceAsync(Guid productId, decimal price);
    }

    public class TrackedItemRepository : ITrackedItemRepository
    {
        private readonly ePriTrackerContext _context;

        public TrackedItemRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<bool> ExistsAsync(Guid userId, Guid productId)
            => _context.Item.AnyAsync(i => i.UserId == userId && i.ProductId == productId);

        public Task<Item> FindAsync(Guid userId, Guid productId)
            => _context.Item.FirstOrDefaultAsync(i => i.ProductId == productId && i.UserId == userId);

        public void Add(Item item) => _context.Item.Add(item);

        public void Remove(Item item) => _context.Item.Remove(item);

        public Task<List<Item>> GetByUserForListAsync(Guid userId)
            => _context.Item
                .AsNoTracking()
                .Where(i => i.UserId == userId)
                .OrderByDescending(i => i.Product.AddedAt)
                .Select(i => new Item
                {
                    ItemId = i.ItemId,
                    UserId = i.UserId,
                    ProductId = i.ProductId,
                    InitialPrice = i.InitialPrice,
                    TargetPrice = i.TargetPrice,
                    // Only the columns a list needs – Description / Highlights stay in the database
                    Product = new Product
                    {
                        ProductId = i.Product.ProductId,
                        ProductName = i.Product.ProductName,
                        ProductLink = i.Product.ProductLink,
                        ImageURL = i.Product.ImageURL,
                        ImageUrls = i.Product.ImageUrls,
                        LatestPrice = i.Product.LatestPrice,
                        AddedAt = i.Product.AddedAt,
                        LastUpdatedAt = i.Product.LastUpdatedAt,
                        IsInStock = i.Product.IsInStock,
                        OutOfStockSince = i.Product.OutOfStockSince,
                        PlatformProductId = i.Product.PlatformProductId,
                        IsDelisted = i.Product.IsDelisted,
                        DelistedAt = i.Product.DelistedAt
                    }
                })
                .ToListAsync();

        public Task<int> FillMissingInitialPriceAsync(Guid productId, decimal price)
            => _context.Item
                .Where(i => i.ProductId == productId && i.InitialPrice == null) // a price of 0 is never stored → checking null is enough
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.InitialPrice, (decimal?)price));
    }
}
