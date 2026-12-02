using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Tests.Helpers;
using Google.Apis.Auth;
using Microsoft.Extensions.Configuration;

namespace ePriTrackerBackend.Tests.Services
{
    public class PasswordSetupServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly FakeEmail _email = new();
        private readonly IConfiguration _config;
        private readonly PasswordService _passwords = new();
        private readonly PasswordSetupService _service;

        public PasswordSetupServiceTests()
        {
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!",
                ["JwtSettings:Issuer"] = "issuer",
                ["JwtSettings:Audience"] = "audience",
                ["Authentication:Google:ClientId"] = "client-id"
            }).Build();
            _service = new PasswordSetupService(_db.Context, _passwords, _email, _config);
        }

        private Guid GoogleUser(string email = "google@test.vn", params string[] roles)
        {
            var user = _db.AddUser(email, "", roles.Length == 0 ? new[] { "User" } : roles);
            user.GoogleSubject = "subject-" + user.UserId;
            _db.Context.SaveChanges();
            return user.UserId;
        }

        [Fact]
        public async Task GoogleAccount_AddsPassword_ThenBothLoginMethodsWork()
        {
            _db.AddRole("User");
            var repository = new UserRepository(_db.Context);
            var googleEmail = new GoogleEmail();
            var google = new GoogleLoginService(_config, _db.Context, new JwtTokenService(_config), new FakeGoogle(),
                googleEmail, repository);
            var googleStart = await google.LoginAsync("token");
            var googleResult = await google.VerifyAsync(googleStart.ChallengeId, googleEmail.Code!);
            Assert.Equal(GoogleLoginStatus.Success, googleResult.Status);
            var user = _db.Context.User.Single();

            var start = await _service.StartAsync(user.UserId);
            Assert.Equal(PasswordSetupStatus.OtpRequired, start.Status);
            Assert.Equal("g***@test.vn", start.MaskedEmail);
            Assert.Equal(PasswordSetupStatus.ChallengeExpired, (await _service.VerifyAsync(user.UserId, googleStart.ChallengeId, googleEmail.Code!, "NewPassword123")).Status);
            Assert.Equal(PasswordSetupStatus.Success, (await _service.VerifyAsync(user.UserId, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            Assert.NotEqual("NewPassword123", user.Password);
            Assert.Equal(PasswordCheckResult.Success, _passwords.Verify(user, "NewPassword123"));
            Assert.Equal(PasswordSetupStatus.AlreadyHasPassword, (await _service.VerifyAsync(user.UserId, start.ChallengeId, _email.Code!, "AnotherPassword")).Status);

            var verification = new EmailVerificationService(_db.Context, new GoogleEmail(), _config);
            var auth = new AuthService(repository, _passwords, new JwtTokenService(_config), new EfUnitOfWork(_db.Context), verification);
            var passwordLogin = await auth.LoginAsync(user.Email, "NewPassword123");
            var googleLogin = await google.LoginAsync("token");
            Assert.NotNull(passwordLogin);
            Assert.Equal(new[] { "User" }, passwordLogin.Roles);
            Assert.Equal(GoogleLoginStatus.Success, googleLogin.Status);
            Assert.Single(_db.Context.User);
        }

        [Fact]
        public async Task WrongUserOrChallengeCannotSetPassword()
        {
            var first = GoogleUser();
            var second = GoogleUser("other@test.vn");
            var start = await _service.StartAsync(first);
            Assert.Equal(PasswordSetupStatus.ChallengeExpired, (await _service.VerifyAsync(second, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            Assert.Equal(PasswordSetupStatus.ChallengeExpired, (await _service.VerifyAsync(first, new string('A', 43), _email.Code!, "NewPassword123")).Status);
            Assert.All(_db.Context.User, user => Assert.Equal("", user.Password));
        }

        [Fact]
        public async Task AttemptsAndResendLimitsCannotBeResetByStartingAgain()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            string wrong = _email.Code == "000000" ? "000001" : "000000";
            for (int i = 0; i < 4; i++)
                Assert.Equal(PasswordSetupStatus.InvalidOtp, (await _service.VerifyAsync(id, start.ChallengeId, wrong, "NewPassword123")).Status);
            Assert.Equal(PasswordSetupStatus.AttemptsExceeded, (await _service.VerifyAsync(id, start.ChallengeId, wrong, "NewPassword123")).Status);
            Assert.Equal(PasswordSetupStatus.AttemptsExceeded, (await _service.StartAsync(id)).Status);
            Assert.Equal(PasswordSetupStatus.AttemptsExceeded, (await _service.ResendAsync(id, start.ChallengeId)).Status);
            Assert.Equal("", _db.Context.User.Single().Password);
        }

        [Fact]
        public async Task ResendFailurePreservesOldCode_AndSuccessReplacesIt()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            string original = _email.Code!;
            Assert.Equal(PasswordSetupStatus.RateLimited, (await _service.ResendAsync(id, start.ChallengeId)).Status);
            var challenge = _db.Context.PasswordSetupChallenge.Single();
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            string originalHash = challenge.CodeHash;
            _email.Fail = true;
            await Assert.ThrowsAsync<VerificationEmailException>(() => _service.ResendAsync(id, start.ChallengeId));
            using (var fresh = _db.Fresh())
            {
                var persisted = fresh.PasswordSetupChallenge.Single();
                Assert.Equal(originalHash, persisted.CodeHash);
                Assert.Equal(1, persisted.SendCount);
            }
            _db.Context.ChangeTracker.Clear();
            _email.Fail = false;
            Assert.Equal(PasswordSetupStatus.OtpSent, (await _service.ResendAsync(id, start.ChallengeId)).Status);
            Assert.NotEqual(original, _email.Code);
            Assert.Equal(PasswordSetupStatus.InvalidOtp, (await _service.VerifyAsync(id, start.ChallengeId, original, "NewPassword123")).Status);
            Assert.Equal(PasswordSetupStatus.Success, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
        }

        [Fact]
        public async Task InitialEmailFailureDoesNotLeaveChallenge()
        {
            var id = GoogleUser();
            _email.Fail = true;
            await Assert.ThrowsAsync<VerificationEmailException>(() => _service.StartAsync(id));
            using var fresh = _db.Fresh();
            Assert.Empty(fresh.PasswordSetupChallenge);
            Assert.Equal("", fresh.User.Single().Password);
        }

        [Fact]
        public async Task ResendSmtpFailureLeavesPreviousOtpUsable()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            var code = _email.Code!;
            var challenge = _db.Context.PasswordSetupChallenge.Single();
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            _email.Fail = true;
            await Assert.ThrowsAsync<VerificationEmailException>(() => _service.ResendAsync(id, start.ChallengeId));
            _db.Context.ChangeTracker.Clear();
            Assert.Equal(PasswordSetupStatus.Success, (await _service.VerifyAsync(id, start.ChallengeId, code, "NewPassword123")).Status);
        }

        [Fact]
        public async Task SendLimitPersistsAcrossRepeatedStarts()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            var challenge = _db.Context.PasswordSetupChallenge.Single();
            for (int i = 0; i < 4; i++)
            {
                challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
                await _db.Context.SaveChangesAsync();
                Assert.Equal(PasswordSetupStatus.OtpSent, (await _service.ResendAsync(id, start.ChallengeId)).Status);
            }
            challenge.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.RateLimited, (await _service.ResendAsync(id, start.ChallengeId)).Status);
            Assert.Equal(PasswordSetupStatus.RateLimited, (await _service.StartAsync(id)).Status);
        }

        [Fact]
        public async Task AdminPromotionOrExistingPasswordAfterChallengePreventsOverwrite()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            var admin = _db.AddRole("Admin");
            _db.Context.UserRole.Add(new ePriTrackerBackend.Models.Entities.UserRole { Id = Guid.NewGuid(), UserId = id, RoleId = admin.RoleId });
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.NotEligible, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            var user = _db.Context.User.Single(u => u.UserId == id);
            user.Password = "existing";
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.AlreadyHasPassword, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            Assert.Equal("existing", user.Password);
        }

        [Fact]
        public async Task LockOrEmailChangeAfterChallengePreventsSetup()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            var user = _db.Context.User.Single(u => u.UserId == id);
            user.IsActive = false;
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.AccountUnavailable, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            user.IsActive = true;
            user.Email = "other@test.vn";
            await _db.Context.SaveChangesAsync();
            await _db.Context.Entry(user).ReloadAsync();
            Assert.Equal(PasswordSetupStatus.ChallengeExpired, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            Assert.Equal("", user.Password);
        }

        [Fact]
        public async Task ExpiryAndAccountChangesPreventSetup()
        {
            var id = GoogleUser();
            var start = await _service.StartAsync(id);
            var challenge = _db.Context.PasswordSetupChallenge.Single();
            challenge.CodeExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.InvalidOtp, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            challenge.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.ChallengeExpired, (await _service.VerifyAsync(id, start.ChallengeId, _email.Code!, "NewPassword123")).Status);
            var user = _db.Context.User.Single();
            user.IsActive = false;
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.AccountUnavailable, (await _service.StartAsync(id)).Status);
        }

        [Fact]
        public async Task ExistingPasswordAdminAndUnverifiedAccountsAreIneligible()
        {
            var withPassword = _db.AddUser("pw@test.vn", "unchanged", "User");
            withPassword.GoogleSubject = "pw-subject";
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.AlreadyHasPassword, (await _service.StartAsync(withPassword.UserId)).Status);
            var admin = GoogleUser("admin@test.vn", "Admin");
            Assert.Equal(PasswordSetupStatus.NotEligible, (await _service.StartAsync(admin)).Status);
            var unverified = GoogleUser("unverified@test.vn");
            _db.Context.User.Single(u => u.UserId == unverified).EmailVerified = false;
            await _db.Context.SaveChangesAsync();
            Assert.Equal(PasswordSetupStatus.NotEligible, (await _service.StartAsync(unverified)).Status);
            Assert.Equal("unchanged", withPassword.Password);
        }

        public void Dispose() => _db.Dispose();

        private sealed class FakeEmail : IPasswordSetupEmailSender
        {
            public string? Code { get; private set; }
            public bool Fail { get; set; }
            public Task SendPasswordSetupCodeAsync(string recipientEmail, string code)
            {
                if (Fail) throw new VerificationEmailException("failed");
                Code = code;
                return Task.CompletedTask;
            }
        }

        private sealed class GoogleEmail : IVerificationEmailSender
        {
            public string? Code { get; private set; }
            public Task SendVerificationCodeAsync(string recipientEmail, string code)
            {
                Code = code;
                return Task.CompletedTask;
            }
        }

        private sealed class FakeGoogle : IGoogleCredentialValidator
        {
            public Task<GoogleJsonWebSignature.Payload> ValidateAsync(string credential, string clientId)
                => Task.FromResult(new GoogleJsonWebSignature.Payload { Subject = "subject", Email = "google@test.vn", EmailVerified = true });
        }
    }
}
