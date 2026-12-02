using System.Security.Claims;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Services.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public sealed class PasswordChangeControllerTests
    {
        [Fact]
        public async Task Start_UsesAuthenticatedUserAndReturnsChallenge()
        {
            var userId = Guid.NewGuid();
            var service = new FakePasswordChangeService
            {
                Result = new(PasswordChangeStatus.OtpRequired, "challenge-id", "u***@example.com")
            };
            var controller = CreateController(service, userId);

            var response = Assert.IsType<OkObjectResult>(await controller.StartPasswordChange(
                new() { CurrentPassword = "current" }, default));

            Assert.Equal(userId, service.UserId);
            Assert.Equal("127.0.0.1", service.ClientIp);
            var json = JsonSerializer.SerializeToElement(response.Value);
            Assert.Equal("otp_required", json.GetProperty("status").GetString());
            Assert.Equal("challenge-id", json.GetProperty("challengeId").GetString());
        }

        [Fact]
        public async Task RateLimit_ReturnsRetryAfterHeader()
        {
            var service = new FakePasswordChangeService
            {
                Result = new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: 37)
            };
            var controller = CreateController(service, Guid.NewGuid());

            var response = Assert.IsType<ObjectResult>(await controller.StartPasswordChange(
                new() { CurrentPassword = "current" }, default));

            Assert.Equal(429, response.StatusCode);
            Assert.Equal("37", controller.Response.Headers["Retry-After"].ToString());
        }

        private static AuthController CreateController(FakePasswordChangeService service, Guid userId)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) },
                "test"));
            var httpContext = new DefaultHttpContext { User = principal };
            httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;

            return new AuthController(
                null!,
                null!,
                null!,
                null!,
                service,
                new ConfigurationBuilder().Build(),
                NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };
        }

        private sealed class FakePasswordChangeService : IPasswordChangeService
        {
            public Guid? UserId { get; private set; }
            public string? ClientIp { get; private set; }
            public PasswordChangeResult Result { get; set; } = new(PasswordChangeStatus.OtpRequired);

            public Task<PasswordChangeResult> StartAsync(
                Guid userId,
                string currentPassword,
                string clientIp,
                CancellationToken cancellationToken = default)
            {
                UserId = userId;
                ClientIp = clientIp;
                return Task.FromResult(Result);
            }

            public Task<PasswordChangeResult> ResendAsync(
                Guid userId,
                string challengeId,
                string clientIp,
                CancellationToken cancellationToken = default)
                => Task.FromResult(Result);

            public Task<PasswordChangeResult> VerifyAsync(
                Guid userId,
                string challengeId,
                string code,
                string newPassword,
                string clientIp,
                CancellationToken cancellationToken = default)
                => Task.FromResult(Result);
        }
    }
}
