using System.Security.Cryptography;
using System.Text;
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

            // A real hash is ONLY checked with the hasher. Comparing it as plain text would let anyone who has
            // the stored hash (DB backup, leaked row) sign in by typing the hash itself as the password.
            if (IsIdentityHash(user.Password))
            {
                return _hasher.VerifyHashedPassword(user, user.Password, password) switch
                {
                    PasswordVerificationResult.Success => PasswordCheckResult.Success,
                    PasswordVerificationResult.SuccessRehashNeeded => PasswordCheckResult.SuccessRehashNeeded,
                    _ => PasswordCheckResult.Failed
                };
            }

            // Old account still stored as plain text → compare in constant time; the caller re-hashes it on success
            return FixedTimeEquals(user.Password, password) ? PasswordCheckResult.SuccessRehashNeeded : PasswordCheckResult.Failed;
        }

        /// <summary>
        /// Whether the stored value has the format of an ASP.NET Core Identity hash (Base64 of: 0x00 + 48 bytes for v2,
        /// or 0x01 + header + salt + subkey for v3). Old plain-text passwords never match this format in practice.
        /// </summary>
        internal static bool IsIdentityHash(string stored)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(stored); }
            catch (FormatException) { return false; }

            return (bytes.Length == 49 && bytes[0] == 0x00)   // v2: marker + 16-byte salt + 32-byte subkey
                || (bytes.Length >= 29 && bytes[0] == 0x01);  // v3: marker + 12-byte header + salt (≥ 16 bytes) + subkey
        }

        private static bool FixedTimeEquals(string a, string b)
            => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}
