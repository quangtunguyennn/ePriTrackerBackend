using System.Text.Json;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Blog;
using ePriTrackerBackend.Services.YouTube;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>In-memory caches added to keep the system stable as users grow: YouTube reviews, account status checks, public blog reads.</summary>
    public class CachingTests : IDisposable
    {
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        public void Dispose() => _cache.Dispose();

        private sealed class CountingYouTube : IYouTubeService
        {
            public int Calls;
            public bool Fail;
            public Task<List<YouTubeVideoDto>> GetReviewVideosAsync(string productName, int maxResults = 3)
            {
                Calls++;
                if (Fail) throw new InvalidOperationException("quota exceeded");
                return Task.FromResult(new List<YouTubeVideoDto> { new() { VideoId = "v1", Title = productName } });
            }
        }

        [Fact]
        public async Task YouTubeReviews_CachedPerProductName()
        {
            var inner = new CountingYouTube();
            var service = new CachedYouTubeService(inner, _cache);

            var first = await service.GetReviewVideosAsync("iPhone 15");
            first.Clear();                                                     // callers cannot damage the cached list
            Assert.Single(await service.GetReviewVideosAsync(" IPHONE 15 "));  // same product (case / spaces ignored)
            Assert.Single(await service.GetReviewVideosAsync("Galaxy S24"));

            Assert.Equal(2, inner.Calls);
        }

        [Fact]
        public async Task YouTubeErrors_AreNotCached()
        {
            var inner = new CountingYouTube { Fail = true };
            var service = new CachedYouTubeService(inner, _cache);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetReviewVideosAsync("iPhone 15"));
            inner.Fail = false;
            Assert.Single(await service.GetReviewVideosAsync("iPhone 15"));
            Assert.Equal(2, inner.Calls);
        }

        [Fact]
        public async Task UserSessionState_CachedUntilInvalidated()
        {
            var cache = new UserSessionStateCache(_cache);
            var userId = Guid.NewGuid();
            var loads = 0;
            var state = new UserSessionState(true, 0);
            Task<UserSessionState> Load(CancellationToken _) { loads++; return Task.FromResult(state); }

            Assert.Equal(state, await cache.GetAsync(userId, Load, default));
            state = new UserSessionState(false, 0);                            // account deactivated in the DB
            Assert.True((await cache.GetAsync(userId, Load, default)).IsActive);  // still cached
            cache.Invalidate(userId);                                         // what DeactivateAsync / password change call
            Assert.False((await cache.GetAsync(userId, Load, default)).IsActive);
            Assert.Equal(2, loads);
        }

        [Fact]
        public async Task UnknownUser_IsCachedToo()
        {
            var cache = new UserSessionStateCache(_cache);
            var loads = 0;
            Task<UserSessionState> Load(CancellationToken _) { loads++; return Task.FromResult<UserSessionState>(null!); }

            Assert.Null(await cache.GetAsync(Guid.Empty, Load, default));
            Assert.Null(await cache.GetAsync(Guid.Empty, Load, default));
            Assert.Equal(1, loads);
        }

        private static JsonElement BlogDocument(string slug) => JsonDocument.Parse(
            $$"""{"schemaVersion":1,"language":"en","title":"Best laptops","slug":"{{slug}}","excerpt":"x","category":"Laptop","tags":[],"blocks":[{"type":"paragraph","text":"first"}]}""").RootElement;

        [Fact]
        public async Task PublicBlogPost_CachedAndDroppedOnEveryWrite()   // (list pages use the same cache; their query cannot run on the test SQLite)
        {
            using var db = new TestDb();
            var user = db.AddUser("blog@example.com");
            var blog = new CachedBlogService(new BlogService(db.Context), _cache);
            await blog.CreateCategory("Laptop", default);
            var post = await blog.Create(BlogDocument("best-laptops-cache"), user.UserId, default);

            Assert.Null(await blog.GetPublished(post.Slug, default));         // draft: not public (cached as "not found")
            await blog.SetPublished(post.Id, true, default);                  // write → cache dropped
            Assert.NotNull(await blog.GetPublished(post.Slug, default));

            // Changed behind the service's back: the cached public reads stay the same
            db.Context.BlogPost.Single(p => p.Id == post.Id).Status = "draft";
            await db.Context.SaveChangesAsync();
            Assert.NotNull(await blog.GetPublished(post.Slug, default));

            await blog.SetPublished(post.Id, false, default);                 // through the service → dropped
            Assert.Null(await blog.GetPublished(post.Slug, default));
        }
    }
}
