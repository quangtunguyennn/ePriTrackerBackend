using System.Reflection;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Services.Blog;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Authorization;

namespace ePriTrackerBackend.Tests;

public class BlogTests
{
    private static JsonElement Document(string blocks, string extra = "") => JsonDocument.Parse(
        $$"""{"schemaVersion":1,"language":"vi","title":"Điện thoại mới","excerpt":"Mô tả","category":"Laptop","blocks":{{blocks}}{{extra}}}""").RootElement.Clone();

    [Fact]
    public void ValidBlocks_ArePreservedInOrder_AndSlugAndTagsAreNormalized()
    {
        var doc = Document("""[{"type":"image","url":"https://example.com/a.png","alt":"a"},{"type":"heading","level":2,"text":"title"},{"type":"paragraph","text":"text"},{"type":"image","url":"https://example.com/b.png","alt":"b"},{"type":"list","style":"ordered","items":["one"]},{"type":"quote","text":"quote"},{"type":"code","code":"a"}]""",
            ""","tags":[" A  B ","a b","C"]""");
        var result = BlogDocumentValidator.Validate(doc);
        Assert.Equal("dien-thoai-moi", result.Slug);
        using var blocks = JsonDocument.Parse(result.BlocksJson);
        Assert.Equal(new[] { "image", "heading", "paragraph", "image", "list", "quote", "code" },
            blocks.RootElement.EnumerateArray().Select(b => b.GetProperty("type").GetString()).ToArray());
        Assert.Equal(new[] { "A B", "C" }, JsonSerializer.Deserialize<string[]>(result.TagsJson));
    }

    [Theory]
    [InlineData("""[{"type":"image","url":"http://example.com/a","alt":"x"}]""", "blocks[0].url")]
    [InlineData("""[{"type":"image","url":"https://example.com/a"}]""", "blocks[0].alt")]
    [InlineData("""[{"type":"image","assetId":"x","alt":"x"}]""", "blocks[0].assetId")]
    [InlineData("""[{"type":"heading","level":1,"text":"x"}]""", "blocks[0].level")]
    [InlineData("""[{"type":"list","style":"ordered","items":[]}]""", "blocks[0].items")]
    [InlineData("""[{"type":"quote","text":4}]""", "blocks[0].text")]
    [InlineData("""[{"type":"code","code":""}]""", "blocks[0].code")]
    [InlineData("""[{"type":"html","text":"x"}]""", "blocks[0].type")]
    public void InvalidBlocks_ReturnFieldPaths(string blocks, string field)
    {
        var ex = Assert.Throws<BlogValidationException>(() => BlogDocumentValidator.Validate(Document(blocks)));
        Assert.Contains(field, ex.Errors.Keys);
    }

    [Fact]
    public void InvalidVersion_IsRejected()
    {
        var doc = JsonDocument.Parse("""{"schemaVersion":2,"language":"en","title":"x","excerpt":"x","category":"x","blocks":[{"type":"paragraph","text":"x"}]}""").RootElement;
        Assert.Contains("schemaVersion", Assert.Throws<BlogValidationException>(() => BlogDocumentValidator.Validate(doc)).Errors.Keys);
    }

    [Fact]
    public async Task Import_IsDraft_AndPublishingControlsPublicAccess()
    {
        using var db = new TestDb();
        var user = db.AddUser("blog@example.com");
        var service = new BlogService(db.Context);
        await service.CreateCategory("Laptop", default);
        var doc = Document("""[{"type":"paragraph","text":"first"},{"type":"image","url":"https://example.com/1","alt":"one"},{"type":"paragraph","text":"last"}]""", ""","status":"published" """);
        var post = await service.Create(doc, user.UserId, default);
        Assert.Equal("draft", post.Status);
        Assert.Null(await service.GetPublished(post.Slug, default));
        await Assert.ThrowsAsync<BlogConflictException>(() => service.Create(doc, user.UserId, default));
        await service.SetPublished(post.Id, true, default);
        var published = await service.GetPublished(post.Slug, default);
        Assert.NotNull(published);
        Assert.Equal("image", published.Blocks[1].GetProperty("type").GetString());
        await service.SetPublished(post.Id, false, default);
        Assert.Null(await service.GetPublished(post.Slug, default));
    }

    [Fact]
    public void AdminController_RequiresAdminRole()
    {
        Assert.Equal("Admin", typeof(AdminBlogController).GetCustomAttribute<AuthorizeAttribute>()?.Roles);
    }
}
