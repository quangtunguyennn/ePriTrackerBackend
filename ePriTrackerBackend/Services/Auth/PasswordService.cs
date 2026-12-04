using ePriTrackerBackend.Models.Entities;
using Microsoft.AspNetCore.Identity;

namespace ePriTrackerBackend.Services.Auth
{
    public enum PasswordCheckResult
    {
        Failed,
        Success,
        /// <summary>Correct password but stored in an old format (plain text / old algorithm) → should be re-hashed and saved.</summary>
        SuccessRehashNeeded
    }

    public interface IPasswordService
    {
        string Hash(User user, string password);
        PasswordCheckResult Verify(User user, string password);
    }

    /// <summary>
    /// Hashes passwords with ASP.NET Core Identity's PasswordHasher (PBKDF2).
    /// Still accepts old plain-text accounts so they migrate gradually when users sign in.
    /// </summary>
    public class PasswordService : IPasswordService
    {
        private readonly PasswordHasher<User> _hasher = new PasswordHasher<User>();

        public string Hash(User user, string password) => _hasher.HashPassword(user, password);

        public PasswordCheckResult Verify(User user, string password)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(user?.Password)) return PasswordCheckResult.Failed;

            try
            {
                var result = _hasher.VerifyHashedPassword(user, user.Password, password);
                if (result == PasswordVerificationResult.Success) return PasswordCheckResult.Success;
                if (result == PasswordVerificationResult.SuccessRehashNeeded) return PasswordCheckResult.SuccessRehashNeeded;
            }
            catch (FormatException) { /* not a (Base64) hash → old plain-text password */ }

            return user.Password == password ? PasswordCheckResult.SuccessRehashNeeded : PasswordCheckResult.Failed;
        }
    }
}
