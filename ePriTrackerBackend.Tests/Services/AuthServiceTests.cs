using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests.Services
{
    public class AuthServiceTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly PasswordService _passwords = new();
        private readonly AuthService _service;
        private readonly EmailVerificationService _verification;
        private readonly RecordingVerificationEmail _email = new();

        public AuthServiceTests()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!",
                ["JwtSettings:Issuer"] = "ePriTracker",
                ["JwtSettings:Audience"] = "ePriTrackerClient"
            }).Build();

            _verification = new EmailVerificationService(_db.Context, _email, config);
            _service = new AuthService(new UserRepository(_db.Context), _passwords, new JwtTokenService(config), new EfUnitOfWork(_db.Context), _verification);
        }

        public void Dispose() => _db.Dispose();

        private static registerRequestDTO NewUser(string email = "a@test.vn") => new()
        {
            FirstName = "Anh",
            LastName = "Khoi",
            Email = email,
            Password = "Secret@123"
        };

        [Fact]
        public async Task Register_HashesPassword_AndAssignsUserRole()
        {
            _db.AddRole("User");

            Assert.True(await _service.RegisterAsync(NewUser()));

            using var fresh = _db.Fresh();
            var user = fresh.User.Single(u => u.Email == "a@test.vn");
            Assert.False(user.EmailVerified);
            Assert.NotNull(_email.Code);
            Assert.NotEqual("Secret@123", user.Password);
            Assert.Equal(PasswordCheckResult.Success, _passwords.Verify(user, "Secret@123"));
            Assert.Equal("User", fresh.UserRole.Where(ur => ur.UserId == user.UserId).Join(fresh.Role, ur => ur.RoleId, r => r.RoleId, (ur, r) => r.RoleName).Single());
        }

        [Fact]
        public async Task Register_DuplicateEmail_ReturnsFalse()
        {
            _db.AddUser("a@test.vn");

            Assert.False(await _service.RegisterAsync(NewUser("a@test.vn")));
        }

        [Fact]
        public async Task Register_EmailAlreadyUsedByGoogle_DoesNotChangeAccount()
        {
            var user = _db.AddUser("a@test.vn", "", "User");
            user.GoogleSubject = "google-subject";
            await _db.Context.SaveChangesAsync();
            Assert.False(await _service.RegisterAsync(NewUser()));
            using var fresh = _db.Fresh();
            Assert.Equal("", fresh.User.Single().Password);
            Assert.Equal("google-subject", fresh.User.Single().GoogleSubject);
        }

        [Fact]
        public async Task Register_MissingDefaultRole_DoesNotCreateAccountOrSendEmail()
        {
            await Assert.ThrowsAsync<DefaultRoleUnavailableException>(() => _service.RegisterAsync(NewUser()));
            using var fresh = _db.Fresh();
            Assert.Empty(fresh.User);
            Assert.Empty(fresh.UserRole);
            Assert.Null(_email.Code);
        }

        [Fact]
        public async Task Login_ValidCredentials_ReturnsTokenWithIdEmailAndRoles()
        {
            _db.AddRole("User");
            await _service.RegisterAsync(NewUser());
            Assert.Null(await _service.LoginAsync("a@test.vn", "Secret@123"));
            Assert.True(await _verification.VerifyAsync("a@test.vn", _email.Code!));
            _db.Context.ChangeTracker.Clear();

            var result = await _service.LoginAsync("a@test.vn", "Secret@123");

            Assert.NotNull(result);
            Assert.Equal(new[] { "User" }, result!.Roles);

            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(result.Token);
            var userId = _db.Fresh().User.Single().UserId.ToString();
            // TrackDeal reads ClaimTypes.NameIdentifier (bug fixed in step 1); [Authorize(Roles)] reads ClaimTypes.Role
            Assert.Equal(userId, jwt.Claims.Single(c => c.Type == ClaimTypes.NameIdentifier).Value);
            Assert.Equal("a@test.vn", jwt.Claims.Single(c => c.Type == ClaimTypes.Name).Value);
            Assert.Equal("User", jwt.Claims.Single(c => c.Type == ClaimTypes.Role).Value);
            Assert.Equal("ePriTracker", jwt.Issuer);
            Assert.InRange(jwt.ValidTo, DateTime.UtcNow.AddMinutes(59), DateTime.UtcNow.AddMinutes(61)); // expires after 60 minutes
        }

        [Fact]
        public async Task Verification_LimitsAttempts_AndResendAfterCooldownReplacesCode()
        {
            _db.AddRole("User");
            await _service.RegisterAsync(NewUser());
            string originalCode = _email.Code!;
            string wrong = originalCode == "000000" ? "000001" : "000000";
            for (int i = 0; i < 5; i++)
                Assert.False(await _verification.VerifyAsync("a@test.vn", wrong));
            Assert.False(await _verification.VerifyAsync("a@test.vn", originalCode));
            await _verification.SendAsync("a@test.vn");
            Assert.Equal(1, _email.Count);
            var user = _db.Context.User.Single();
            user.EmailVerificationSentAt = DateTime.UtcNow.AddMinutes(-2);
            await _db.Context.SaveChangesAsync();
            await _verification.SendAsync("a@test.vn");
            Assert.Equal(2, _email.Count);
            Assert.True(await _verification.VerifyAsync("a@test.vn", _email.Code!));
            Assert.False(await _verification.VerifyAsync("a@test.vn", _email.Code!));
        }

        [Fact]
        public async Task Verification_ExpiredCodeCannotBeUsed()
        {
            _db.AddRole("User");
            await _service.RegisterAsync(NewUser());
            var user = _db.Context.User.Single();
            user.EmailVerificationExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await _db.Context.SaveChangesAsync();
            Assert.False(await _verification.VerifyAsync("a@test.vn", _email.Code!));
        }

        private sealed class RecordingVerificationEmail : IVerificationEmailSender
        {
            public string? Code { get; private set; }
            public int Count { get; private set; }
            public Task SendVerificationCodeAsync(string recipientEmail, string code)
            {
                Code = code;
                Count++;
                return Task.CompletedTask;
            }
        }

        [Theory]
        [InlineData("a@test.vn", "sai-mat-khau")]
        [InlineData("khong-ton-tai@test.vn", "Secret@123")]
        public async Task Login_InvalidCredentials_ReturnsNull(string email, string password)
        {
            _db.AddRole("User");
            await _service.RegisterAsync(NewUser());

            Assert.Null(await _service.LoginAsync(email, password));
        }

        [Fact]
        public async Task Login_LegacyPlainTextPassword_SucceedsAndRehashes()
        {
            _db.AddUser("cu@test.vn", password: "matkhaucu", "User");

            var result = await _service.LoginAsync("cu@test.vn", "matkhaucu");

            Assert.NotNull(result);
            var stored = _db.Fresh().User.Single(u => u.Email == "cu@test.vn");
            Assert.NotEqual("matkhaucu", stored.Password); // re-hashed
            Assert.Equal(PasswordCheckResult.Success, _passwords.Verify(stored, "matkhaucu"));
        }

        [Fact]
        public async Task Login_InactiveAccount_IsRejected()
        {
            var user = _db.AddUser("locked@test.vn", "password", "User");
            user.IsActive = false;
            await _db.Context.SaveChangesAsync();
            Assert.Null(await _service.LoginAsync(user.Email, "password"));
        }

        [Fact]
        public async Task GetCurrentUser_ReturnsSameShapeAsOldResponse()
        {
            var user = _db.AddUser("me@test.vn", "x", "User", "Admin");

            var me = await _service.GetCurrentUserAsync(user.UserId);

            Assert.Equal("Test User", me!.UserName);
            Assert.Equal("me@test.vn", me.UserEmail);
            Assert.Equal(new[] { "Admin", "User" }, me.Roles.OrderBy(r => r));
            Assert.True(me.HasPassword);
            user.Password = "";
            await _db.Context.SaveChangesAsync();
            Assert.False((await _service.GetCurrentUserAsync(user.UserId))!.HasPassword);
            Assert.Null(await _service.GetCurrentUserAsync(Guid.NewGuid()));
        }

        [Fact]
        public async Task UpdateCurrentUser_TrimsNamesAndReturnsUpdatedProfile()
        {
            var user = _db.AddUser("profile@test.vn", "password", "User");

            var result = await _service.UpdateCurrentUserAsync(user.UserId, "  Linh ", " Nguyen  ");

            Assert.Equal(CurrentUserUpdateStatus.Success, result.Status);
            Assert.Equal("Linh", result.User!.FirstName);
            Assert.Equal("Nguyen", result.User.LastName);
            Assert.Equal("Linh Nguyen", result.User.UserName);
        }

        [Fact]
        public async Task UpdateCurrentUser_DeniesAdminAccounts()
        {
            var user = _db.AddUser("admin-profile@test.vn", "password", "User", "Admin");

            var result = await _service.UpdateCurrentUserAsync(user.UserId, "Changed", "Name");

            Assert.Equal(CurrentUserUpdateStatus.NotEligible, result.Status);
            Assert.Equal("Test", _db.Fresh().User.Single().FirstName);
        }
    }

    public class PasswordServiceTests
    {
        private readonly PasswordService _service = new();
        private static User UserWith(string password) => new() { UserId = Guid.NewGuid(), Email = "x@test.vn", Password = password };

        [Fact]
        public void HashThenVerify_Succeeds()
        {
            var user = UserWith("");
            user.Password = _service.Hash(user, "abc");

            Assert.Equal(PasswordCheckResult.Success, _service.Verify(user, "abc"));
            Assert.Equal(PasswordCheckResult.Failed, _service.Verify(user, "abd"));
        }

        [Fact]
        public void Verify_StoredHashTypedAsPassword_IsRejected()
        {
            // Someone who got the stored hash (DB backup, leaked row) must not be able to sign in by typing the hash itself
            var user = UserWith("");
            user.Password = _service.Hash(user, "real-password");

            Assert.Equal(PasswordCheckResult.Failed, _service.Verify(user, user.Password));
            Assert.Equal(PasswordCheckResult.Success, _service.Verify(user, "real-password"));
        }

        [Fact]
        public void Verify_V2HashTypedAsPassword_IsRejected()
        {
            var user = UserWith("");
            var v2 = new PasswordHasher<User>(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
            user.Password = v2.HashPassword(user, "real-password");

            Assert.Equal(PasswordCheckResult.Failed, _service.Verify(user, user.Password));
            Assert.Equal(PasswordCheckResult.SuccessRehashNeeded, _service.Verify(user, "real-password")); // old algorithm → re-hash
        }

        [Theory]
        [InlineData("plain", "plain", PasswordCheckResult.SuccessRehashNeeded)] // old account
        [InlineData("plain", "khac", PasswordCheckResult.Failed)]
        [InlineData("abcd1234", "abcd1234", PasswordCheckResult.SuccessRehashNeeded)] // plain text that happens to be valid Base64
        [InlineData("plain", "", PasswordCheckResult.Failed)]
        [InlineData("", "plain", PasswordCheckResult.Failed)]
        public void Verify_LegacyAndEdgeCases(string stored, string input, PasswordCheckResult expected)
        {
            Assert.Equal(expected, _service.Verify(UserWith(stored), input));
        }
    }
}
