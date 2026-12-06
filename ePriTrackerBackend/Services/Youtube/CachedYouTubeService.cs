using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.YouTube
{
    /// <summary>
    /// Caches review videos per product name (decorator around <see cref="YouTubeService"/>).
    /// Every YouTube search costs 100 units of the free 10,000 units/day quota – about 100 searches a day – so without a cache
    /// the quota would run out after ~100 detail page views and every user would lose the video section.
    /// Review videos of a product rarely change, so they are kept for <see cref="Lifetime"/>. Errors are not cached
    /// (the caller shows its error state and the next visit tries again).
    /// </summary>
    public sealed class CachedYouTubeService : IYouTubeService
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromDays(3);

        private readonly IYouTubeService _inner;
        private readonly IMemoryCache _cache;

        public CachedYouTubeService(IYouTubeService inner, IMemoryCache cache)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        }

        public static string CacheKey(string productName, int maxResults)
            => $"YouTubeReviews:{maxResults}:{(productName ?? "").Trim().ToLowerInvariant()}";

        public async Task<List<YouTubeVideoDto>> GetReviewVideosAsync(string productName, int maxResults = 3)
        {
            if (string.IsNullOrWhiteSpace(productName)) return new List<YouTubeVideoDto>();

            string key = CacheKey(productName, maxResults);
            if (_cache.TryGetValue(key, out List<YouTubeVideoDto> cached))
                return new List<YouTubeVideoDto>(cached);   // copy: callers must not change the cached list

            var videos = await _inner.GetReviewVideosAsync(productName, maxResults);
            if (_inner is not YouTubeService youTube || youTube.IsConfigured)   // without an API key the empty result says nothing about the product
                _cache.Set(key, new List<YouTubeVideoDto>(videos), Lifetime);
            return videos;
        }
    }
}
