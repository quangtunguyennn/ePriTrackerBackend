using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Auth;

namespace ePriTrackerBackend.Services.Admin;

/// <summary>Account information visible to an administrator.</summary>
public sealed record AdminUserResponse(Guid Id, string FirstName, string LastName, string Email,
    bool? IsActive, bool EmailVerified, IReadOnlyList<string> Roles);
/// <summary>A page of accounts, including inactive accounts.</summary>
public sealed record AdminUserListResponse(IReadOnlyList<AdminUserResponse> Items, int Page, int PageSize, int Total);

public enum DeactivateUserResult { Success, NotFound, ProtectedAdmin }

public interface IAdminUserService
{
    Task<AdminUserListResponse> ListAsync(string search, int page, CancellationToken ct);
    Task<DeactivateUserResult> DeactivateAsync(Guid id, CancellationToken ct);
}

public sealed class AdminUserService(IAdminUserRepository users, NotificationConnectionRegistry connections,
    IUserSessionStateCache sessionStates = null) : IAdminUserService
{
    private const int PageSize = 20;

    public async Task<AdminUserListResponse> ListAsync(string search, int page, CancellationToken ct)
    {
        var (rows, total) = await users.SearchAsync(search, page, PageSize, ct);
        if (rows.Count == 0) return new(Array.Empty<AdminUserResponse>(), page, PageSize, total);
        var roles = await users.GetRolesAsync(rows.Select(u => u.Id).ToArray(), ct);
        var items = rows.Select(u => new AdminUserResponse(u.Id, u.FirstName, u.LastName, u.Email, u.IsActive,
            u.EmailVerified, roles.Where(r => r.UserId == u.Id).Select(r => r.Role).OrderBy(r => r).ToArray())).ToArray();
        return new(items, page, PageSize, total);
    }

    public async Task<DeactivateUserResult> DeactivateAsync(Guid id, CancellationToken ct)
    {
        var changed = await users.DeactivateNonAdminAsync(id, ct);
        if (changed == 0)
            return await users.ExistsAsync(id, ct) ? DeactivateUserResult.ProtectedAdmin : DeactivateUserResult.NotFound;
        sessionStates?.Invalidate(id);   // the deactivated account's tokens stop working on the very next request
        connections.AbortUser(id);
        return DeactivateUserResult.Success;
    }
}
