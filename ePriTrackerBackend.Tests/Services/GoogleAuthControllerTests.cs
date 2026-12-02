using System.Text.Json;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    public class GoogleAuthControllerTests
    {
        private readonly FakeGoogle _google = new();
        private AuthController Controller(IAuthService? auth = null) => new(auth!, null!, _google, null!, null!,
            new ConfigurationBuilder().Build(), NullLogger<AuthController>.Instance);

        [Fact]
        public async Task LoginOtpResponse_ContainsChallengeButNoToken()
        {
            _google.Result = new(GoogleLoginStatus.OtpRequired, ChallengeId: "challenge", MaskedEmail: "g***@example.com");
            var result = Assert.IsType<OkObjectResult>(await Controller().GoogleLogin(new GoogleLoginRequest { Credential = "credential" }, default));
            var json = JsonSerializer.SerializeToElement(result.Value);
            Assert.Equal("otp_required", json.GetProperty("status").GetString());
            Assert.Equal("challenge", json.GetProperty("challengeId").GetString());
            Assert.False(json.TryGetProperty("token", out _));
        }

        [Fact]
        public async Task VerifySuccess_ReturnsTokenAndRoles()
        {
            _google.Result = new(GoogleLoginStatus.Success, new LoginResultDTO { Token = "app-token", Roles = new List<string> { "User" } });
            var result = Assert.IsType<OkObjectResult>(await Controller().VerifyGoogle(new VerifyGoogleRequest { ChallengeId = "challenge", Code = "123456" }, default));
            var json = JsonSerializer.SerializeToElement(result.Value);
            Assert.Equal("app-token", json.GetProperty("token").GetString());
            Assert.Equal("User", json.GetProperty("userRoles")[0].GetString());
        }

        [Fact]
        public async Task EmailFailure_Returns503WithoutSuccess()
        {
            _google.Fail = true;
            var result = Assert.IsType<ObjectResult>(await Controller().ResendGoogle(new ResendGoogleRequest { ChallengeId = "challenge" }, default));
            Assert.Equal(503, result.StatusCode);
            Assert.Equal("email_unavailable", JsonSerializer.SerializeToElement(result.Value).GetProperty("code").GetString());
        }

        [Fact]
        public async Task MissingRole_ReturnsActionableErrorWithoutToken()
        {
            _google.MissingRole = true;
            var result = Assert.IsType<ObjectResult>(await Controller().VerifyGoogle(new VerifyGoogleRequest { ChallengeId = "challenge", Code = "123456" }, default));
            Assert.Equal(503, result.StatusCode);
            var json = JsonSerializer.SerializeToElement(result.Value);
            Assert.Equal("default_role_unavailable", json.GetProperty("code").GetString());
            Assert.False(json.TryGetProperty("token", out _));
        }

        [Fact]
        public async Task PasswordRegistration_MissingRole_Returns503()
        {
            var controller = Controller(new MissingRoleAuth());
            var result = Assert.IsType<ObjectResult>(await controller.Register(new registerRequestDTO()));
            Assert.Equal(503, result.StatusCode);
            Assert.Equal("default_role_unavailable", JsonSerializer.SerializeToElement(result.Value).GetProperty("code").GetString());
        }

        private sealed class MissingRoleAuth : IAuthService
        {
            public Task<bool> RegisterAsync(registerRequestDTO request) => Task.FromException<bool>(new DefaultRoleUnavailableException());
            public Task<LoginResultDTO> LoginAsync(string email, string password) => throw new NotSupportedException();
            public Task<CurrentUserDTO> GetCurrentUserAsync(Guid userId) => throw new NotSupportedException();
            public Task<CurrentUserUpdateResult> UpdateCurrentUserAsync(Guid userId, string firstName, string lastName)
                => throw new NotSupportedException();
        }

        private sealed class FakeGoogle : IGoogleLoginService
        {
            public GoogleLoginResult Result { get; set; } = new(GoogleLoginStatus.InvalidCredential);
            public bool Fail { get; set; }
            public bool MissingRole { get; set; }
            private Task<GoogleLoginResult> Reply()
                => MissingRole ? Task.FromException<GoogleLoginResult>(new DefaultRoleUnavailableException()) :
                    Fail ? Task.FromException<GoogleLoginResult>(new VerificationEmailException("failed")) : Task.FromResult(Result);
            public Task<GoogleLoginResult> LoginAsync(string credential, CancellationToken cancellationToken = default) => Reply();
            public Task<GoogleLoginResult> VerifyAsync(string challengeId, string code, CancellationToken cancellationToken = default) => Reply();
            public Task<GoogleLoginResult> ResendAsync(string challengeId, CancellationToken cancellationToken = default) => Reply();
        }
    }
}
