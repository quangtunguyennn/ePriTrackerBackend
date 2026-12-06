using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Models.Context
{
    public class ePriTrackerContext : DbContext
    {
        public ePriTrackerContext(DbContextOptions<ePriTrackerContext> options) : base(options) { }

        public DbSet<User> User { get; set; }
        public DbSet<GoogleVerificationChallenge> GoogleVerificationChallenge { get; set; }
        public DbSet<PasswordSetupChallenge> PasswordSetupChallenge { get; set; }
        public DbSet<PasswordChangeChallenge> PasswordChangeChallenge { get; set; }
        public DbSet<PasswordChangeThrottle> PasswordChangeThrottle { get; set; }
        public DbSet<Product> Product { get; set; }
        public DbSet<Item> Item { get; set; }
        public DbSet<SuggestionProduct> SuggestionProduct { get; set; }

        public DbSet<PriceHistory> PriceHistory { get; set; }
        public DbSet<Role> Role { get; set; }
        public DbSet<UserRole> UserRole { get; set; }

        public DbSet<Event> Event { get; set; }
        public DbSet<EventProduct> EventProduct { get; set; }
        public DbSet<BlogCategory> BlogCategory { get; set; }
        public DbSet<BlogPost> BlogPost { get; set; }

        // Notification table
        public DbSet<Notification> Notification { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<BlogCategory>().HasIndex(c => c.Name).IsUnique();
            modelBuilder.Entity<BlogPost>().HasIndex(p => p.Slug).IsUnique();
            modelBuilder.Entity<BlogPost>().HasIndex(p => new { p.Status, p.PublishedAt });
            modelBuilder.Entity<BlogPost>().HasOne(p => p.Category).WithMany()
                .HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<BlogPost>().HasOne<User>().WithMany()
                .HasForeignKey(p => p.CreatedBy).OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<User>().Property(u => u.EmailVerified).HasDefaultValue(true).HasSentinel(true);
            modelBuilder.Entity<User>().Property(u => u.NormalizedEmail)
                .HasComputedColumnSql("LOWER(LTRIM(RTRIM([Email])))", stored: true);
            modelBuilder.Entity<User>().HasIndex(u => u.NormalizedEmail).IsUnique().HasFilter(null);
            modelBuilder.Entity<User>().HasIndex(u => u.GoogleSubject).IsUnique().HasFilter("[GoogleSubject] IS NOT NULL");
            modelBuilder.Entity<GoogleVerificationChallenge>().HasIndex(c => c.Email).IsUnique();
            modelBuilder.Entity<GoogleVerificationChallenge>().HasIndex(c => c.ChallengeHash).IsUnique();
            modelBuilder.Entity<PasswordSetupChallenge>().HasIndex(c => c.ChallengeHash).IsUnique();
            modelBuilder.Entity<PasswordSetupChallenge>().HasOne<User>().WithOne()
                .HasForeignKey<PasswordSetupChallenge>(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<PasswordChangeChallenge>().HasIndex(c => c.ChallengeHash).IsUnique();
            modelBuilder.Entity<PasswordChangeChallenge>().HasOne<User>().WithOne()
                .HasForeignKey<PasswordChangeChallenge>(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<PasswordChangeChallenge>().Property(c => c.Consumed).IsConcurrencyToken();
            modelBuilder.Entity<User>().Property(u => u.CredentialVersion).HasDefaultValue(0).IsConcurrencyToken();
            modelBuilder.Entity<PasswordChangeThrottle>().HasIndex(t => t.WindowStartedAt);
            if (Database.IsSqlServer())
            {
                modelBuilder.Entity<User>().Property(u => u.GoogleSubject).UseCollation("Latin1_General_100_BIN2");
                modelBuilder.Entity<GoogleVerificationChallenge>().Property(c => c.Subject).UseCollation("Latin1_General_100_BIN2");
            }

            // 1. Composite primary keys
            modelBuilder.Entity<EventProduct>()
                .HasKey(ep => new { ep.EventId, ep.ProductId });

            // 2. Index for the cron job's fast product query (NextCrawlAt + ActiveTrackersCount)
            modelBuilder.Entity<Product>()
                .HasIndex(p => new { p.NextCrawlAt, p.ActiveTrackersCount });

            // One row per product link and one tracking row per user + product, enforced by the database: two requests adding
            // the same link (or a double click) at the same moment cannot create duplicates – the second insert fails and the
            // service reuses the row that won. The link needs a length limit to be indexable (normalized links are < 400 chars).
            modelBuilder.Entity<Product>()
                .Property(p => p.ProductLink).HasMaxLength(Models.Entities.Product.ProductLinkMaxLength);
            modelBuilder.Entity<Product>()
                .HasIndex(p => p.ProductLink).IsUnique();
            modelBuilder.Entity<Item>()
                .HasIndex(i => new { i.UserId, i.ProductId }).IsUnique();

            // 3. Index for listing a user's notifications (newest first)
            modelBuilder.Entity<Notification>()
                .HasIndex(n => new { n.UserId, n.CreatedAt });
        }
    }
}