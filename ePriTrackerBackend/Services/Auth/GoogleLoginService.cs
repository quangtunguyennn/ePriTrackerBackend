using System.Data;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Notification;
using Google.Apis.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace ePriTrackerBackend.Services.Auth
{
    public enum GoogleLoginStatus
    {
        Success, OtpRequired, OtpSent, InvalidCredential, NotConfigured, InvalidOtp,
        ChallengeExpired, AttemptsExceeded, RateLimited, AccountUnavailable, LinkNotAllowed, Conflict
    }

    public sealed record GoogleLoginResult(
        GoogleLoginStatus Status, LoginResultDTO Login = null, string ChallengeId = null, string MaskedEmail = null);

    public interface IGoogleLoginService
    {
        Task<GoogleLoginResult> LoginAsync(string credential, CancellationToken cancellationToken = default);
        Task<GoogleLoginResult> VerifyAsync(string challengeId, string code, CancellationToken cancellationToken = default);
        Task<GoogleLoginResult> ResendAsync(string challengeId, CancellationToken cancellationToken = default);
    }

    public interface IGoogleCredentialValidator
    {
        Task<GoogleJsonWebSignature.Payload> ValidateAsync(string credential, string clientId);
    }

    public sealed class GoogleCredentialValidator : IGoogleCredentialValidator
    {
        public Task<GoogleJsonWebSignature.Payload> ValidateAsync(string credential, string clientId)
            => GoogleJsonWebSignature.ValidateAsync(credential, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = new[] { clientId }
            });
    }

    public sealed class GoogleLoginService : IGoogleLoginService
    {
        private const int MaxAttempts = 5;
        private const int MaxSends = 5;
        private readonly IConfiguration _config;
        private readonly ePriTrackerContext _db;
        private readonly IJwtTokenService _tokens;
        private readonly IGoogleCredentialValidator _validator;
        private readonly IVerificationEmailSender _email;
        private readonly IUserRepository _users;
        private readonly byte[] _key;

        public GoogleLoginService(IConfiguration config, ePriTrackerContext db, IJwtTokenService tokens,
            IGoogleCredentialValidator validator, IVerificationEmailSender email, IUserRepository users)
        {
            _config = config;
            _db = db;
            _tokens = tokens;
            _validator = validator;
            _email = email;
            _users = users;
            _key = SecretsConfiguration.GetJwtSigningKey(config);
        }

        public async Task<GoogleLoginResult> LoginAsync(string credential, CancellationToken cancellationToken = default)
        {
            string clientId = _config["Authentication:Google:ClientId"];
            if (string.IsNullOrWhiteSpace(clientId)) return new(GoogleLoginStatus.NotConfigured);
            GoogleJsonWebSignature.Payload payload;
            try
            {
                payload = await _validator.ValidateAsync(credential, clientId);
            }
            catch (InvalidJwtException)
            {
                return new(GoogleLoginStatus.InvalidCredential);
            }

            if (payload == null || !payload.EmailVerified || string.IsNullOrWhiteSpace(payload.Email) ||
                payload.Email.Trim().Length > 255 || !new EmailAddressAttribute().IsValid(payload.Email.Trim()) ||
                string.IsNullOrWhiteSpace(payload.Subject) || payload.Subject.Length > 255)
                return new(GoogleLoginStatus.InvalidCredential);

            string email = payload.Email.Trim().ToLowerInvariant();
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var linked = await _db.User.FirstOrDefaultAsync(u => u.GoogleSubject == payload.Subject, cancellationToken);
            if (linked != null)
            {
                if (!string.Equals(linked.GoogleSubject, payload.Subject, StringComparison.Ordinal))
                    return new(GoogleLoginStatus.Conflict);
                if (linked.IsActive != true) return new(GoogleLoginStatus.AccountUnavailable);
                var login = await CreateLoginAsync(linked, cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return new(GoogleLoginStatus.Success, login);
            }

            var existing = await _db.User.FirstOrDefaultAsync(u => u.NormalizedEmail == email, cancellationToken);
            if (existing != null)
            {
                if (!string.Equals(existing.NormalizedEmail, email, StringComparison.Ordinal))
                    return new(GoogleLoginStatus.Conflict);
                if (existing.IsActive != true) return new(GoogleLoginStatus.AccountUnavailable);
                if (existing.GoogleSubject != null) return new(GoogleLoginStatus.Conflict);
                if (await IsAdminAsync(existing.UserId, cancellationToken)) return new(GoogleLoginStatus.LinkNotAllowed);
            }

            var now = DateTime.UtcNow;
            var challenge = await _db.GoogleVerificationChallenge.FirstOrDefaultAsync(c => c.Email == email, cancellationToken);
            if (challenge != null && !string.Equals(challenge.Email, email, StringComparison.Ordinal))
                return new(GoogleLoginStatus.Conflict);
            if (challenge != null && challenge.ExpiresAt > now)
            {
                if (challenge.Attempts >= MaxAttempts) return new(GoogleLoginStatus.AttemptsExceeded);
                if (challenge.SendCount >= MaxSends || challenge.SentAt > now.AddMinutes(-1))
                    return new(GoogleLoginStatus.RateLimited);
            }
            else
            {
                if (challenge == null)
                {
                    challenge = new GoogleVerificationChallenge { Id = Guid.NewGuid(), Email = email };
                    _db.GoogleVerificationChallenge.Add(challenge);
                }
                challenge.ExpiresAt = now.AddMinutes(20);
                challenge.Attempts = 0;
                challenge.SendCount = 0;
            }

            string challengeId = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
            challenge.Subject = payload.Subject;
            challenge.ExpectedUserId = existing?.UserId;
            challenge.FirstName = Name(payload.GivenName, "Google");
            challenge.LastName = Name(payload.FamilyName, "User");
            challenge.ChallengeHash = Hash("challenge", challengeId);
            challenge.Consumed = false;
            await SendCodeAsync(challenge, challengeId, now, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(GoogleLoginStatus.OtpRequired, ChallengeId: challengeId, MaskedEmail: MaskEmail(email));
        }

        public async Task<GoogleLoginResult> ResendAsync(string challengeId, CancellationToken cancellationToken = default)
        {
            if (!ValidChallengeId(challengeId)) return new(GoogleLoginStatus.ChallengeExpired);
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var challenge = await FindChallengeAsync(challengeId, cancellationToken);
            var now = DateTime.UtcNow;
            if (challenge == null || challenge.Consumed || challenge.ExpiresAt <= now)
                return new(GoogleLoginStatus.ChallengeExpired);
            if (challenge.Attempts >= MaxAttempts) return new(GoogleLoginStatus.AttemptsExceeded);
            if (challenge.SendCount >= MaxSends || challenge.SentAt > now.AddMinutes(-1))
                return new(GoogleLoginStatus.RateLimited);

            await SendCodeAsync(challenge, challengeId, now, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(GoogleLoginStatus.OtpSent);
        }

        public async Task<GoogleLoginResult> VerifyAsync(string challengeId, string code, CancellationToken cancellationToken = default)
        {
            if (!ValidChallengeId(challengeId)) return new(GoogleLoginStatus.ChallengeExpired);
            if (code == null || code.Length != 6 || code.Any(c => c < '0' || c > '9'))
                return new(GoogleLoginStatus.InvalidOtp);
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var challenge = await FindChallengeAsync(challengeId, cancellationToken);
            var now = DateTime.UtcNow;
            if (challenge == null || challenge.Consumed || challenge.ExpiresAt <= now)
                return new(GoogleLoginStatus.ChallengeExpired);
            if (challenge.Attempts >= MaxAttempts) return new(GoogleLoginStatus.AttemptsExceeded);
            if (challenge.CodeExpiresAt <= now) return new(GoogleLoginStatus.InvalidOtp);
            if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(challenge.CodeHash), Convert.FromHexString(Hash("google-otp", challengeId + ":" + code))))
            {
                challenge.Attempts++;
                await _db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return new(challenge.Attempts >= MaxAttempts ? GoogleLoginStatus.AttemptsExceeded : GoogleLoginStatus.InvalidOtp);
            }

            var subjectOwner = await _db.User.FirstOrDefaultAsync(u => u.GoogleSubject == challenge.Subject, cancellationToken);
            var user = await _db.User.FirstOrDefaultAsync(u => u.NormalizedEmail == challenge.Email, cancellationToken);
            if (subjectOwner != null || (user != null && !string.Equals(user.NormalizedEmail, challenge.Email, StringComparison.Ordinal)) ||
                (challenge.ExpectedUserId == null && user != null) ||
                (challenge.ExpectedUserId != null && (user == null || user.UserId != challenge.ExpectedUserId)))
                return new(GoogleLoginStatus.Conflict);

            if (user != null)
            {
                if (user.IsActive != true) return new(GoogleLoginStatus.AccountUnavailable);
                if (user.GoogleSubject != null) return new(GoogleLoginStatus.Conflict);
                if (await IsAdminAsync(user.UserId, cancellationToken)) return new(GoogleLoginStatus.LinkNotAllowed);
                user.GoogleSubject = challenge.Subject;
                user.EmailVerified = true;
                user.EmailVerificationHash = null;
                user.EmailVerificationExpiresAt = null;
            }
            else
            {
                var role = await _users.FindRoleByNameAsync(Role.DefaultUserRoleName, cancellationToken)
                    ?? throw new DefaultRoleUnavailableException();
                user = new User
                {
                    UserId = Guid.NewGuid(), Email = challenge.Email, FirstName = challenge.FirstName,
                    LastName = challenge.LastName, Password = "", IsActive = true, EmailVerified = true,
                    GoogleSubject = challenge.Subject, CreatedAt = DateTime.Now
                };
                _db.User.Add(user);
                _db.UserRole.Add(new UserRole { Id = Guid.NewGuid(), UserId = user.UserId, RoleId = role.RoleId });
            }

            challenge.Consumed = true;
            await _db.SaveChangesAsync(cancellationToken);
            var login = await CreateLoginAsync(user, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(GoogleLoginStatus.Success, login);
        }

        private async Task SendCodeAsync(GoogleVerificationChallenge challenge, string challengeId, DateTime now, CancellationToken cancellationToken)
        {
            string code;
            string hash;
            do
            {
                code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
                hash = Hash("google-otp", challengeId + ":" + code);
            } while (hash == challenge.CodeHash);
            challenge.CodeHash = hash;
            challenge.CodeExpiresAt = now.AddMinutes(10);
            challenge.SentAt = now;
            challenge.SendCount++;
            await _db.SaveChangesAsync(cancellationToken);
            await _email.SendVerificationCodeAsync(challenge.Email, code);
        }

        private Task<GoogleVerificationChallenge> FindChallengeAsync(string challengeId, CancellationToken cancellationToken)
        {
            string hash = Hash("challenge", challengeId);
            return _db.GoogleVerificationChallenge.FirstOrDefaultAsync(c => c.ChallengeHash == hash, cancellationToken);
        }

        private Task<bool> IsAdminAsync(Guid userId, CancellationToken cancellationToken)
            => _db.UserRole.AnyAsync(ur => ur.UserId == userId && ur.Role.RoleName == "Admin", cancellationToken);

        private async Task<LoginResultDTO> CreateLoginAsync(User user, CancellationToken cancellationToken)
        {
            var roles = await _db.UserRole.Where(ur => ur.UserId == user.UserId)
                .Select(ur => ur.Role.RoleName).ToListAsync(cancellationToken);
            return new LoginResultDTO { Token = _tokens.CreateToken(user, roles), Roles = roles };
        }

        private string Hash(string purpose, string value)
            => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{purpose}:{value}")));

        private static bool ValidChallengeId(string value)
            => value != null && value.Length == 43 && value.All(c =>
                (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_');

        private static string Name(string value, string fallback)
        {
            value = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
            return value.Length > 50 ? value.Substring(0, 50) : value;
        }

        private static string MaskEmail(string email)
        {
            int at = email.LastIndexOf('@');
            return at > 0 ? email.Substring(0, 1) + "***" + email.Substring(at) : "***";
        }
    }
}
