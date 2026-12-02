using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Notification;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace ePriTrackerBackend.Services.Auth
{
    public enum PasswordSetupStatus
    {
        Success, OtpRequired, OtpSent, InvalidOtp, InvalidPassword, ChallengeExpired,
        AttemptsExceeded, RateLimited, AlreadyHasPassword, NotEligible, AccountUnavailable
    }

    public sealed record PasswordSetupResult(PasswordSetupStatus Status, string ChallengeId = null, string MaskedEmail = null);

    public interface IPasswordSetupService
    {
        Task<PasswordSetupResult> StartAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<PasswordSetupResult> ResendAsync(Guid userId, string challengeId, CancellationToken cancellationToken = default);
        Task<PasswordSetupResult> VerifyAsync(Guid userId, string challengeId, string code, string password, CancellationToken cancellationToken = default);
    }

    public sealed class PasswordSetupService : IPasswordSetupService
    {
        private const int MaxAttempts = 5;
        private const int MaxSends = 5;
        private readonly ePriTrackerContext _db;
        private readonly IPasswordService _passwords;
        private readonly IPasswordSetupEmailSender _email;
        private readonly byte[] _key;

        public PasswordSetupService(ePriTrackerContext db, IPasswordService passwords, IPasswordSetupEmailSender email, IConfiguration config)
        {
            _db = db;
            _passwords = passwords;
            _email = email;
            _key = SecretsConfiguration.GetJwtSigningKey(config);
        }

        public async Task<PasswordSetupResult> StartAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var (user, status) = await EligibleUserAsync(userId, cancellationToken);
            if (status != PasswordSetupStatus.Success) return new(status);
            var now = DateTime.UtcNow;
            var challenge = await _db.PasswordSetupChallenge.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (challenge != null && challenge.ExpiresAt > now)
            {
                if (challenge.Attempts >= MaxAttempts) return new(PasswordSetupStatus.AttemptsExceeded);
                if (challenge.SendCount >= MaxSends || challenge.SentAt > now.AddMinutes(-1))
                    return new(PasswordSetupStatus.RateLimited);
            }
            else
            {
                if (challenge == null)
                {
                    challenge = new PasswordSetupChallenge { UserId = userId };
                    _db.PasswordSetupChallenge.Add(challenge);
                }
                challenge.ExpiresAt = now.AddMinutes(20);
                challenge.Attempts = 0;
                challenge.SendCount = 0;
            }

            string challengeId = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
            challenge.Email = user.NormalizedEmail;
            challenge.ChallengeHash = Hash("password-setup-challenge", $"{userId}:{challengeId}");
            challenge.Consumed = false;
            await SendCodeAsync(user, challenge, challengeId, now, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(PasswordSetupStatus.OtpRequired, challengeId, MaskEmail(user.Email));
        }

        public async Task<PasswordSetupResult> ResendAsync(Guid userId, string challengeId, CancellationToken cancellationToken = default)
        {
            if (!ValidChallengeId(challengeId)) return new(PasswordSetupStatus.ChallengeExpired);
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var (user, status) = await EligibleUserAsync(userId, cancellationToken);
            if (status != PasswordSetupStatus.Success) return new(status);
            var challenge = await FindChallengeAsync(userId, challengeId, cancellationToken);
            var now = DateTime.UtcNow;
            if (challenge == null || challenge.Consumed || challenge.ExpiresAt <= now ||
                !string.Equals(challenge.Email, user.NormalizedEmail, StringComparison.Ordinal))
                return new(PasswordSetupStatus.ChallengeExpired);
            if (challenge.Attempts >= MaxAttempts) return new(PasswordSetupStatus.AttemptsExceeded);
            if (challenge.SendCount >= MaxSends || challenge.SentAt > now.AddMinutes(-1))
                return new(PasswordSetupStatus.RateLimited);
            await SendCodeAsync(user, challenge, challengeId, now, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(PasswordSetupStatus.OtpSent);
        }

        public async Task<PasswordSetupResult> VerifyAsync(Guid userId, string challengeId, string code, string password, CancellationToken cancellationToken = default)
        {
            if (!ValidChallengeId(challengeId)) return new(PasswordSetupStatus.ChallengeExpired);
            if (string.IsNullOrWhiteSpace(password) || password.Length < 8 || password.Length > 256)
                return new(PasswordSetupStatus.InvalidPassword);
            if (code == null || code.Length != 6 || code.Any(c => c < '0' || c > '9'))
                return new(PasswordSetupStatus.InvalidOtp);
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var (user, status) = await EligibleUserAsync(userId, cancellationToken);
            if (status != PasswordSetupStatus.Success) return new(status);
            var challenge = await FindChallengeAsync(userId, challengeId, cancellationToken);
            var now = DateTime.UtcNow;
            if (challenge == null || challenge.Consumed || challenge.ExpiresAt <= now ||
                !string.Equals(challenge.Email, user.NormalizedEmail, StringComparison.Ordinal))
                return new(PasswordSetupStatus.ChallengeExpired);
            if (challenge.Attempts >= MaxAttempts) return new(PasswordSetupStatus.AttemptsExceeded);
            if (challenge.CodeExpiresAt <= now) return new(PasswordSetupStatus.InvalidOtp);
            string hash = CodeHash(userId, challengeId, code);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(challenge.CodeHash), Convert.FromHexString(hash)))
            {
                challenge.Attempts++;
                await _db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return new(challenge.Attempts >= MaxAttempts ? PasswordSetupStatus.AttemptsExceeded : PasswordSetupStatus.InvalidOtp);
            }

            user.Password = _passwords.Hash(user, password);
            challenge.Consumed = true;
            await _db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(PasswordSetupStatus.Success);
        }

        private async Task<(User User, PasswordSetupStatus Status)> EligibleUserAsync(Guid userId, CancellationToken cancellationToken)
        {
            var user = await _db.User.FirstOrDefaultAsync(u => u.UserId == userId, cancellationToken);
            if (user == null || user.IsActive != true) return (null, PasswordSetupStatus.AccountUnavailable);
            if (!string.IsNullOrEmpty(user.Password)) return (null, PasswordSetupStatus.AlreadyHasPassword);
            if (!user.EmailVerified || string.IsNullOrWhiteSpace(user.GoogleSubject))
                return (null, PasswordSetupStatus.NotEligible);
            bool isAdmin = await _db.UserRole.AnyAsync(ur => ur.UserId == userId && ur.Role.RoleName == "Admin", cancellationToken);
            return isAdmin ? (null, PasswordSetupStatus.NotEligible) : (user, PasswordSetupStatus.Success);
        }

        private async Task SendCodeAsync(User user, PasswordSetupChallenge challenge, string challengeId, DateTime now, CancellationToken cancellationToken)
        {
            string code;
            string hash;
            do
            {
                code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
                hash = CodeHash(user.UserId, challengeId, code);
            } while (hash == challenge.CodeHash);
            challenge.CodeHash = hash;
            challenge.CodeExpiresAt = now.AddMinutes(10);
            challenge.SentAt = now;
            challenge.SendCount++;
            await _db.SaveChangesAsync(cancellationToken);
            await _email.SendPasswordSetupCodeAsync(user.Email, code);
        }

        private Task<PasswordSetupChallenge> FindChallengeAsync(Guid userId, string challengeId, CancellationToken cancellationToken)
        {
            string hash = Hash("password-setup-challenge", $"{userId}:{challengeId}");
            return _db.PasswordSetupChallenge.FirstOrDefaultAsync(c => c.UserId == userId && c.ChallengeHash == hash, cancellationToken);
        }

        private string CodeHash(Guid userId, string challengeId, string code)
            => Hash("password-setup-otp", $"{userId}:{challengeId}:{code}");

        private string Hash(string purpose, string value)
            => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{purpose}:{value}")));

        private static bool ValidChallengeId(string value)
            => value != null && value.Length == 43 && value.All(c =>
                (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_');

        private static string MaskEmail(string email)
        {
            int at = email.LastIndexOf('@');
            return at > 0 ? email.Substring(0, 1) + "***" + email.Substring(at) : "***";
        }
    }
}
