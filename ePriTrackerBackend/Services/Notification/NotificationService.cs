using System.Globalization;
using System.Text.Json;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Services.Notification
{
    public interface INotificationService
    {
        /// <summary>Adds notifications to the shared (scoped) DbContext – the caller saves with IUnitOfWork and then calls <see cref="PublishPendingAsync"/>.</summary>
        Task ProcessPriceDropNotificationsAsync(Product product, decimal newPrice);

        /// <summary>
        /// The price went up: users whose target it is now above are alerted again the next time it comes back to their target
        /// (see <see cref="ProcessPriceDropNotificationsAsync"/>). Changes the shared DbContext – the caller saves.
        /// </summary>
        Task RearmTargetAlertsAsync(Product product, decimal newPrice);

        /// <summary>
        /// A product was just flagged "gone from the platform": every user tracking it gets 1 notification + 1 email.
        /// Added to the shared DbContext – the caller saves with IUnitOfWork and then calls <see cref="PublishPendingAsync"/>.
        /// </summary>
        Task ProcessDelistedNotificationsAsync(Product product);

        /// <summary>A product queued for tracking was added (bell only, no email). The caller saves, then calls <see cref="PublishPendingAsync"/>.</summary>
        void AddProductAddedNotification(Guid userId, Product product);

        /// <summary>
        /// A product queued for tracking could not be added; <paramref name="reason"/> is a <see cref="ProductAddFailedReasons"/> code.
        /// The caller saves, then calls <see cref="PublishPendingAsync"/>.
        /// </summary>
        void AddProductAddFailedNotification(Guid userId, string productLink, string reason);

        /// <summary>
        /// Realtime push (SignalR) to the users who just got new notifications. Call AFTER saving to the DB so the browser sees them when it reloads.
        /// </summary>
        Task PublishPendingAsync();
    }

    /// <summary>
    /// Notifications store DATA (Type + Data JSON) so the UI builds the sentence in the user's chosen language;
    /// Title/Content are English fallback sentences (for unknown types on the FE, and for old records).
    /// </summary>
    public class NotificationService : INotificationService
    {
        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
        // Keep accented characters as is in the JSON (readable in the DB); the FE reads it with JSON.parse, never inserts it into HTML
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly ePriTrackerContext _dbContext;
        private readonly IEmailService _emailService;
        private readonly ILogger<NotificationService> _logger;
        private readonly INotificationPublisher _publisher;
        private readonly HashSet<Guid> _pendingUsers = new();

        public NotificationService(ePriTrackerContext dbContext, IEmailService emailService, ILogger<NotificationService> logger,
            INotificationPublisher publisher = null)
        {
            _dbContext = dbContext;
            _emailService = emailService;
            _logger = logger;
            _publisher = publisher ?? NullNotificationPublisher.Instance;
        }

        /// <summary>
        /// A user alerted at a price is alerted again for the same or a higher price only after this long, even when the price went
        /// above their target and came back in between.
        /// </summary>
        public static readonly TimeSpan SamePriceAlertCooldown = TimeSpan.FromHours(24);

        public async Task RearmTargetAlertsAsync(Product product, decimal newPrice)
        {
            if (newPrice <= 0) return;

            var alerted = await _dbContext.Item
                .Where(i => i.ProductId == product.ProductId && i.IsTargetNotified && i.TargetPrice != null)
                .ToListAsync();

            // Compared here, not in SQL (decimal comparisons are not supported by every provider, e.g. SQLite in tests).
            // LastNotifiedPrice/At are kept: they limit alerts for a price flapping around the target.
            foreach (var item in alerted.Where(i => newPrice > i.TargetPrice.Value))
                item.IsTargetNotified = false;
        }

        public async Task ProcessPriceDropNotificationsAsync(Product product, decimal newPrice)
        {
            var dbContext = _dbContext;

            if (newPrice <= 0) return;

            // 1. Get Items that reached the TargetPrice, INCLUDING the User to get the email
            var eligibleItems = await dbContext.Item
                .Include(i => i.User)
                .Where(i => i.ProductId == product.ProductId
                         && i.TargetPrice.HasValue
                         && newPrice <= i.TargetPrice.Value)
                .ToListAsync();

            if (!eligibleItems.Any()) return;

            var now = DateTimeOffset.UtcNow;
            var notificationsToAdd = new List<Models.Entities.Notification>();

            foreach (var item in eligibleItems)
            {
                // ANTI-SPAM: already alerted while the price stayed at or below the target, and it has not dropped further
                if (item.IsTargetNotified && item.LastNotifiedPrice.HasValue && newPrice >= item.LastNotifiedPrice.Value)
                {
                    continue;
                }

                // Back at the target after rising above it (RearmTargetAlertsAsync) → alerted again, but at most once per
                // SamePriceAlertCooldown for the same or a higher price than the last alert (a price flapping around the target,
                // e.g. sellers taking turns on Tiki). A lower price than the last alert always alerts.
                if (!item.IsTargetNotified && item.LastNotifiedAt is { } lastAlert && now - lastAlert < SamePriceAlertCooldown
                    && item.LastNotifiedPrice is { } lastPrice && newPrice >= lastPrice)
                {
                    continue;
                }

                // 2. Create the Notification record (in-app bell): data + English fallback sentence
                decimal target = item.TargetPrice.Value;
                notificationsToAdd.Add(new Models.Entities.Notification
                {
                    NotificationId = Guid.NewGuid(),
                    UserId = item.UserId,
                    ProductId = product.ProductId,
                    Type = NotificationTypes.TargetReached,
                    Data = Serialize(new { productName = product.ProductName, price = newPrice, targetPrice = target }),
                    Title = "Price target reached",
                    Content = $"{product.ProductName} dropped to {FormatPrice(newPrice)} (your target: {FormatPrice(target)}).",
                    IsRead = false,
                    CreatedAt = now
                });
                _pendingUsers.Add(item.UserId);

                // 3. Update the anti-spam flag on the Item table
                item.IsTargetNotified = true;
                item.LastNotifiedPrice = newPrice;
                item.LastNotifiedAt = now;
                dbContext.Item.Update(item);

                // 4. SEND THE NOTIFICATION EMAIL
                if (item.User != null && !string.IsNullOrEmpty(item.User.Email))
                {
                    // Send mail without blocking the main flow (fire-and-forget via Task.Run)
                    _ = _emailService.SendPriceDropEmailAsync(
                        recipientEmail: item.User.Email,
                        recipientName: $"{item.User.FirstName} {item.User.LastName}".Trim(),
                        productName: product.ProductName,
                        newPrice: newPrice,
                        targetPrice: target,
                        productLink: product.ProductLink
                    );
                }
            }

            if (notificationsToAdd.Any())
            {
                dbContext.Notification.AddRange(notificationsToAdd);
                _logger.LogInformation("Created {Count} notifications and sent emails for product ID {ProductId}", notificationsToAdd.Count, product.ProductId);
            }
        }

        public async Task ProcessDelistedNotificationsAsync(Product product)
        {
            // Once per user (duplicate Items of the same user – if any – count once)
            var users = (await _dbContext.Item
                    .Include(i => i.User)
                    .Where(i => i.ProductId == product.ProductId && i.User != null)
                    .Select(i => i.User)
                    .ToListAsync())
                .GroupBy(u => u.UserId)
                .Select(g => g.First())
                .ToList();

            if (users.Count == 0) return;

            var now = DateTimeOffset.UtcNow;
            decimal? lastPrice = product.LatestPrice > 0 ? product.LatestPrice : null;
            string lastPriceText = lastPrice.HasValue ? FormatPrice(lastPrice.Value) : "not available";

            foreach (var user in users)
            {
                _dbContext.Notification.Add(new Models.Entities.Notification
                {
                    NotificationId = Guid.NewGuid(),
                    UserId = user.UserId,
                    ProductId = product.ProductId,
                    Type = NotificationTypes.Delisted,
                    Data = Serialize(new { productName = product.ProductName, lastPrice }),
                    Title = "Product no longer available",
                    Content = $"{product.ProductName} was removed from the platform (last price: {lastPriceText}). Price tracking has stopped – you can remove it from your list or find an alternative.",
                    IsRead = false,
                    CreatedAt = now
                });
                _pendingUsers.Add(user.UserId);

                if (!string.IsNullOrEmpty(user.Email))
                {
                    // Like the price drop email: sending does not block the job; send errors are only logged in EmailService
                    _ = _emailService.SendProductDelistedEmailAsync(
                        recipientEmail: user.Email,
                        recipientName: $"{user.FirstName} {user.LastName}".Trim(),
                        productName: product.ProductName,
                        lastPrice: product.LatestPrice,
                        productLink: product.ProductLink);
                }
            }

            _logger.LogInformation("Created {Count} 'gone from the platform' notifications for product ID {ProductId}", users.Count, product.ProductId);
        }

        public void AddProductAddedNotification(Guid userId, Product product)
        {
            _dbContext.Notification.Add(new Models.Entities.Notification
            {
                NotificationId = Guid.NewGuid(),
                UserId = userId,
                ProductId = product.ProductId,
                Type = NotificationTypes.ProductAdded,
                Data = Serialize(new { productName = product.ProductName }),
                Title = "Product added",
                Content = $"{product.ProductName} was added to your tracking list.",
                IsRead = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            _pendingUsers.Add(userId);
        }

        public void AddProductAddFailedNotification(Guid userId, string productLink, string reason)
        {
            _dbContext.Notification.Add(new Models.Entities.Notification
            {
                NotificationId = Guid.NewGuid(),
                UserId = userId,
                ProductId = null, // nothing was saved – the bell must not open a product page
                Type = NotificationTypes.ProductAddFailed,
                Data = Serialize(new { productLink, reason }),
                Title = "Could not add product",
                Content = reason == ProductAddFailedReasons.Delisted
                    ? "This product is no longer sold on the platform."
                    : "We could not read this product from the platform. Please try again later.",
                IsRead = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            _pendingUsers.Add(userId);
        }

        public async Task PublishPendingAsync()
        {
            if (_pendingUsers.Count == 0) return;

            var users = _pendingUsers.ToList();
            _pendingUsers.Clear();
            try
            {
                await _publisher.NotifyChangedAsync(users);
            }
            catch (Exception ex)
            {
                // Realtime is only a convenience: a push error must not break the job – the browser still sees it after a reload
                _logger.LogWarning(ex, "Could not push realtime notifications to {Count} users.", users.Count);
            }
        }

        /// <summary>"1,500,000 ₫" – English format for the fallback sentence.</summary>
        public static string FormatPrice(decimal price) => price.ToString("N0", English) + " ₫";

        private static string Serialize(object data) => JsonSerializer.Serialize(data, JsonOptions);
    }
}
