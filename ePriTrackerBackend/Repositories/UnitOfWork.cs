using ePriTrackerBackend.Models.Context;

namespace ePriTrackerBackend.Repositories
{
    /// <summary>
    /// Writes all pending repository changes to the DB in one go.
    /// Repositories share one (scoped) DbContext, so the service decides when to save.
    /// </summary>
    public interface IUnitOfWork
    {
        Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
    }

    public class EfUnitOfWork : IUnitOfWork
    {
        private readonly ePriTrackerContext _context;

        public EfUnitOfWork(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => _context.SaveChangesAsync(cancellationToken);
    }
}
