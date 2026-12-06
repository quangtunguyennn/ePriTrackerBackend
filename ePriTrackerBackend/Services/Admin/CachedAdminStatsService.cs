using ePriTrackerBackend.Models.DTOs;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.Admin
{
    /// <summary>
    /// The statistics tab runs several aggregate queries over users, products, notifications and price history. They are kept for
    /// <see cref="Lifetime"/> so several Admins (or quick reloads) share one computation; the figures are daily trends, a few seconds old is fine.
    /// </summary>
    public sealed class CachedAdminStatsService : IAdminStatsService
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
        private const string CacheKey = "AdminStats";

        private readonly AdminStatsService _inner;
        private readonly IMemoryCache _cache;

        public CachedAdminStatsService(AdminStatsService inner, IMemoryCache cache)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        }

        public async Task<AdminStatsDTO> GetStatsAsync(CancellationToken cancellationToken = default)
        {
            if (_cache.TryGetValue(CacheKey, out AdminStatsDTO cached)) return cached;
            var stats = await _inner.GetStatsAsync(cancellationToken);
            _cache.Set(CacheKey, stats, Lifetime);
            return stats;
        }
    }
}
