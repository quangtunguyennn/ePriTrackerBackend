using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    public class ProductRepository : IProductRepository
    {
        private readonly ePriTrackerContext _context;

        public ProductRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<Product> FindByIdAsync(Guid productId)
            => _context.Product.AsNoTracking().FirstOrDefaultAsync(p => p.ProductId == productId);

        public Task<Product> FindForUpdateAsync(Guid productId)
            => _context.Product.FirstOrDefaultAsync(p => p.ProductId == productId);

        public Task<Product> FindByLinkAsync(string productLink)
            => _context.Product.FirstOrDefaultAsync(p => p.ProductLink == productLink);

        public void Add(Product product) => _context.Product.Add(product);

        public void Update(Product product) => _context.Product.Update(product);

        public async Task<List<Product>> GetTrackedByUserAsync(Guid userId)
        {
            var trackedProductIds = await _context.Item
                .AsNoTracking()
                .Where(i => i.UserId == userId)
                .Select(i => i.ProductId)
                .ToListAsync();

            if (!trackedProductIds.Any()) return new List<Product>();

            return await _context.Product
                .AsNoTracking()
                .Where(p => trackedProductIds.Contains(p.ProductId))
                .OrderByDescending(p => p.AddedAt)
                .ToListAsync();
        }

        public Task<List<Product>> GetAllTrackedAsync(bool asTracking, CancellationToken cancellationToken = default)
        {
            var query = asTracking ? _context.Product : _context.Product.AsNoTracking();
            return query
                .Where(p => _context.Item.Any(i => i.ProductId == p.ProductId))
                .ToListAsync(cancellationToken);
        }

        public async Task<List<Product>> GetDueForCrawlAsync(DateTimeOffset now, int take, CancellationToken cancellationToken = default)
        {
            // Filter/sort by NextCrawlAt in memory (the test SQLite cannot compare DateTimeOffset); only Id + due time are read
            // so it stays light, then the full columns (including long descriptions) are loaded for just the products to crawl.
            var schedule = await _context.Product
                .AsNoTracking()
                .Where(p => p.ActiveTrackersCount > 0 && p.NextCrawlAt != null && !p.IsDelisted) // removed from the platform → crawling stopped
                .Select(p => new { p.ProductId, p.NextCrawlAt, NeedsGallery = p.ImageUrls == null })
                .ToListAsync(cancellationToken);

            // Products that never had gallery images (added before this feature) count as due right away so they are filled once;
            // sorted AFTER products that are really due so price updates are not delayed.
            var dueIds = schedule
                .Where(s => s.NextCrawlAt <= now || s.NeedsGallery)
                .OrderBy(s => s.NextCrawlAt <= now ? 0 : 1)
                .ThenBy(s => s.NextCrawlAt)
                .Take(take)
                .Select(s => s.ProductId)
                .ToList();

            if (dueIds.Count == 0) return new List<Product>();

            var products = await _context.Product
                .Where(p => dueIds.Contains(p.ProductId))
                .ToListAsync(cancellationToken);

            return products.OrderBy(p => dueIds.IndexOf(p.ProductId)).ToList();
        }
    }
}