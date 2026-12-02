using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;

namespace ePriTrackerBackend.Tests.Services
{
    public sealed class PasswordChangeServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly RecordingPasswordChangeEmail _email = new();
        private readonly NotificationConnectionRegistry _connections = new();
        private readonly PasswordChangeService _service;
        private readonly PasswordService _passwords = new();

        public PasswordChangeServiceTests()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!"
            }).Build();

            _service = new PasswordChangeService(
                _db.Context,
                _passwords,
                _email,
                _connections,
                config);
        }

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task Verify_ChangesPasswordAndIncrementsCredentialVersion()
        {
            var user = _db.AddUser("change@test.vn", "CurrentPassword123!", "User");

            var started = await _service.StartAsync(user.UserId, "CurrentPassword123!", "127.0.0.1");

            Assert.Equal(PasswordChangeStatus.OtpRequired, started.Status);
            Assert.NotNull(_email.Code);
            Assert.NotNull(started.ChallengeId);
            var oldSession = new FakeHubCallerContext("old-session");
            _connections.Add(user.UserId, oldSession, credentialVersion: 0);

            var verified = await _service.VerifyAsync(
                user.UserId,
                started.ChallengeId,
                _email.Code!,
                "NewPassword123!",
                "127.0.0.1");

            Assert.Equal(PasswordChangeStatus.PasswordChanged, verified.Status);
            Assert.True(oldSession.IsAborted);
            using var fresh = _db.Fresh();
            var updated = fresh.User.Single(u => u.UserId == user.UserId);
            Assert.Equal(1, updated.CredentialVersion);
            Assert.Equal(PasswordCheckResult.Success, _passwords.Verify(updated, "NewPassword123!"));
            Assert.Equal(PasswordChangeStatus.InvalidCurrentPassword,
                (await _service.StartAsync(user.UserId, "CurrentPassword123!", "127.0.0.1")).Status);
        }

        [Fact]
        public async Task Start_WithWrongCurrentPassword_DoesNotSendCodeOrChangeCredentialVersion()
        {
            var user = _db.AddUser("wrong-password@test.vn", "CurrentPassword123!", "User");

            var result = await _service.StartAsync(user.UserId, "wrong", "127.0.0.1");

            Assert.Equal(PasswordChangeStatus.InvalidCurrentPassword, result.Status);
            Assert.Null(_email.Code);
            using var fresh = _db.Fresh();
            Assert.Equal(0, fresh.User.Single(u => u.UserId == user.UserId).CredentialVersion);
        }

        private sealed class RecordingPasswordChangeEmail : IPasswordChangeEmailSender
        {
            public string? Code { get; private set; }

            public Task SendPasswordChangeCodeAsync(string recipientEmail, string code)
            {
                Code = code;
                return Task.CompletedTask;
            }
        }

        private sealed class FakeHubCallerContext(string connectionId) : HubCallerContext
        {
            public bool IsAborted { get; private set; }
            public override string ConnectionId => connectionId;
            public override string? UserIdentifier => null;
            public override System.Security.Claims.ClaimsPrincipal? User => null;
            public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
            public override IFeatureCollection Features { get; } = new FeatureCollection();
            public override CancellationToken ConnectionAborted => CancellationToken.None;
            public override void Abort() => IsAborted = true;
        }
    }
}
