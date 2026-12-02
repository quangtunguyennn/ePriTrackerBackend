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

        var db = context.HttpContext.RequestServices.GetRequiredService<ePriTrackerContext>();
        var user = await db.User.AsNoTracking()
            .Where(u => u.UserId == userId)
            .Select(u => new { u.IsActive, u.CredentialVersion })
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted);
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
