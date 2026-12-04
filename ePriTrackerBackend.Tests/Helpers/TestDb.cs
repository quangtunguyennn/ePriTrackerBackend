using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Tests.Helpers
{
    /// <summary>
    /// In-memory SQLite DB per test: repositories run for real (queries, transactions, ExecuteDelete)
    /// without touching LocalDB. The connection stays open for the whole test so the DB is not dropped.
    /// </summary>
    internal sealed class TestDb : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<ePriTrackerContext> _options;

        public TestDb()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlite(_connection).Options;

            Context = new ePriTrackerContext(_options);
            Context.Database.EnsureCreated();
        }

        /// <summary>Context used by the service.</summary>
        public ePriTrackerContext Context { get; }

        /// <summary>A new context to check that data was really saved to the DB.</summary>
        public ePriTrackerContext Fresh() => new ePriTrackerContext(_options);

        public User AddUser(string email, string password = "x", params string[] roles)
        {
            var user = new User { UserId = Guid.NewGuid(), FirstName = "Test", LastName = "User", Email = email, Password = password, IsActive = true };
            Context.User.Add(user);

            foreach (var roleName in roles)
            {
                var role = Context.Role.Local.FirstOrDefault(r => r.RoleName == roleName) ?? Context.Role.FirstOrDefault(r => r.RoleName == roleName);
                if (role == null)
                {
                    role = new Role { RoleName = roleName };
                    Context.Role.Add(role);
                    Context.SaveChanges();
                }
                Context.UserRole.Add(new UserRole { Id = Guid.NewGuid(), UserId = user.UserId, RoleId = role.RoleId });
            }

            Context.SaveChanges();
            return user;
        }

        public Role AddRole(string roleName)
        {
            var role = new Role { RoleName = roleName };
            Context.Role.Add(role);
            Context.SaveChanges();
            return role;
        }

        public Product AddProduct(string link, decimal price = 1000, DateTime? addedAt = null, string name = "Sản phẩm test")
        {
            var product = new Product
            {
                ProductId = Guid.NewGuid(),
                ProductName = name,
                ProductLink = link,
                ImageURL = "img.jpg",
                LatestPrice = price,
                AddedAt = addedAt ?? DateTime.UtcNow
            };
            Context.Product.Add(product);
            Context.SaveChanges();
            return product;
        }

        /// <summary>
        /// Tracks like the real service: initial price = current price (no price → null); increments the tracker count,
        /// the first tracker → the product is due for crawling right away (tier job).
        /// </summary>
        public void Track(User user, Product product, decimal? targetPrice = null)
        {
            Context.Item.Add(new Item
            {
                ItemId = Guid.NewGuid(), UserId = user.UserId, ProductId = product.ProductId,
                InitialPrice = product.LatestPrice > 0 ? product.LatestPrice : null,
                TargetPrice = targetPrice
            });

            product.ActiveTrackersCount++;
            product.NextCrawlAt ??= DateTimeOffset.UtcNow.AddMinutes(-1);
            if (targetPrice > (product.MaxTargetPrice ?? 0)) product.MaxTargetPrice = targetPrice;
            Context.SaveChanges();
        }

        public Event AddEvent(string title, string link, bool published = true, DateTime? createdAt = null, string platform = "Tiki", DateTimeOffset? endsAt = null)
        {
            var evt = new Event
            {
                EventId = Guid.NewGuid(),
                Title = title,
                EventLink = link,
                ImageUrl = "e.jpg",
                IsPublished = published,
                CreatedAt = createdAt ?? DateTime.UtcNow,
                Platform = platform,
                EndsAt = endsAt
            };
            Context.Event.Add(evt);
            Context.SaveChanges();
            return evt;
        }

        public void Dispose()
        {
            Context.Dispose();
            _connection.Dispose();
        }
    }
}
