using System.Security.Claims;
using System.Globalization;
using ePriTrackerBackend.Models.Context;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Services.Auth;

public static class ActiveUserJwtValidation
{
    public const string CredentialVersionClaim = "credential_version";

    public static async Task ValidateAsync(TokenValidatedContext context)
    {
        if (!Guid.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            context.Fail("Invalid session.");
            return;
        }

        var services = context.HttpContext.RequestServices;
        Task<UserSessionState> Load(CancellationToken ct) => services.GetRequiredService<ePriTrackerContext>().User.AsNoTracking()
            .Where(u => u.UserId == userId)
            .Select(u => new UserSessionState(u.IsActive, u.CredentialVersion))
            .FirstOrDefaultAsync(ct);

        // Cached for a few seconds (deactivation and password changes invalidate it at once); without the cache service, read the DB
        var cache = services.GetService<IUserSessionStateCache>();
        var user = cache != null
            ? await cache.GetAsync(userId, Load, context.HttpContext.RequestAborted)
            : await Load(context.HttpContext.RequestAborted);
        if (user?.IsActive != true)
        {
            context.Fail("Account is unavailable.");
            return;
        }

        var versionClaim = context.Principal.FindFirstValue(CredentialVersionClaim);
        if (versionClaim == null)
        {
            if (user.CredentialVersion != 0)
                context.Fail("Invalid session.");
            return;
        }

        if (!int.TryParse(versionClaim, NumberStyles.None, CultureInfo.InvariantCulture, out var tokenVersion)
            || tokenVersion != user.CredentialVersion)
            context.Fail("Invalid session.");
    }
}
