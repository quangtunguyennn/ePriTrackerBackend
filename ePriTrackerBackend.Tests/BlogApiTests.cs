using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Blog;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Tests;

public class BlogApiTests
{
    private sealed class SqliteBlogContext(DbContextOptions<ePriTrackerContext> options) : ePriTrackerContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<BlogPost>().Property(p => p.CreatedAt).HasConversion<long>();
        }
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Test-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Request.Headers["Test-User"].ToString()),
                new Claim(ClaimTypes.Role, role.ToString())
            }, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }

    [Fact]
    public async Task AdminApi_EnforcesRole_AndControlsPublication()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlite(connection).Options;
        using var db = new SqliteBlogContext(options);
        await db.Database.EnsureCreatedAsync();
        var user = new User { UserId = Guid.NewGuid(), FirstName = "Test", LastName = "User", Email = "api-blog@example.com", Password = "x" };
        db.User.Add(user);
        await db.SaveChangesAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ePriTrackerContext>(db);
        builder.Services.AddScoped<IBlogService, BlogService>();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminBlogController).Assembly);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var body = new
        {
            schemaVersion = 1, language = "en", title = "API test", excerpt = "Description",
            category = "Laptop", status = "published",
            blocks = new object[] { new { type = "paragraph", text = "one" }, new { type = "image", url = "https://example.com/a.png", alt = "a" } }
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/admin/blog/import", body)).StatusCode);
        client.DefaultRequestHeaders.Add("Test-User", user.UserId.ToString());
        client.DefaultRequestHeaders.Add("Test-Role", "User");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/blog/import", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/admin/blog/{Guid.NewGuid()}/publish", null)).StatusCode);
        client.DefaultRequestHeaders.Remove("Test-Role");
        client.DefaultRequestHeaders.Add("Test-Role", "Admin");
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/admin/blog/categories", new { name = "Laptop" })).StatusCode);
        var malformed = await client.PostAsync("/api/admin/blog/import", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var invalid = await client.PostAsJsonAsync("/api/admin/blog/validate", new
        {
            schemaVersion = 1, language = "en", title = "Invalid", excerpt = "Description",
            category = "Laptop", blocks = new[] { new { type = "image", url = "https://example.com/image.png" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var errors = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        Assert.True(errors.RootElement.GetProperty("errors").TryGetProperty("blocks[0].alt", out _));
        var created = await client.PostAsJsonAsync("/api/admin/blog/import", body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var slug = json.RootElement.GetProperty("slug").GetString();
        Assert.Equal("draft", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/admin/blog/import", body)).StatusCode);
        using (var draftList = JsonDocument.Parse(await client.GetStringAsync("/api/blog")))
            Assert.Empty(draftList.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/blog/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/admin/blog/{id}/publish", null)).StatusCode);
        using (var publishedList = JsonDocument.Parse(await client.GetStringAsync("/api/blog")))
            Assert.Single(publishedList.RootElement.GetProperty("items").EnumerateArray());
        var published = await client.GetAsync($"/api/blog/{slug}");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        using var publicJson = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        Assert.Equal("image", publicJson.RootElement.GetProperty("blocks")[1].GetProperty("type").GetString());
        Assert.False(publicJson.RootElement.TryGetProperty("createdBy", out _));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/admin/blog/{id}/unpublish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/blog/{slug}")).StatusCode);
        using (var unpublishedList = JsonDocument.Parse(await client.GetStringAsync("/api/blog")))
            Assert.Empty(unpublishedList.RootElement.GetProperty("items").EnumerateArray());
    }
}
