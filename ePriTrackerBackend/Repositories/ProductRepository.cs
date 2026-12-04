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

        // BỔ SUNG PHƯƠNG THỨC NÀY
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
            // Lọc/sắp theo NextCrawlAt trong bộ nhớ (SQLite của test không so sánh được DateTimeOffset); chỉ đọc Id + hạn
            // nên nhẹ, rồi mới nạp đủ cột (kể cả mô tả dài) cho đúng số sản phẩm cần cào.
            var schedule = await _context.Product
                .AsNoTracking()
                .Where(p => p.ActiveTrackersCount > 0 && p.NextCrawlAt != null && !p.IsDelisted) // đã gỡ khỏi sàn → ngưng cào
                .Select(p => new { p.ProductId, p.NextCrawlAt, NeedsGallery = p.ImageUrls == null })
                .ToListAsync(cancellationToken);

            // Sản phẩm chưa từng có ảnh gallery (thêm trước khi có tính năng này) coi như đến hạn ngay để bổ sung một lần;
            // xếp SAU các sản phẩm thật sự tới lịch để không làm chậm cập nhật giá.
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