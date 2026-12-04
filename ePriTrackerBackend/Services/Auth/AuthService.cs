using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Services.Auth
{
    public sealed class DefaultRoleUnavailableException : Exception
    {
        public DefaultRoleUnavailableException() : base("The default User role is missing.") { }
    }

    public enum CurrentUserUpdateStatus
    {
        Success,
        AccountUnavailable,
        NotEligible
    }

    public sealed record CurrentUserUpdateResult(CurrentUserUpdateStatus Status, CurrentUserDTO User = null);

    public interface IAuthService
    {
        /// <returns>null if the email or password is wrong.</returns>
        Task<LoginResultDTO> LoginAsync(string email, string password);

        /// <returns>false if the email is already used.</returns>
        Task<bool> RegisterAsync(registerRequestDTO request);

        /// <returns>null if the user was not found.</returns>
        Task<CurrentUserDTO> GetCurrentUserAsync(Guid userId);

        Task<CurrentUserUpdateResult> UpdateCurrentUserAsync(Guid userId, string firstName, string lastName);
    }

    public class AuthService : IAuthService
    {
        private readonly IUserRepository _users;
        private readonly IPasswordService _passwords;
        private readonly IJwtTokenService _tokens;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IEmailVerificationService _verification;

        public AuthService(IUserRepository users, IPasswordService passwords, IJwtTokenService tokens, IUnitOfWork unitOfWork, IEmailVerificationService verification)
        {
            _users = users ?? throw new ArgumentNullException(nameof(users));
            _passwords = passwords ?? throw new ArgumentNullException(nameof(passwords));
            _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _verification = verification ?? throw new ArgumentNullException(nameof(verification));
        }

        public async Task<LoginResultDTO> LoginAsync(string email, string password)
        {
            var user = await _users.FindByEmailAsync(email, asTracking: true);
            if (user == null || !user.EmailVerified || user.IsActive != true) return null;

            var check = _passwords.Verify(user, password);
            if (check == PasswordCheckResult.Failed) return null;

            if (check == PasswordCheckResult.SuccessRehashNeeded)
            {
                // Old account still stored as plain text (or an old hash) → re-hash and save (gradual migration)
                user.Password = _passwords.Hash(user, password);
                await _unitOfWork.SaveChangesAsync();
            }

            var roles = await _users.GetRoleNamesAsync(user.UserId);

            return new LoginResultDTO
            {
                Token = _tokens.CreateToken(user, roles),
                Roles = roles
            };
        }

        public async Task<bool> RegisterAsync(registerRequestDTO request)
        {
            if (await _users.EmailExistsAsync(request.Email)) return false;
            var defaultRole = await _users.FindRoleByNameAsync(Role.DefaultUserRoleName)
                ?? throw new DefaultRoleUnavailableException();

            // 1. Create the new user
            var newUser = new User()
            {
                UserId = Guid.NewGuid(),
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email.Trim(),
                Password = string.Empty, // the hash is set right below
                IsActive = true,
                CreatedAt = DateTime.Now,
                EmailVerified = false
            };
            newUser.Password = _passwords.Hash(newUser, request.Password);

            await _users.AddAsync(newUser);

            // 2. Give newly registered accounts the default "User" role
            await _users.AddUserRoleAsync(new UserRole()
            {
                Id = Guid.NewGuid(),
                UserId = newUser.UserId,
                RoleId = defaultRole.RoleId
            });

            try
            {
                await _unitOfWork.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
            {
                if (await _users.EmailExistsAsync(request.Email)) return false;
                throw;
            }
            await _verification.SendAsync(newUser.Email);
            return true;
        }

        public async Task<CurrentUserDTO> GetCurrentUserAsync(Guid userId)
        {
            var user = await _users.FindByIdAsync(userId);
            if (user == null) return null;

            return ToCurrentUserDTO(user, await _users.GetRoleNamesAsync(user.UserId));
        }

        public async Task<CurrentUserUpdateResult> UpdateCurrentUserAsync(Guid userId, string firstName, string lastName)
        {
            var user = await _users.FindByIdAsync(userId, asTracking: true);
            if (user == null || user.IsActive != true)
                return new(CurrentUserUpdateStatus.AccountUnavailable);

            var roles = await _users.GetRoleNamesAsync(userId);
            if (!roles.Contains(Role.DefaultUserRoleName, StringComparer.Ordinal)
                || roles.Contains("Admin", StringComparer.Ordinal))
                return new(CurrentUserUpdateStatus.NotEligible);

            user.FirstName = firstName.Trim();
            user.LastName = lastName.Trim();
            await _unitOfWork.SaveChangesAsync();

            return new(CurrentUserUpdateStatus.Success, ToCurrentUserDTO(user, roles));
        }

        private static CurrentUserDTO ToCurrentUserDTO(User user, List<string> roles)
            => new CurrentUserDTO
            {
                UserName = $"{user.FirstName} {user.LastName}",
                UserEmail = user.Email,
                Roles = roles,
                HasPassword = !string.IsNullOrEmpty(user.Password),
                FirstName = user.FirstName,
                LastName = user.LastName
            };
    }
}
