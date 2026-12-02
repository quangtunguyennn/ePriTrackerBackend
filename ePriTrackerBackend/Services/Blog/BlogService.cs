using System.Text.Json;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Services.Blog;

/// <summary>A blog category.</summary>
public sealed record BlogCategoryResponse(Guid Id, string Name);
/// <summary>A blog article and its ordered content blocks.</summary>
public sealed record BlogPostResponse(Guid Id, int SchemaVersion, string Title, string Slug, string Excerpt,
    string Language, BlogCategoryResponse Category, JsonElement Tags, JsonElement? CoverImage, JsonElement Blocks,
    string Status, Guid CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? PublishedAt);
/// <summary>A paginated collection of blog articles.</summary>
public sealed record BlogPageResponse(IReadOnlyList<BlogPostResponse> Items, int Page, int PageSize, int Total);
/// <summary>Category creation request.</summary>
public sealed record CreateBlogCategoryRequest(string Name);

public sealed class BlogConflictException : Exception { }

public interface IBlogService
{
    Task<IReadOnlyList<BlogCategoryResponse>> Categories(CancellationToken ct);
    Task<BlogCategoryResponse> CreateCategory(string name, CancellationToken ct);
    Task<BlogPageResponse> List(string status, int page, bool publicOnly, CancellationToken ct);
    Task<BlogPostResponse> Get(Guid id, CancellationToken ct);
    Task<BlogPostResponse> GetPublished(string slug, CancellationToken ct);
    Task Validate(JsonElement body, CancellationToken ct);
    Task<BlogPostResponse> Create(JsonElement body, Guid userId, CancellationToken ct);
    Task<BlogPostResponse> Update(Guid id, JsonElement body, CancellationToken ct);
    Task<BlogPostResponse> SetPublished(Guid id, bool published, CancellationToken ct);
}

public sealed class BlogService(ePriTrackerContext db) : IBlogService
{
    private static BlogPostResponse Map(BlogPost p) => new(p.Id, 1, p.Title, p.Slug, p.Excerpt, p.Language,
        new(p.Category.Id, p.Category.Name), JsonSerializer.Deserialize<JsonElement>(p.TagsJson),
        p.CoverJson == null ? null : JsonSerializer.Deserialize<JsonElement>(p.CoverJson),
        JsonSerializer.Deserialize<JsonElement>(p.BlocksJson), p.Status, p.CreatedBy, p.CreatedAt, p.UpdatedAt, p.PublishedAt);

    public async Task<IReadOnlyList<BlogCategoryResponse>> Categories(CancellationToken ct) =>
        await db.BlogCategory.AsNoTracking().OrderBy(c => c.Name).Select(c => new BlogCategoryResponse(c.Id, c.Name)).ToListAsync(ct);

    public async Task<BlogCategoryResponse> CreateCategory(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
            throw new BlogValidationException(new() { ["name"] = new[] { "Name must contain 1 to 100 characters." } });
        name = name.Trim();
        if (await db.BlogCategory.AnyAsync(c => c.Name == name, ct)) throw new BlogConflictException();
        var category = new BlogCategory { Id = Guid.NewGuid(), Name = name };
        db.BlogCategory.Add(category);
        await Save(ct);
        return new(category.Id, category.Name);
    }

    public async Task<BlogPageResponse> List(string status, int page, bool publicOnly, CancellationToken ct)
    {
        if (page < 1 || page > 100000) throw new BlogValidationException(new() { ["page"] = new[] { "Page must be between 1 and 100000." } });
        if (!publicOnly && status != null && status != "draft" && status != "published")
            throw new BlogValidationException(new() { ["status"] = new[] { "Must be draft or published." } });
        var query = db.BlogPost.AsNoTracking().Include(p => p.Category).AsQueryable();
        if (publicOnly) query = query.Where(p => p.Status == "published");
        else if (status != null) query = query.Where(p => p.Status == status);
        var count = await query.CountAsync(ct);
        var posts = await query.OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id).Skip((page - 1) * 20).Take(20).ToListAsync(ct);
        return new(posts.Select(Map).ToList(), page, 20, count);
    }

    public async Task<BlogPostResponse> Get(Guid id, CancellationToken ct)
    {
        var p = await db.BlogPost.AsNoTracking().Include(p => p.Category).SingleOrDefaultAsync(p => p.Id == id, ct);
        return p == null ? null : Map(p);
    }

    public async Task<BlogPostResponse> GetPublished(string slug, CancellationToken ct)
    {
        var p = await db.BlogPost.AsNoTracking().Include(p => p.Category)
            .SingleOrDefaultAsync(p => p.Slug == slug && p.Status == "published", ct);
        return p == null ? null : Map(p);
    }

    private async Task<BlogCategory> FindCategory(string value, CancellationToken ct)
    {
        var category = Guid.TryParse(value, out var id)
            ? await db.BlogCategory.SingleOrDefaultAsync(c => c.Id == id, ct)
            : await db.BlogCategory.SingleOrDefaultAsync(c => c.Name == value, ct);
        if (category == null) throw new BlogValidationException(new() { ["category"] = new[] { "Category does not exist." } });
        return category;
    }

    private static void Apply(BlogPost p, BlogDocument d, BlogCategory category)
    {
        p.Title = d.Title; p.Slug = d.Slug; p.Excerpt = d.Excerpt; p.Language = d.Language;
        p.Category = category; p.TagsJson = d.TagsJson; p.CoverJson = d.CoverJson; p.BlocksJson = d.BlocksJson;
        p.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public async Task Validate(JsonElement body, CancellationToken ct)
    {
        var document = BlogDocumentValidator.Validate(body);
        await FindCategory(document.Category, ct);
    }

    public async Task<BlogPostResponse> Create(JsonElement body, Guid userId, CancellationToken ct)
    {
        var document = BlogDocumentValidator.Validate(body);
        var category = await FindCategory(document.Category, ct);
        if (await db.BlogPost.AnyAsync(p => p.Slug == document.Slug, ct)) throw new BlogConflictException();
        var post = new BlogPost { Id = Guid.NewGuid(), CreatedBy = userId, CreatedAt = DateTimeOffset.UtcNow, Status = "draft" };
        Apply(post, document, category);
        db.BlogPost.Add(post);
        await Save(ct);
        return Map(post);
    }

    public async Task<BlogPostResponse> Update(Guid id, JsonElement body, CancellationToken ct)
    {
        var post = await db.BlogPost.Include(p => p.Category).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (post == null) return null;
        var document = BlogDocumentValidator.Validate(body);
        var category = await FindCategory(document.Category, ct);
        if (await db.BlogPost.AnyAsync(p => p.Slug == document.Slug && p.Id != id, ct)) throw new BlogConflictException();
        Apply(post, document, category);
        await Save(ct);
        return Map(post);
    }

    public async Task<BlogPostResponse> SetPublished(Guid id, bool published, CancellationToken ct)
    {
        var post = await db.BlogPost.Include(p => p.Category).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (post == null) return null;
        if (post.Status != (published ? "published" : "draft"))
        {
            post.Status = published ? "published" : "draft";
            post.UpdatedAt = DateTimeOffset.UtcNow;
            post.PublishedAt = published ? post.UpdatedAt : null;
            await Save(ct);
        }
        return Map(post);
    }

    private async Task Save(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
        {
            throw new BlogConflictException();
        }
    }
}
