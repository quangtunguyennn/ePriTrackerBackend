using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests
{
    /// <summary>"track" policy: 10 track requests a minute per signed-in user, counted separately for each user.</summary>
    public class TrackRateLimitTests
    {
        /// <summary>Signs in the user named by the "Test-UserId" header (no header → anonymous).</summary>
        private sealed class HeaderAuth : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
                : base(options, logger, encoder) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.TryGetValue("Test-UserId", out var id)) return Task.FromResult(AuthenticateResult.NoResult());
                var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id.ToString()) }, "test");
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "test")));
            }
        }

        [Fact]
        public async Task EleventhRequestInAMinute_429_OtherUsersUnaffected()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => { });
            builder.Services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                o.AddTrackPolicy();
            });
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseRateLimiter(); // same order as Program.cs
            app.MapPost("/track", () => "ok").RequireRateLimiting(TrackRateLimit.PolicyName);
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            async Task<HttpStatusCode> Post(string userId)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/track");
                request.Headers.Add("Test-UserId", userId);
                return (await client.SendAsync(request)).StatusCode;
            }

            for (int i = 0; i < TrackRateLimit.PermitPerMinute; i++) Assert.Equal(HttpStatusCode.OK, await Post("user-a"));
            Assert.Equal(HttpStatusCode.TooManyRequests, await Post("user-a"));
            Assert.Equal(HttpStatusCode.OK, await Post("user-b")); // same IP, different user: own quota
        }

        [Fact]
        public void PartitionKey_UserIdWhenSignedIn_ElseIp()
        {
            var signedIn = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "42") }, "test")) };
            var anonymous = new DefaultHttpContext();
            anonymous.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");

            Assert.Equal("user:42", TrackRateLimit.PartitionKey(signedIn));
            Assert.Equal("ip:10.0.0.1", TrackRateLimit.PartitionKey(anonymous));
        }

        [Theory]
        [InlineData(typeof(ProductController), nameof(ProductController.AddProduct))]
        [InlineData(typeof(EventController), nameof(EventController.TrackDeal))]
        public void TrackEndpoints_UseThePolicy(Type controller, string action)
        {
            var attribute = controller.GetMethod(action)!.GetCustomAttribute<EnableRateLimitingAttribute>();
            Assert.Equal(TrackRateLimit.PolicyName, attribute?.PolicyName);
        }
    }
}
