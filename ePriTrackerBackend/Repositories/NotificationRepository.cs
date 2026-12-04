using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    public interface INotificationRepository
    {
        /// <summary>Every notification of one user (no change tracking). Sorting/paging happens above (the test SQLite cannot compare DateTimeOffset).</summary>
        Task<List<Notification>> GetForUserAsync(Guid userId, CancellationToken cancellationToken = default);

        Task<int> CountUnreadAsync(Guid userId, CancellationToken cancellationToken = default);

        /// <summary>A notification of exactly this user (tracked for editing); null if missing or owned by someone else.</summary>
        Task<Notification> FindForUserAsync(Guid notificationId, Guid userId, CancellationToken cancellationToken = default);

        /// <returns>Number of notifications just marked as read.</returns>
        Task<int> MarkAllReadAsync(Guid userId, CancellationToken cancellationToken = default);

        /// <summary>Products this user tracks – to know which notifications can still open the product page.</summary>
        Task<HashSet<Guid>> GetTrackedProductIdsAsync(Guid userId, CancellationToken cancellationToken = default);
    }

    public class NotificationRepository : INotificationRepository
    {
        private readonly ePriTrackerContext _context;

        public NotificationRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<List<Notification>> GetForUserAsync(Guid userId, CancellationToken cancellationToken = default)
            => _context.Notification.AsNoTracking().Where(n => n.UserId == userId).ToListAsync(cancellationToken);

        public Task<int> CountUnreadAsync(Guid userId, CancellationToken cancellationToken = default)
            => _context.Notification.CountAsync(n => n.UserId == userId && !n.IsRead, cancellationToken);

        public Task<Notification> FindForUserAsync(Guid notificationId, Guid userId, CancellationToken cancellationToken = default)
            => _context.Notification.FirstOrDefaultAsync(n => n.NotificationId == notificationId && n.UserId == userId, cancellationToken);

        public Task<int> MarkAllReadAsync(Guid userId, CancellationToken cancellationToken = default)
            => _context.Notification
                .Where(n => n.UserId == userId && !n.IsRead)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true), cancellationToken);

        public async Task<HashSet<Guid>> GetTrackedProductIdsAsync(Guid userId, CancellationToken cancellationToken = default)
            => (await _context.Item.AsNoTracking().Where(i => i.UserId == userId).Select(i => i.ProductId).ToListAsync(cancellationToken)).ToHashSet();
    }
}
