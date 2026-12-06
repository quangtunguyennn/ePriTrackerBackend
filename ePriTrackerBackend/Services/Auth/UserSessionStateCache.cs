using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.Auth
{
    /// <summary>What <see cref="ActiveUserJwtValidation"/> needs to accept a token: the account is active and the token's credential version is current.</summary>
    public sealed record UserSessionState(bool? IsActive, int CredentialVersion);

    /// <summary>
    /// Short cache of <see cref="UserSessionState"/> so that every signed-in request does not run a database query just to
    /// re-check the account. Changes that must take effect at once (account deactivated, password changed) call
    /// <see cref="Invalidate"/>; anything else is picked up within <see cref="Lifetime"/>.
    /// </summary>
    public interface IUserSessionStateCache
    {
        /// <summary>Cached state, or <paramref name="load"/> (null = no such user) when missing or expired.</summary>
        Task<UserSessionState> GetAsync(Guid userId, Func<CancellationToken, Task<UserSessionState>> load, CancellationToken cancellationToken);

        void Invalidate(Guid userId);
    }

    public sealed class UserSessionStateCache : IUserSessionStateCache
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);   // deactivation / password change invalidate at once; this bounds changes made outside the app

        private readonly IMemoryCache _cache;

        public UserSessionStateCache(IMemoryCache cache) => _cache = cache ?? throw new ArgumentNullException(nameof(cache));

        private static string Key(Guid userId) => $"UserSessionState:{userId}";

        // Holder so that "no such user" (null) is cached too
        private sealed record Entry(UserSessionState State);

        public async Task<UserSessionState> GetAsync(Guid userId, Func<CancellationToken, Task<UserSessionState>> load, CancellationToken cancellationToken)
        {
            if (_cache.TryGetValue(Key(userId), out Entry cached)) return cached.State;

            var state = await load(cancellationToken);
            _cache.Set(Key(userId), new Entry(state), Lifetime);
            return state;
        }

        public void Invalidate(Guid userId) => _cache.Remove(Key(userId));
    }
}
