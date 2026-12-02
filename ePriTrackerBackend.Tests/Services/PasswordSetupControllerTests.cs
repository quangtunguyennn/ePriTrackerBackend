using System.Security.Claims;
using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class PasswordSetupControllerTests
    {
        [Fact]
        public async Task Start_UsesUserIdFromAuthenticatedPrincipal()
        {
            var userId = Guid.NewGuid();
            var service = new FakeService { Result = new(PasswordSetupStatus.OtpRequired, "challenge", "u***@example.com") };
            var controller = Controller(service, userId.ToString());
            var response = Assert.IsType<OkObjectResult>(await controller.StartPasswordSetup(default));
            Assert.Equal(userId, service.UserId);
            Assert.Equal("otp_required", JsonSerializer.SerializeToElement(response.Value).GetProperty("status").GetString());
            Assert.NotNull(typeof(AuthController).GetMethod(nameof(AuthController.StartPasswordSetup))!
                .GetCustomAttributes(typeof(AuthorizeAttribute), false).Single());
        }

        [Fact]
        public async Task MissingUserId_IsUnauthorizedWithoutCallingService()
        {
            var service = new FakeService();
            var response = await Controller(service, null).StartPasswordSetup(default);
            Assert.IsType<UnauthorizedObjectResult>(response);
            Assert.Null(service.UserId);
        }

        [Fact]
        public async Task AlreadyExistingPassword_ReturnsConflict()
        {
            var service = new FakeService { Result = new(PasswordSetupStatus.AlreadyHasPassword) };
            var response = Assert.IsType<ConflictObjectResult>(await Controller(service, Guid.NewGuid().ToString())
                .VerifyPasswordSetup(new VerifyPasswordSetupRequest { ChallengeId = new string('A', 43), Code = "123456", Password = "password123" }, default));
            Assert.Equal("password_exists", JsonSerializer.SerializeToElement(response.Value).GetProperty("code").GetString());
        }

        private static AuthController Controller(FakeService service, string? id)
        {
            var claims = id == null ? Array.Empty<Claim>() : new[] { new Claim(ClaimTypes.NameIdentifier, id) };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            return new AuthController(null!, null!, null!, service, null!, new ConfigurationBuilder().Build(), NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } }
            };
        }

        private sealed class FakeService : IPasswordSetupService
        {
            public Guid? UserId { get; private set; }
            public PasswordSetupResult Result { get; set; } = new(PasswordSetupStatus.Success);
            public Task<PasswordSetupResult> StartAsync(Guid userId, CancellationToken cancellationToken = default)
            {
                UserId = userId;
                return Task.FromResult(Result);
            }
            public Task<PasswordSetupResult> ResendAsync(Guid userId, string challengeId, CancellationToken cancellationToken = default)
                => Task.FromResult(Result);
            public Task<PasswordSetupResult> VerifyAsync(Guid userId, string challengeId, string code, string password, CancellationToken cancellationToken = default)
                => Task.FromResult(Result);
        }
    }
}
