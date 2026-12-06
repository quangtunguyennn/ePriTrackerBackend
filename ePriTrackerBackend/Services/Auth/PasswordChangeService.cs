using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Notification;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace ePriTrackerBackend.Services.Auth
{
    public enum PasswordChangeStatus
    {
        Ready,
        OtpRequired,
        OtpSent,
        PasswordChanged,
        InvalidCurrentPassword,
        InvalidPassword,
        InvalidOtp,
        ChallengeExpired,
        AttemptsExceeded,
        RateLimited,
        PasswordNotSet,
        NotEligible,
        AccountUnavailable,
        CredentialsChanged,
        ConcurrentRequest,
        EmailUnavailable,
        DeliveryUncertain
    }

    public sealed record PasswordChangeResult(
        PasswordChangeStatus Status,
        string ChallengeId = null,
        string MaskedEmail = null,
        int RetryAfterSeconds = 0);

    public interface IPasswordChangeService
    {
        Task<PasswordChangeResult> StartAsync(Guid userId, string currentPassword, string clientIp, CancellationToken cancellationToken = default);
        Task<PasswordChangeResult> ResendAsync(Guid userId, string challengeId, string clientIp, CancellationToken cancellationToken = default);
        Task<PasswordChangeResult> VerifyAsync(Guid userId, string challengeId, string code, string newPassword, string clientIp, CancellationToken cancellationToken = default);
    }

    public sealed class PasswordChangeService : IPasswordChangeService
    {
        private const int MaxAttempts = 5;
        private const int MaxSends = 5;
        private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan SendCooldown = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan ThrottleWindow = TimeSpan.FromMinutes(15);

        private readonly ePriTrackerContext _db;
        private readonly IPasswordService _passwords;
        private readonly IPasswordChangeEmailSender _email;
        private readonly NotificationConnectionRegistry _connections;
        private readonly IUserSessionStateCache _sessionStates;
        private readonly byte[] _key;

        public PasswordChangeService(
            ePriTrackerContext db,
            IPasswordService passwords,
            IPasswordChangeEmailSender email,
            NotificationConnectionRegistry connections,
            IConfiguration config,
            IUserSessionStateCache sessionStates = null)
        {
            _sessionStates = sessionStates;
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _passwords = passwords ?? throw new ArgumentNullException(nameof(passwords));
            _email = email ?? throw new ArgumentNullException(nameof(email));
            _connections = connections ?? throw new ArgumentNullException(nameof(connections));
            _key = SecretsConfiguration.GetJwtSigningKey(config);
        }

        public async Task<PasswordChangeResult> StartAsync(
            Guid userId,
            string currentPassword,
            string clientIp,
            CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            PasswordChangeChallenge challenge;
            User user;
            string challengeId;
            string code;
            string deliveryId;

            await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
            {
                var eligibility = await FindEligibleUserAsync(userId, cancellationToken);
                user = eligibility.User;
                if (eligibility.Status != PasswordChangeStatus.Ready)
                    return new(eligibility.Status);

                int retryAfter = await ConsumeThrottleAsync(userId, clientIp, "start", 5, 10, now, cancellationToken);
                if (retryAfter > 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: retryAfter);
                }

                if (string.IsNullOrEmpty(currentPassword))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.InvalidCurrentPassword);
                }

                var passwordCheck = _passwords.Verify(user, currentPassword);
                if (passwordCheck == PasswordCheckResult.Failed)
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.InvalidCurrentPassword);
                }

                if (passwordCheck == PasswordCheckResult.SuccessRehashNeeded)
                    user.Password = _passwords.Hash(user, currentPassword);

                challenge = await _db.PasswordChangeChallenge.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
                bool resetChallenge = challenge == null
                    || challenge.Consumed
                    || challenge.ExpiresAt <= now
                    || challenge.CredentialVersion != user.CredentialVersion;
                if (resetChallenge)
                {
                    if (challenge == null)
                    {
                        challenge = new PasswordChangeChallenge { UserId = userId };
                        _db.PasswordChangeChallenge.Add(challenge);
                    }
                    challenge.ExpiresAt = now.Add(ChallengeLifetime);
                    challenge.Attempts = 0;
                    challenge.SendCount = 0;
                    challenge.Consumed = false;
                }
                else
                {
                    if (challenge.Attempts >= MaxAttempts)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return new(PasswordChangeStatus.AttemptsExceeded);
                    }
                    if (challenge.SendCount >= MaxSends || challenge.SentAt > now.Subtract(SendCooldown))
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: CooldownRemaining(challenge.SentAt, now));
                    }
                }

                challengeId = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
                challenge.Email = user.NormalizedEmail;
                challenge.CredentialVersion = user.CredentialVersion;
                challenge.ChallengeHash = ChallengeHash(userId, challengeId);
                code = PrepareDelivery(challenge, challengeId, now, out deliveryId);
                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return await DeliverAndActivateAsync(userId, challengeId, deliveryId, code, true, cancellationToken);
        }

        public async Task<PasswordChangeResult> ResendAsync(
            Guid userId,
            string challengeId,
            string clientIp,
            CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            string code;
            string deliveryId;

            await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
            {
                var eligibility = await FindEligibleUserAsync(userId, cancellationToken);
                if (eligibility.Status != PasswordChangeStatus.Ready)
                    return new(eligibility.Status);

                int retryAfter = await ConsumeThrottleAsync(userId, clientIp, "resend", 5, 10, now, cancellationToken);
                if (retryAfter > 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: retryAfter);
                }

                if (!ValidChallengeId(challengeId))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.ChallengeExpired);
                }

                var challenge = await FindChallengeAsync(userId, challengeId, cancellationToken);
                var status = ValidateChallenge(challenge, eligibility.User, now);
                if (status != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(status.Value);
                }
                if (challenge.Attempts >= MaxAttempts)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.AttemptsExceeded);
                }
                if (challenge.SendCount >= MaxSends)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: RetryUntil(challenge.ExpiresAt, now));
                }
                if (challenge.SentAt > now.Subtract(SendCooldown))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: CooldownRemaining(challenge.SentAt, now));
                }

                code = PrepareDelivery(challenge, challengeId, now, out deliveryId);
                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return await DeliverAndActivateAsync(userId, challengeId, deliveryId, code, false, cancellationToken);
        }

        public async Task<PasswordChangeResult> VerifyAsync(
            Guid userId,
            string challengeId,
            string code,
            string newPassword,
            string clientIp,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8 || newPassword.Length > 256)
                return new(PasswordChangeStatus.InvalidPassword);

            var now = DateTime.UtcNow;
            int newCredentialVersion;
            await using (var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
            {
                var eligibility = await FindEligibleUserAsync(userId, cancellationToken);
                var user = eligibility.User;
                if (eligibility.Status != PasswordChangeStatus.Ready)
                    return new(eligibility.Status);

                int retryAfter = await ConsumeThrottleAsync(userId, clientIp, "verify", 5, 10, now, cancellationToken);
                if (retryAfter > 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.RateLimited, RetryAfterSeconds: retryAfter);
                }

                if (!ValidChallengeId(challengeId))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.ChallengeExpired);
                }
                var challenge = await FindChallengeAsync(userId, challengeId, cancellationToken);
                var status = ValidateChallenge(challenge, user, now);
                if (status != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(status.Value);
                }
                if (challenge.PendingDeliveryId != null || string.IsNullOrEmpty(challenge.CodeHash))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.DeliveryUncertain);
                }
                if (code == null || code.Length != 6 || code.Any(c => c < '0' || c > '9'))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.InvalidOtp);
                }
                if (challenge.Attempts >= MaxAttempts)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.AttemptsExceeded);
                }
                if (challenge.CodeExpiresAt <= now)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(PasswordChangeStatus.InvalidOtp);
                }

                var suppliedHash = CodeHash(userId, challengeId, code);
                if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(challenge.CodeHash),
                    Convert.FromHexString(suppliedHash)))
                {
                    challenge.Attempts++;
                    await _db.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new(challenge.Attempts >= MaxAttempts
                        ? PasswordChangeStatus.AttemptsExceeded
                        : PasswordChangeStatus.InvalidOtp);
                }

                user.Password = _passwords.Hash(user, newPassword);
                user.CredentialVersion = checked(user.CredentialVersion + 1);
                challenge.Consumed = true;
                challenge.PendingDeliveryId = null;
                newCredentialVersion = user.CredentialVersion;
                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            _sessionStates?.Invalidate(userId);   // tokens with the old credential version stop working on the very next request
            _connections.AbortUserSessionsBeforeVersion(userId, newCredentialVersion);
            return new(PasswordChangeStatus.PasswordChanged);
        }

        private async Task<(User User, PasswordChangeStatus Status)> FindEligibleUserAsync(
            Guid userId,
            CancellationToken cancellationToken,
            bool asTracking = true)
        {
            var userQuery = asTracking ? _db.User : _db.User.AsNoTracking();
            var user = await userQuery.FirstOrDefaultAsync(u => u.UserId == userId, cancellationToken);
            if (user == null || user.IsActive != true)
                return (null, PasswordChangeStatus.AccountUnavailable);
            if (!user.EmailVerified)
                return (null, PasswordChangeStatus.NotEligible);

            bool isAdmin = await _db.UserRole.AnyAsync(
                ur => ur.UserId == userId && ur.Role.RoleName == "Admin", cancellationToken);
            bool isUser = await _db.UserRole.AnyAsync(
                ur => ur.UserId == userId && ur.Role.RoleName == "User", cancellationToken);
            if (isAdmin || !isUser)
                return (null, PasswordChangeStatus.NotEligible);
            if (string.IsNullOrEmpty(user.Password))
                return (null, PasswordChangeStatus.PasswordNotSet);

            return (user, PasswordChangeStatus.Ready);
        }

        private async Task<int> ConsumeThrottleAsync(
            Guid userId,
            string clientIp,
            string operation,
            int accountLimit,
            int ipLimit,
            DateTime now,
            CancellationToken cancellationToken)
        {
            var accountKey = Hash("password-change-throttle-account", $"{userId}:{operation}");
            var ipKey = Hash("password-change-throttle-ip", $"{clientIp ?? "unknown"}:{operation}");
            var keys = new[] { accountKey, ipKey };
            await _db.PasswordChangeThrottle
                .Where(t => t.WindowStartedAt <= now.Subtract(ThrottleWindow))
                .ExecuteDeleteAsync(cancellationToken);
            var rows = await _db.PasswordChangeThrottle
                .Where(t => keys.Contains(t.Key))
                .ToDictionaryAsync(t => t.Key, cancellationToken);
            var windowStart = now.Subtract(ThrottleWindow);

            int retryAfter = 0;
            CheckThrottle(rows, accountKey, accountLimit, windowStart, now, ref retryAfter);
            CheckThrottle(rows, ipKey, ipLimit, windowStart, now, ref retryAfter);
            if (retryAfter > 0) return retryAfter;

            IncrementThrottle(rows, accountKey, now);
            IncrementThrottle(rows, ipKey, now);
            await _db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        private static void CheckThrottle(
            IReadOnlyDictionary<string, PasswordChangeThrottle> rows,
            string key,
            int limit,
            DateTime windowStart,
            DateTime now,
            ref int retryAfter)
        {
            if (rows.TryGetValue(key, out var row)
                && row.WindowStartedAt > windowStart
                && row.RequestCount >= limit)
            {
                retryAfter = Math.Max(retryAfter, RetryUntil(row.WindowStartedAt.Add(ThrottleWindow), now));
            }
        }

        private void IncrementThrottle(
            IDictionary<string, PasswordChangeThrottle> rows,
            string key,
            DateTime now)
        {
            if (!rows.TryGetValue(key, out var row))
            {
                row = new PasswordChangeThrottle { Key = key, WindowStartedAt = now, RequestCount = 0 };
                _db.PasswordChangeThrottle.Add(row);
                rows.Add(key, row);
            }
            else if (row.WindowStartedAt <= now.Subtract(ThrottleWindow))
            {
                row.WindowStartedAt = now;
                row.RequestCount = 0;
            }

            row.RequestCount++;
        }

        private async Task<PasswordChangeResult> DeliverAndActivateAsync(
            Guid userId,
            string challengeId,
            string deliveryId,
            string code,
            bool initial,
            CancellationToken cancellationToken)
        {
            try
            {
                var user = await _db.User.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.UserId == userId, cancellationToken);
                if (user == null || user.IsActive != true)
                    return new(PasswordChangeStatus.AccountUnavailable);

                await _email.SendPasswordChangeCodeAsync(user.Email, code);
            }
            catch (VerificationEmailException ex)
            {
                return new(ex.DeliveryUncertain
                    ? PasswordChangeStatus.DeliveryUncertain
                    : PasswordChangeStatus.EmailUnavailable);
            }

            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var challenge = await FindChallengeAsync(userId, challengeId, cancellationToken);
            if (challenge == null || challenge.Consumed || challenge.PendingDeliveryId != deliveryId
                || challenge.ExpiresAt <= DateTime.UtcNow)
                return new(PasswordChangeStatus.ChallengeExpired);

            var eligibility = await FindEligibleUserAsync(userId, cancellationToken, asTracking: false);
            if (eligibility.Status != PasswordChangeStatus.Ready)
                return new(eligibility.Status);
            if (eligibility.User.CredentialVersion != challenge.CredentialVersion
                || !string.Equals(eligibility.User.NormalizedEmail, challenge.Email, StringComparison.Ordinal))
                return new(PasswordChangeStatus.CredentialsChanged);

            challenge.CodeHash = CodeHash(userId, challengeId, code);
            challenge.CodeExpiresAt = DateTime.UtcNow.Add(CodeLifetime);
            challenge.PendingDeliveryId = null;
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return initial
                ? new(PasswordChangeStatus.OtpRequired, challengeId, MaskEmail(eligibility.User.Email))
                : new(PasswordChangeStatus.OtpSent);
        }

        private string PrepareDelivery(
            PasswordChangeChallenge challenge,
            string challengeId,
            DateTime now,
            out string deliveryId)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            deliveryId = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
            challenge.CodeHash = "";
            challenge.CodeExpiresAt = now;
            challenge.SentAt = now;
            challenge.SendCount++;
            challenge.PendingDeliveryId = deliveryId;
            return code;
        }

        private PasswordChangeStatus? ValidateChallenge(PasswordChangeChallenge challenge, User user, DateTime now)
        {
            if (challenge == null || challenge.Consumed || challenge.ExpiresAt <= now
                || !string.Equals(challenge.Email, user.NormalizedEmail, StringComparison.Ordinal))
                return PasswordChangeStatus.ChallengeExpired;
            if (challenge.CredentialVersion != user.CredentialVersion)
                return PasswordChangeStatus.CredentialsChanged;
            return null;
        }

        private Task<PasswordChangeChallenge> FindChallengeAsync(
            Guid userId,
            string challengeId,
            CancellationToken cancellationToken)
        {
            var hash = ChallengeHash(userId, challengeId);
            return _db.PasswordChangeChallenge.FirstOrDefaultAsync(
                c => c.UserId == userId && c.ChallengeHash == hash, cancellationToken);
        }

        private string ChallengeHash(Guid userId, string challengeId)
            => Hash("password-change-challenge", $"{userId}:{challengeId}");

        private string CodeHash(Guid userId, string challengeId, string code)
            => Hash("password-change-otp", $"{userId}:{challengeId}:{code}");

        private string Hash(string purpose, string value)
            => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{purpose}:{value}")));

        private static bool ValidChallengeId(string value)
            => value != null && value.Length == 43 && value.All(c =>
                (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_');

        private static int CooldownRemaining(DateTime sentAt, DateTime now)
            => RetryUntil(sentAt.Add(SendCooldown), now);

        private static int RetryUntil(DateTime until, DateTime now)
            => Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));

        private static string MaskEmail(string email)
        {
            int at = email.LastIndexOf('@');
            return at > 0 ? email.Substring(0, 1) + "***" + email.Substring(at) : "***";
        }
    }
}
