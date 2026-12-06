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

        public async Task<int> RecountTrackersAsync(Guid productId)
        {
            await _context.Product
                .Where(p => p.ProductId == productId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ActiveTrackersCount,
                    p => _context.Item.Count(i => i.ProductId == p.ProductId)));

            return await _context.Product
                .Where(p => p.ProductId == productId)
                .Select(p => p.ActiveTrackersCount)
                .FirstOrDefaultAsync();
        }

        public Task ActivateCrawlingAsync(Guid productId, DateTimeOffset now)
            => _context.Product
                .Where(p => p.ProductId == productId && (p.NextCrawlAt == null || p.CurrentTier == 4))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.NextCrawlAt, now)
                    .SetProperty(p => p.CurrentTier, 3)
                    .SetProperty(p => p.CrawlIntervalMinutes, 1440));

        public async Task RaiseMaxTargetPriceAsync(Guid productId, decimal targetPrice)
        {
            // Compare-and-set on the value just read (only "=" in SQL – SQLite used by the tests cannot compare decimals):
            // another user changed it in between → 0 rows → read again and retry.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var current = await _context.Product.AsNoTracking()
                    .Where(p => p.ProductId == productId)
                    .Select(p => new { p.MaxTargetPrice })
                    .FirstOrDefaultAsync();
                if (current == null || (current.MaxTargetPrice.HasValue && current.MaxTargetPrice.Value >= targetPrice)) return;

                var expected = current.MaxTargetPrice;
                int updated = await _context.Product
                    .Where(p => p.ProductId == productId && p.MaxTargetPrice == expected)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.MaxTargetPrice, targetPrice));
                if (updated > 0) return;
            }
        }

        public async Task<bool> DeactivateIfUntrackedAsync(Guid productId, DateTimeOffset now)
        {
            var nextCrawl = now.AddDays(30);
            return await _context.Product
                .Where(p => p.ProductId == productId && !_context.Item.Any(i => i.ProductId == p.ProductId))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ActiveTrackersCount, 0)
                    .SetProperty(p => p.CurrentTier, 4)
                    .SetProperty(p => p.CrawlIntervalMinutes, 43200)
                    .SetProperty(p => p.NextCrawlAt, nextCrawl)
                    .SetProperty(p => p.MaxTargetPrice, (decimal?)null)) > 0;
        }

        public Task CrawlNowIfMaxTargetAsync(Guid productId, decimal removedTargetPrice, DateTimeOffset now)
            => _context.Product
                .Where(p => p.ProductId == productId && p.MaxTargetPrice == removedTargetPrice)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.NextCrawlAt, now));
    }
}