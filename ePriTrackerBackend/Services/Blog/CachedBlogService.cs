using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.Blog;

/// <summary>
/// Caches the PUBLIC blog reads (published list pages and published posts by slug) for <see cref="Lifetime"/> – decorator around
/// <see cref="BlogService"/>. Admin reads (drafts, by id) always go to the database.
/// Every write (create, update, publish/unpublish, new category) drops all cached blog entries at once by moving to a new
/// cache generation, so readers never see an outdated post after an Admin change.
/// </summary>
public sealed class CachedBlogService(BlogService inner, IMemoryCache cache) : IBlogService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);   // every write drops the cache at once – this only bounds changes made outside the app

    // Part of every key: incrementing it makes all older entries unreachable (they expire on their own)
    private static long _generation;

    private static string Key(string part) => $"Blog:{Interlocked.Read(ref _generation)}:{part}";

    /// <summary>Drops every cached public blog read.</summary>
    public static void InvalidateAll() => Interlocked.Increment(ref _generation);

    // Holder so that "not found" (null) is cached too
    private sealed record Entry<T>(T Value);

    private async Task<T> GetOrLoad<T>(string part, Func<Task<T>> load)
    {
        string key = Key(part);
        if (cache.TryGetValue(key, out Entry<T> cached)) return cached.Value;
        T value = await load();
        cache.Set(key, new Entry<T>(value), Lifetime);
        return value;
    }

    public Task<IReadOnlyList<BlogCategoryResponse>> Categories(CancellationToken ct)
        => GetOrLoad("categories", () => inner.Categories(ct));

    public Task<BlogPageResponse> List(string status, int page, bool publicOnly, CancellationToken ct)
        => publicOnly ? GetOrLoad($"public-page:{page}", () => inner.List(status, page, true, ct)) : inner.List(status, page, false, ct);

    public Task<BlogPostResponse> GetPublished(string slug, CancellationToken ct)
        => GetOrLoad($"post:{(slug ?? "").ToLowerInvariant()}", () => inner.GetPublished(slug, ct));

    public Task<BlogPostResponse> Get(Guid id, CancellationToken ct) => inner.Get(id, ct);

    public Task Validate(JsonElement body, CancellationToken ct) => inner.Validate(body, ct);

    public async Task<BlogCategoryResponse> CreateCategory(string name, CancellationToken ct)
    {
        var result = await inner.CreateCategory(name, ct);
        InvalidateAll();
        return result;
    }

    public async Task<BlogPostResponse> Create(JsonElement body, Guid userId, CancellationToken ct)
    {
        var result = await inner.Create(body, userId, ct);
        InvalidateAll();
        return result;
    }

    public async Task<BlogPostResponse> Update(Guid id, JsonElement body, CancellationToken ct)
    {
        var result = await inner.Update(id, body, ct);
        InvalidateAll();
        return result;
    }

    public async Task<BlogPostResponse> SetPublished(Guid id, bool published, CancellationToken ct)
    {
        var result = await inner.SetPublished(id, published, ct);
        InvalidateAll();
        return result;
    }
}
