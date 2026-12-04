using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ePriTrackerBackend.Models.Entities
{
    public class Notification
    {
        [Key]
        public Guid NotificationId { get; set; }

        [Required]
        public Guid UserId { get; set; }

        /// <summary>
        /// Link to the product so clicking the notification opens the detail page.
        /// (Can be null for future system-wide notifications.)
        /// </summary>
        public Guid? ProductId { get; set; }

        /// <summary>
        /// Notification type (<see cref="NotificationTypes"/>) – the FE uses it + <see cref="Data"/> to build the sentence in the selected language.
        /// Null for very old notifications whose type cannot be inferred. Migration AddTypeAndDataToNotification.
        /// </summary>
        [MaxLength(50)]
        public string Type { get; set; }

        /// <summary>Notification parameters as JSON (e.g. product name, price, target price) – no sentences.</summary>
        public string Data { get; set; }

        /// <summary>Pre-built English sentence – fallback when the FE does not know the type (and for old notifications).</summary>
        [Required]
        [MaxLength(255)]
        public string Title { get; set; }

        [Required]
        public string Content { get; set; }

        /// <summary>
        /// Read status (drives the red dot on the bell)
        /// </summary>
        public bool IsRead { get; set; } = false;

        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>Notification types. Keep the strings unchanged (stored in the DB, used by the FE as dictionary keys).</summary>
    public static class NotificationTypes
    {
        /// <summary>The price dropped to (or below) the user's target price. Data: productName, price, targetPrice.</summary>
        public const string TargetReached = "TargetReached";

        /// <summary>The platform removed the product, price updates stopped. Data: productName, lastPrice.</summary>
        public const string Delisted = "Delisted";
    }
}
