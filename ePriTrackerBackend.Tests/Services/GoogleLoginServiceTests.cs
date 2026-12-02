using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Tests.Helpers;
using Google.Apis.Auth;
using Microsoft.Extensions.Configuration;

namespace ePriTrackerBackend.Tests.Services
{
    public class GoogleLoginServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakeValidator _validator = new();
        private readonly FakeEmail _email = new();
        private readonly GoogleLoginService _service;

        public GoogleLoginServiceTests()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!",
                ["JwtSettings:Issuer"] = "issuer",
                ["JwtSettings:Audience"] = "audience",
                ["Authentication:Google:ClientId"] = "client-id"
            }).Build();
            _service = new GoogleLoginService(config, _db.Context, new JwtTokenService(config), _validator, _email, new UserRepository(_db.Context));
        }

        [Fact]
        public async Task NewGoogleAccount_RequiresOtp_ThenReusesLink()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            Assert.Equal(GoogleLoginStatus.OtpRequired, first.Status);
            Assert.Null(first.Login);
            Assert.Equal("g***@test.vn", first.MaskedEmail);
            Assert.Empty(_db.Context.User);

            var verified = await _service.VerifyAsync(first.ChallengeId, _email.Code!);
            Assert.Equal(GoogleLoginStatus.Success, verified.Status);
            Assert.Equal(new[] { "User" }, verified.Login.Roles);
            Assert.Equal(GoogleLoginStatus.ChallengeExpired, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Equal(GoogleLoginStatus.Success, (await _service.LoginAsync("token")).Status);
            Assert.Equal("client-id", _validator.ClientId);
            Assert.Single(_db.Context.User);
        }

        [Fact]
        public async Task CorrectOtp_WhenRoleMissing_CanBeRetriedAfterRoleIsRestored()
        {
            var first = await _service.LoginAsync("token");
            string code = _email.Code!;
            await Assert.ThrowsAsync<DefaultRoleUnavailableException>(() => _service.VerifyAsync(first.ChallengeId, code));
            using (var fresh = _db.Fresh())
            {
                Assert.Empty(fresh.User);
                Assert.False(fresh.GoogleVerificationChallenge.Single().Consumed);
            }

            _db.AddRole("User");
            var verified = await _service.VerifyAsync(first.ChallengeId, code);
            Assert.Equal(GoogleLoginStatus.Success, verified.Status);
            Assert.False(string.IsNullOrWhiteSpace(verified.Login.Token));
            Assert.Equal(new[] { "User" }, verified.Login.Roles);
            Assert.Equal(GoogleLoginStatus.Success, (await _service.LoginAsync("token")).Status);
            using var after = _db.Fresh();
            Assert.Single(after.User);
            Assert.Single(after.UserRole);
        }

        [Fact]
        public async Task ExistingPasswordAccount_IsLinkedWithoutChangingIdentityPasswordOrRoles()
        {
            var user = _db.AddUser("Google@Test.vn", "password", "User");
            var first = await _service.LoginAsync("token");
            Assert.Equal(GoogleLoginStatus.OtpRequired, first.Status);
            Assert.Null(user.GoogleSubject);
            var result = await _service.VerifyAsync(first.ChallengeId, _email.Code!);
            Assert.Equal(GoogleLoginStatus.Success, result.Status);
            using var fresh = _db.Fresh();
            var linked = fresh.User.Single();
            Assert.Equal(user.UserId, linked.UserId);
            Assert.Equal("password", linked.Password);
            Assert.Equal("google-subject", linked.GoogleSubject);
            Assert.Equal(new[] { "User" }, result.Login.Roles);
        }

        [Fact]
        public async Task LegacyLink_SignsInWithoutOtp_ButInactiveIsRejected()
        {
            var user = _db.AddUser("google@test.vn", "password", "Admin");
            user.GoogleSubject = "google-subject";
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.Success, (await _service.LoginAsync("token")).Status);
            user.IsActive = false;
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.AccountUnavailable, (await _service.LoginAsync("token")).Status);
            Assert.Null(_email.Code);
        }

        [Fact]
        public async Task AdminOrDifferentGoogleSubject_CannotBeLinked()
        {
            var user = _db.AddUser("google@test.vn", "password", "Admin");
            Assert.Equal(GoogleLoginStatus.LinkNotAllowed, (await _service.LoginAsync("token")).Status);
            user.GoogleSubject = "another-subject";
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.Conflict, (await _service.LoginAsync("token")).Status);
            Assert.Null(_email.Code);
        }

        [Fact]
        public async Task WrongOtpHasPersistentLimit_AndCannotBeResetByStartingAgain()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            string wrong = _email.Code == "000000" ? "000001" : "000000";
            for (int i = 0; i < 4; i++)
                Assert.Equal(GoogleLoginStatus.InvalidOtp, (await _service.VerifyAsync(first.ChallengeId, wrong)).Status);
            Assert.Equal(GoogleLoginStatus.AttemptsExceeded, (await _service.VerifyAsync(first.ChallengeId, wrong)).Status);
            Assert.Equal(GoogleLoginStatus.AttemptsExceeded, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Equal(GoogleLoginStatus.AttemptsExceeded, (await _service.LoginAsync("token")).Status);
            Assert.Empty(_db.Context.User);
        }

        [Fact]
        public async Task Resend_EnforcesCooldown_AndReplacesOtp()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            string originalCode = _email.Code!;
            Assert.Equal(GoogleLoginStatus.RateLimited, (await _service.ResendAsync(first.ChallengeId)).Status);
            var challenge = _db.Context.GoogleVerificationChallenge.Single();
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.OtpSent, (await _service.ResendAsync(first.ChallengeId)).Status);
            Assert.Equal(2, _email.Count);
            Assert.NotEqual(originalCode, _email.Code);
            Assert.Equal(GoogleLoginStatus.InvalidOtp, (await _service.VerifyAsync(first.ChallengeId, originalCode)).Status);
            Assert.Equal(GoogleLoginStatus.Success, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
        }

        [Fact]
        public async Task Resend_IsLimitedAcrossTheChallengeLifetime()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            var challenge = _db.Context.GoogleVerificationChallenge.Single();
            for (int i = 0; i < 4; i++)
            {
                challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
                await _db.Context.SaveChangesAsync();
                Assert.Equal(GoogleLoginStatus.OtpSent, (await _service.ResendAsync(first.ChallengeId)).Status);
            }
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.RateLimited, (await _service.ResendAsync(first.ChallengeId)).Status);
            Assert.Equal(GoogleLoginStatus.RateLimited, (await _service.LoginAsync("token")).Status);
            Assert.Equal(5, _email.Count);
            Assert.Equal(GoogleLoginStatus.Success, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
        }

        [Fact]
        public async Task ExpiredOtpAndChallenge_NeverLink()
        {
            var user = _db.AddUser("google@test.vn", "password", "User");
            var first = await _service.LoginAsync("token");
            var challenge = _db.Context.GoogleVerificationChallenge.Single();
            challenge.CodeExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.InvalidOtp, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            challenge.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.ChallengeExpired, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Null(user.GoogleSubject);
        }

        [Fact]
        public async Task FailedEmail_RollsBackChallengeAndDoesNotLink()
        {
            _db.AddRole("User");
            _email.Fail = true;
            await Assert.ThrowsAsync<VerificationEmailException>(() => _service.LoginAsync("token"));
            using var fresh = _db.Fresh();
            Assert.Empty(fresh.GoogleVerificationChallenge);
            Assert.Empty(fresh.User);
            _db.Context.ChangeTracker.Clear();
            _email.Fail = false;
            Assert.Equal(GoogleLoginStatus.OtpRequired, (await _service.LoginAsync("token")).Status);
        }

        [Fact]
        public async Task FailedResend_PreservesPreviouslyIssuedCode()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            string originalCode = _email.Code!;
            var challenge = _db.Context.GoogleVerificationChallenge.Single();
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            _email.Fail = true;
            await Assert.ThrowsAsync<VerificationEmailException>(() => _service.ResendAsync(first.ChallengeId));
            _db.Context.ChangeTracker.Clear();
            Assert.Equal(GoogleLoginStatus.Success, (await _service.VerifyAsync(first.ChallengeId, originalCode)).Status);
        }

        [Fact]
        public async Task RoleChangedToAdminAfterChallenge_CannotBeLinked()
        {
            var user = _db.AddUser("google@test.vn", "password", "User");
            var first = await _service.LoginAsync("token");
            var admin = _db.AddRole("Admin");
            _db.Context.UserRole.Add(new ePriTrackerBackend.Models.Entities.UserRole
            {
                Id = Guid.NewGuid(), UserId = user.UserId, RoleId = admin.RoleId
            });
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.LinkNotAllowed, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Null(user.GoogleSubject);
        }

        [Fact]
        public async Task UserCreatedDuringChallenge_IsNotAutomaticallyLinked()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            var user = _db.AddUser("google@test.vn", "password", "User");
            Assert.Equal(GoogleLoginStatus.Conflict, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Null(user.GoogleSubject);
        }

        [Fact]
        public async Task RepeatedGoogleLogin_RespectsCooldownAndRetainsAttemptCount()
        {
            _db.AddRole("User");
            var first = await _service.LoginAsync("token");
            Assert.Equal(GoogleLoginStatus.RateLimited, (await _service.LoginAsync("token")).Status);
            string wrong = _email.Code == "000000" ? "000001" : "000000";
            Assert.Equal(GoogleLoginStatus.InvalidOtp, (await _service.VerifyAsync(first.ChallengeId, wrong)).Status);
            var challenge = _db.Context.GoogleVerificationChallenge.Single();
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            var second = await _service.LoginAsync("token");
            Assert.Equal(GoogleLoginStatus.OtpRequired, second.Status);
            Assert.NotEqual(first.ChallengeId, second.ChallengeId);
            Assert.Equal(1, challenge.Attempts);
            Assert.Equal(GoogleLoginStatus.ChallengeExpired, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
        }

        [Fact]
        public async Task AccountChangedAfterChallenge_CannotBeLinked()
        {
            var user = _db.AddUser("google@test.vn", "password", "User");
            var first = await _service.LoginAsync("token");
            user.IsActive = false;
            await _db.Context.SaveChangesAsync();
            Assert.Equal(GoogleLoginStatus.AccountUnavailable, (await _service.VerifyAsync(first.ChallengeId, _email.Code!)).Status);
            Assert.Null(user.GoogleSubject);
        }

        [Fact]
        public async Task UnverifiedGoogleEmail_IsRejected()
        {
            _validator.Payload.EmailVerified = false;
            Assert.Equal(GoogleLoginStatus.InvalidCredential, (await _service.LoginAsync("token")).Status);
            Assert.Empty(_db.Context.User);
        }

        [Fact]
        public async Task InvalidGoogleSignature_IsRejected()
        {
            _validator.Invalid = true;
            Assert.Equal(GoogleLoginStatus.InvalidCredential, (await _service.LoginAsync("token")).Status);
        }

        public void Dispose() => _db.Dispose();

        private sealed class FakeEmail : IVerificationEmailSender
        {
            public string? Code { get; private set; }
            public int Count { get; private set; }
            public bool Fail { get; set; }
            public Task SendVerificationCodeAsync(string recipientEmail, string code)
            {
                if (Fail) throw new VerificationEmailException("SMTP unavailable");
                Code = code;
                Count++;
                return Task.CompletedTask;
            }
        }

        private sealed class FakeValidator : IGoogleCredentialValidator
        {
            public bool Invalid { get; set; }
            public string? ClientId { get; private set; }
            public GoogleJsonWebSignature.Payload Payload { get; } = new()
            {
                Subject = "google-subject", Email = "google@test.vn", EmailVerified = true,
                GivenName = "Google", FamilyName = "User"
            };

            public Task<GoogleJsonWebSignature.Payload> ValidateAsync(string credential, string clientId)
            {
                ClientId = clientId;
                if (Invalid) throw new InvalidJwtException("invalid");
                return Task.FromResult(Payload);
            }
        }
    }
}
