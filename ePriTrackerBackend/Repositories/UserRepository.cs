using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    public interface IUserRepository
    {
        /// <param name="asTracking">true when the user will be modified and saved (e.g. re-hashing the password).</param>
        Task<User> FindByEmailAsync(string email, bool asTracking = false);
        Task<User> FindByIdAsync(Guid userId, bool asTracking = false);
        Task<User> FindByGoogleSubjectAsync(string subject);
        Task<bool> EmailExistsAsync(string email);
        Task<List<string>> GetRoleNamesAsync(Guid userId);
        Task<Role> FindRoleByNameAsync(string roleName, CancellationToken cancellationToken = default);
        Task AddAsync(User user);
        Task AddUserRoleAsync(UserRole userRole);
    }

    public class UserRepository : IUserRepository
    {
        private readonly ePriTrackerContext _context;

        public UserRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<User> FindByEmailAsync(string email, bool asTracking = false)
        {
            var query = asTracking ? _context.User : _context.User.AsNoTracking();
            return query.FirstOrDefaultAsync(u => u.NormalizedEmail == email.Trim().ToLowerInvariant());
        }

        public Task<User> FindByGoogleSubjectAsync(string subject) => _context.User.AsNoTracking().FirstOrDefaultAsync(u => u.GoogleSubject == subject);
        public Task<User> FindByIdAsync(Guid userId, bool asTracking = false)
        {
            var query = asTracking ? _context.User : _context.User.AsNoTracking();
            return query.FirstOrDefaultAsync(u => u.UserId == userId);
        }

        public Task<bool> EmailExistsAsync(string email) => _context.User.AnyAsync(u => u.NormalizedEmail == email.Trim().ToLowerInvariant());

        public Task<List<string>> GetRoleNamesAsync(Guid userId)
        {
            // Get the user's roles from the UserRole join table
            return _context.UserRole
                .Where(ur => ur.UserId == userId)
                .Join(_context.Role,
                      ur => ur.RoleId,
                      r => r.RoleId,
                      (ur, r) => r.RoleName)
                .ToListAsync();
        }

        public async Task<Role> FindRoleByNameAsync(string roleName, CancellationToken cancellationToken = default)
        {
            var matches = await _context.Role.Where(r => r.RoleName == roleName).ToListAsync(cancellationToken);
            return matches.FirstOrDefault(r => string.Equals(r.RoleName, roleName, StringComparison.Ordinal));
        }

        public async Task AddAsync(User user) => await _context.User.AddAsync(user);

        public async Task AddUserRoleAsync(UserRole userRole) => await _context.UserRole.AddAsync(userRole);
    }
}
