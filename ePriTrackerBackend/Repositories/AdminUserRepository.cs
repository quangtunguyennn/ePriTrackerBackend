using ePriTrackerBackend.Models.Context;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories;

public sealed record AdminUserRow(Guid Id, string FirstName, string LastName, string Email, bool? IsActive, bool EmailVerified);
public sealed record AdminUserRoleRow(Guid UserId, string Role);

public interface IAdminUserRepository
{
    Task<(List<AdminUserRow> Users, int Total)> SearchAsync(string search, int page, int pageSize, CancellationToken ct);
    Task<List<AdminUserRoleRow>> GetRolesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);
    Task<int> DeactivateNonAdminAsync(Guid id, CancellationToken ct);
    Task<bool> ExistsAsync(Guid id, CancellationToken ct);
}

public sealed class AdminUserRepository(ePriTrackerContext db) : IAdminUserRepository
{
    public async Task<(List<AdminUserRow> Users, int Total)> SearchAsync(string search, int page, int pageSize, CancellationToken ct)
    {
        var query = db.User.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(u => u.FirstName.ToLower().Contains(term) || u.LastName.ToLower().Contains(term)
                || (u.FirstName + " " + u.LastName).ToLower().Contains(term) || u.Email.ToLower().Contains(term));
        }
        var total = await query.CountAsync(ct);
        var users = await query.OrderBy(u => u.FirstName).ThenBy(u => u.LastName).ThenBy(u => u.UserId)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(u => new AdminUserRow(u.UserId, u.FirstName, u.LastName, u.Email, u.IsActive, u.EmailVerified))
            .ToListAsync(ct);
        return (users, total);
    }

    public Task<List<AdminUserRoleRow>> GetRolesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        db.UserRole.AsNoTracking().Where(ur => userIds.Contains(ur.UserId))
            .Join(db.Role.AsNoTracking(), ur => ur.RoleId, role => role.RoleId,
                (ur, role) => new AdminUserRoleRow(ur.UserId, role.RoleName))
            .ToListAsync(ct);

    public Task<int> DeactivateNonAdminAsync(Guid id, CancellationToken ct) =>
        db.User.Where(u => u.UserId == id &&
            !db.UserRole.Where(ur => ur.UserId == u.UserId)
                .Join(db.Role, ur => ur.RoleId, role => role.RoleId, (ur, role) => role.RoleName)
                .Any(name => name == "Admin"))
            .ExecuteUpdateAsync(update => update.SetProperty(u => u.IsActive, (bool?)false), ct);

    public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => db.User.AnyAsync(u => u.UserId == id, ct);
}
