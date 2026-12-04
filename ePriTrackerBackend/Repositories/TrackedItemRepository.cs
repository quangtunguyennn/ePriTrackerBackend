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

        /// <summary>The user's tracking list with products, newest first.</summary>
        Task<List<Item>> GetByUserWithProductsAsync(Guid userId);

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

        public Task<List<Item>> GetByUserWithProductsAsync(Guid userId)
            => _context.Item
                .AsNoTracking()
                .Include(i => i.Product)
                .Where(i => i.UserId == userId)
                .OrderByDescending(i => i.Product.AddedAt)
                .ToListAsync();

        public Task<int> FillMissingInitialPriceAsync(Guid productId, decimal price)
            => _context.Item
                .Where(i => i.ProductId == productId && i.InitialPrice == null) // a price of 0 is never stored → checking null is enough
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.InitialPrice, (decimal?)price));
    }
}
