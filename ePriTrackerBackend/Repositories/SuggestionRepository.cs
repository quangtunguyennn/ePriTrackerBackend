using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    public interface ISuggestionRepository
    {
        /// <param name="asTracking">true when these records will be deleted.</param>
        Task<List<SuggestionProduct>> GetByProductIdAsync(Guid productId, bool asTracking = false);
        void AddRange(IEnumerable<SuggestionProduct> suggestions);
        void RemoveRange(IEnumerable<SuggestionProduct> suggestions);

        /// <summary>
        /// Deletes all old suggestions of the products and writes the new ones in ONE dedicated transaction
        /// (saves by itself, does not wait for IUnitOfWork). On error it rolls back and rethrows.
        /// </summary>
        Task ReplaceForProductsAsync(IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<SuggestionProduct> newSuggestions, CancellationToken cancellationToken = default);
    }

    public class SuggestionRepository : ISuggestionRepository
    {
        private readonly ePriTrackerContext _context;

        public SuggestionRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<List<SuggestionProduct>> GetByProductIdAsync(Guid productId, bool asTracking = false)
        {
            var query = asTracking ? _context.SuggestionProduct : _context.SuggestionProduct.AsNoTracking();
            return query.Where(s => s.ProductId == productId).ToListAsync();
        }

        public void AddRange(IEnumerable<SuggestionProduct> suggestions) => _context.SuggestionProduct.AddRange(suggestions);

        public void RemoveRange(IEnumerable<SuggestionProduct> suggestions) => _context.SuggestionProduct.RemoveRange(suggestions);

        public async Task ReplaceForProductsAsync(IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<SuggestionProduct> newSuggestions, CancellationToken cancellationToken = default)
        {
            // Local transaction for this batch (releases locks quickly)
            using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

            try
            {
                // Bulk delete directly in the DB with EF Core 7+ ExecuteDeleteAsync
                await _context.SuggestionProduct
                    .Where(s => productIds.Contains(s.ProductId))
                    .ExecuteDeleteAsync(cancellationToken);

                if (newSuggestions.Any())
                {
                    await _context.SuggestionProduct.AddRangeAsync(newSuggestions, cancellationToken);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }
    }
}
