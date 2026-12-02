using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Admin;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace ePriTrackerBackend.Tests;

public class AdminUserTests
{
    private sealed class RecordingConnection(string id) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }

    [Fact]
    public async Task Search_FindsNamesAndEmail_AndIncludesInactiveAccounts()
    {
        using var db = new TestDb();
        var target = db.AddUser("alice@example.test", "x", "User");
        target.FirstName = "Alice";
        target.LastName = "Smith";
        target.IsActive = false;
        await db.Context.SaveChangesAsync();
        db.AddUser("other@example.test");
        var service = new AdminUserService(new AdminUserRepository(db.Context), new NotificationConnectionRegistry());

        foreach (var term in new[] { "alice", "SMITH", "alice smith", "EXAMPLE.TEST" })
        {
            var result = await service.ListAsync(term, 1, default);
            Assert.Contains(result.Items, user => user.Id == target.UserId && user.IsActive == false && user.Roles.Contains("User"));
        }
        Assert.Empty((await service.ListAsync("missing", 1, default)).Items);
        Assert.Equal(2, (await service.ListAsync(null!, 1, default)).Total);
    }

    [Fact]
    public async Task Deactivate_PreservesAccount_AndNeverDisablesAdmins()
    {
        using var db = new TestDb();
        var user = db.AddUser("user@example.test", "x", "User");
        var admin = db.AddUser("admin@example.test", "x", "Admin");
        var service = new AdminUserService(new AdminUserRepository(db.Context), new NotificationConnectionRegistry());
        Assert.Equal(DeactivateUserResult.ProtectedAdmin, await service.DeactivateAsync(admin.UserId, default));
        Assert.Equal(DeactivateUserResult.NotFound, await service.DeactivateAsync(Guid.NewGuid(), default));
        Assert.Equal(DeactivateUserResult.Success, await service.DeactivateAsync(user.UserId, default));
        using var fresh = db.Fresh();
        Assert.False(fresh.User.Single(u => u.UserId == user.UserId).IsActive);
        Assert.True(fresh.User.Single(u => u.UserId == admin.UserId).IsActive);
        Assert.Single(fresh.UserRole.Where(r => r.UserId == user.UserId));
    }

    [Fact]
    public async Task Deactivate_ClosesAllOfTheUsersRealtimeConnections()
    {
        using var db = new TestDb();
        var user = db.AddUser("connections@example.test");
        var registry = new NotificationConnectionRegistry();
        var first = new RecordingConnection("first");
        var second = new RecordingConnection("second");
        var other = new RecordingConnection("other");
        registry.Add(user.UserId, first);
        registry.Add(user.UserId, second);
        registry.Add(Guid.NewGuid(), other);
        var service = new AdminUserService(new AdminUserRepository(db.Context), registry);
        Assert.Equal(DeactivateUserResult.Success, await service.DeactivateAsync(user.UserId, default));
        Assert.True(first.Aborted);
        Assert.True(second.Aborted);
        Assert.False(other.Aborted);
    }

    [Fact]
    public async Task List_ProvidesStablePagesWithoutOmittingUsers()
    {
        using var db = new TestDb();
        for (var i = 0; i < 21; i++) db.AddUser($"page{i}@example.test");
        var service = new AdminUserService(new AdminUserRepository(db.Context), new NotificationConnectionRegistry());
        var first = await service.ListAsync(null!, 1, default);
        var second = await service.ListAsync(null!, 2, default);
        Assert.Equal(21, first.Total);
        Assert.Equal(20, first.Items.Count);
        Assert.Single(second.Items);
        Assert.Empty(first.Items.Select(u => u.Id).Intersect(second.Items.Select(u => u.Id)));
    }

    [Fact]
    public async Task HttpApi_RequiresAdmin_AndRejectsAnExistingJwtAfterDeactivation()
    {
        const string key = "test-key-for-jwt-signing-at-least-32-bytes-long";
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlite(connection).Options;
        var admin = new User { UserId = Guid.NewGuid(), FirstName = "Admin", LastName = "Tester", Email = "admin@example.test", Password = "x", IsActive = true };
        var user = new User { UserId = Guid.NewGuid(), FirstName = "Alice", LastName = "Smith", Email = "alice@example.test", Password = "x", IsActive = true };
        using (var setup = new ePriTrackerContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            setup.User.AddRange(admin, user);
            var adminRole = new Role { RoleName = "Admin" };
            setup.Role.Add(adminRole);
            await setup.SaveChangesAsync();
            setup.UserRole.Add(new UserRole { Id = Guid.NewGuid(), UserId = admin.UserId, RoleId = adminRole.RoleId });
            await setup.SaveChangesAsync();
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:SecretKey"] = key, ["JwtSettings:Issuer"] = "test", ["JwtSettings:Audience"] = "test"
        }).Build();
        var tokens = new JwtTokenService(config);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<ePriTrackerContext>(o => o.UseSqlite(connection));
        builder.Services.AddScoped<IAdminUserRepository, AdminUserRepository>();
        builder.Services.AddScoped<IAdminUserService, AdminUserService>();
        builder.Services.AddSingleton<NotificationConnectionRegistry>();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = "test", ValidateAudience = true, ValidAudience = "test",
                ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                ValidateLifetime = true
            };
            o.Events = new JwtBearerEvents { OnTokenValidated = ActiveUserJwtValidation.ValidateAsync };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR();
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminUsersController).Assembly);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapGet("/protected", [Authorize] () => "ok");
        app.MapHub<NotificationHub>(NotificationHub.Path);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/users")).StatusCode);
        var userToken = tokens.CreateToken(user, new[] { "User" });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/protected")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/users")).StatusCode);
        using (var credentialUpdate = new ePriTrackerContext(options))
        {
            var storedUser = await credentialUpdate.User.SingleAsync(u => u.UserId == user.UserId);
            storedUser.CredentialVersion++;
            await credentialUpdate.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/protected")).StatusCode);
        user.CredentialVersion++;
        var currentUserToken = tokens.CreateToken(user, new[] { "User" });

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {currentUserToken}");
        using var socketTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var socketUrl = new UriBuilder(client.BaseAddress!) { Scheme = "ws", Path = NotificationHub.Path }.Uri;
        await socket.ConnectAsync(socketUrl, socketTimeout.Token);
        var handshake = Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e");
        await socket.SendAsync(new ArraySegment<byte>(handshake), WebSocketMessageType.Text, true, socketTimeout.Token);
        var buffer = new byte[1024];
        var firstMessage = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), socketTimeout.Token);
        Assert.Equal(WebSocketMessageType.Text, firstMessage.MessageType);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateToken(admin, new[] { "Admin" }));
        var response = await client.GetAsync("/api/admin/users?search=alice%20smith&page=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, result.RootElement.GetProperty("total").GetInt32());
        Assert.False(result.RootElement.GetProperty("items")[0].TryGetProperty("password", out _));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/admin/users/{admin.UserId}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/admin/users/{Guid.NewGuid()}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/admin/users/{user.UserId}/deactivate", null)).StatusCode);
        bool socketClosed;
        try
        {
            WebSocketReceiveResult message;
            do { message = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), socketTimeout.Token); }
            while (message.MessageType != WebSocketMessageType.Close);
            socketClosed = true;
        }
        catch (WebSocketException) { socketClosed = true; }
        Assert.True(socketClosed);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", currentUserToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/protected")).StatusCode);
    }
}
