using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace ePriTrackerBackend.Extensions
{
    /// <summary>
    /// "track" rate limit policy: each signed-in user may start at most <see cref="PermitPerMinute"/> track requests a minute
    /// (add product, track deal) – each new link costs requests to the store, and one account must not flood a platform.
    /// Partitioned by user id (fallback: IP), so users behind the same network do not share a quota.
    /// Needs <c>UseRateLimiter()</c> AFTER <c>UseAuthentication()</c>, otherwise the user is not known yet.
    /// </summary>
    public static class TrackRateLimit
    {
        public const string PolicyName = "track";
        public const int PermitPerMinute = 10;

        /// <param name="permitPerMinute">Requests a minute per user; <see cref="PermitPerMinute"/> unless configured otherwise.</param>
        public static RateLimiterOptions AddTrackPolicy(this RateLimiterOptions options, int permitPerMinute = PermitPerMinute)
        {
            int permit = Math.Max(1, permitPerMinute);
            options.AddPolicy(PolicyName, context => RateLimitPartition.GetFixedWindowLimiter(
                PartitionKey(context),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            return options;
        }

        public static string PartitionKey(HttpContext context)
        {
            var userId = context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            return !string.IsNullOrEmpty(userId)
                ? "user:" + userId
                : "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        }
    }
}
