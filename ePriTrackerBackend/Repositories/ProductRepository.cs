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

        public async Task RefreshMaxTargetPriceAsync(Guid productId)
        {
            // Compare-and-set on the value just read (only "=" in SQL – SQLite used by the tests cannot compare or aggregate decimals,
            // so the highest target is computed here): another request changed it in between → 0 rows → read both again and retry.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var current = await _context.Product.AsNoTracking()
                    .Where(p => p.ProductId == productId)
                    .Select(p => new { p.MaxTargetPrice })
                    .FirstOrDefaultAsync();
                if (current == null) return;

                var targets = await _context.Item.AsNoTracking()
                    .Where(i => i.ProductId == productId && i.TargetPrice != null)
                    .Select(i => i.TargetPrice)
                    .ToListAsync();
                decimal? highest = targets.Where(t => t > 0).Max(); // nobody set a target → null
                if (highest == current.MaxTargetPrice) return;

                var expected = current.MaxTargetPrice;
                int updated = await _context.Product
                    .Where(p => p.ProductId == productId && p.MaxTargetPrice == expected)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.MaxTargetPrice, highest));
                if (updated > 0) return;
            }
        }

        public async Task<bool> StopCrawlingIfUntrackedAsync(Guid productId)
            => await _context.Product
                .Where(p => p.ProductId == productId && !_context.Item.Any(i => i.ProductId == p.ProductId))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ActiveTrackersCount, 0)
                    .SetProperty(p => p.CurrentTier, 4)
                    .SetProperty(p => p.CrawlIntervalMinutes, 0)
                    .SetProperty(p => p.NextCrawlAt, (DateTimeOffset?)null)
                    .SetProperty(p => p.MaxTargetPrice, (decimal?)null)) > 0;

        public Task SetScheduleAsync(Guid productId, int tier, int intervalMinutes, DateTimeOffset? nextCrawlAt)
            => _context.Product
                .Where(p => p.ProductId == productId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.CurrentTier, tier)
                    .SetProperty(p => p.CrawlIntervalMinutes, intervalMinutes)
                    .SetProperty(p => p.NextCrawlAt, nextCrawlAt));

        public Task<List<SaleCheckCandidate>> GetScheduledByLinksAsync(IReadOnlyCollection<string> productLinks, CancellationToken cancellationToken = default)
        {
            if (productLinks == null || productLinks.Count == 0) return Task.FromResult(new List<SaleCheckCandidate>());
            var links = productLinks.ToList();
            return _context.Product.AsNoTracking()
                .Where(p => links.Contains(p.ProductLink) && p.ActiveTrackersCount > 0 && !p.IsDelisted && p.NextCrawlAt != null)
                .Select(p => new SaleCheckCandidate(p.ProductId, p.ProductLink, p.LatestPrice, p.NextCrawlAt, p.LastCheckedAt))
                .ToListAsync(cancellationToken);
        }

        public Task<int> MarkDueAsync(IReadOnlyCollection<Guid> productIds, DateTimeOffset when, CancellationToken cancellationToken = default)
        {
            if (productIds == null || productIds.Count == 0) return Task.FromResult(0);
            var ids = productIds.ToList();
            return _context.Product
                .Where(p => ids.Contains(p.ProductId))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.NextCrawlAt, when), cancellationToken);
        }
    }
}