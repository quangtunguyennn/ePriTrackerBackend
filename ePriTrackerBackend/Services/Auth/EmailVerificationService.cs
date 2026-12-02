using System.Security.Cryptography;
using System.Text;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Services.Notification;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Services.Auth
{
    public interface IEmailVerificationService
    {
        Task SendAsync(string email);
        Task<bool> VerifyAsync(string email, string code);
    }

    public sealed class EmailVerificationService : IEmailVerificationService
    {
        private readonly ePriTrackerContext _db;
        private readonly IVerificationEmailSender _email;
        private readonly byte[] _key;

        public EmailVerificationService(ePriTrackerContext db, IVerificationEmailSender email, IConfiguration config)
        {
            _db = db;
            _email = email;
            _key = SecretsConfiguration.GetJwtSigningKey(config);
        }

        private string Hash(Guid userId, string code)
            => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{userId}:{code}")));

        public async Task SendAsync(string email)
        {
            var user = await _db.User.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedEmail == email.Trim().ToLowerInvariant() && !u.EmailVerified);
            if (user == null) return;

            var now = DateTime.UtcNow;
            string code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            string hash = Hash(user.UserId, code);
            int updated = await _db.User.Where(u => u.UserId == user.UserId && !u.EmailVerified &&
                    (u.EmailVerificationSentAt == null || u.EmailVerificationSentAt <= now.AddMinutes(-1)))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(u => u.EmailVerificationHash, hash)
                    .SetProperty(u => u.EmailVerificationExpiresAt, now.AddMinutes(10))
                    .SetProperty(u => u.EmailVerificationSentAt, now)
                    .SetProperty(u => u.EmailVerificationAttempts, 0));
            if (updated != 0) await _email.SendVerificationCodeAsync(user.Email, code);
        }

        public async Task<bool> VerifyAsync(string email, string code)
        {
            if (code == null || code.Length != 6 || code.Any(c => c < '0' || c > '9')) return false;
            var user = await _db.User.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedEmail == email.Trim().ToLowerInvariant() && !u.EmailVerified);
            if (user == null) return false;
            var now = DateTime.UtcNow;
            string hash = Hash(user.UserId, code);
            var eligible = _db.User.Where(u => u.UserId == user.UserId && !u.EmailVerified &&
                u.EmailVerificationExpiresAt > now && u.EmailVerificationAttempts < 5);
            int updated = await eligible.Where(u => u.EmailVerificationHash == hash)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailVerified, true)
                    .SetProperty(u => u.EmailVerificationHash, (string)null)
                    .SetProperty(u => u.EmailVerificationExpiresAt, (DateTime?)null));
            if (updated == 1) return true;
            await eligible.Where(u => u.EmailVerificationHash != hash)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailVerificationAttempts, u => u.EmailVerificationAttempts + 1));
            return false;
        }
    }
}
