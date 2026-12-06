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

        /// <summary>A product the user asked to track was read from the platform in the background and added. Data: productName.</summary>
        public const string ProductAdded = "ProductAdded";

        /// <summary>
        /// A product queued for tracking could not be added. Data: productLink, reason
        /// (<see cref="ProductAddFailedReasons"/> – a code, the FE writes the sentence in the user's language).
        /// </summary>
        public const string ProductAddFailed = "ProductAddFailed";
    }

    /// <summary>The "reason" of a <see cref="NotificationTypes.ProductAddFailed"/> notification. Keep the strings unchanged (used by the FE).</summary>
    public static class ProductAddFailedReasons
    {
        /// <summary>The platform no longer sells the product.</summary>
        public const string Delisted = "delisted";

        /// <summary>The product page could not be read (network error, blocked, page changed...) – trying again later may work.</summary>
        public const string FetchFailed = "fetchFailed";
    }
}
