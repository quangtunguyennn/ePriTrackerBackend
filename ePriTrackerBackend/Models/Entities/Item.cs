using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ePriTrackerBackend.Models.Entities
{
    public class Item
    {
        [Key]
        public Guid ItemId { get; set; }

        [Required]
        public Guid UserId { get; set; }

        [JsonIgnore]
        public User User { get; set; }

        [Required]
        public Guid ProductId { get; set; }

        [JsonIgnore]
        public Product Product { get; set; }

        public decimal? InitialPrice { get; set; }
        public decimal? TargetPrice { get; set; }

        // ==========================================
        // NOTIFICATION ANTI-SPAM FIELDS
        // ==========================================

        /// <summary>
        /// Latest price that triggered a notification for this user.
        /// </summary>
        public decimal? LastNotifiedPrice { get; set; }

        /// <summary>
        /// Latest time a notification was sent.
        /// </summary>
        public DateTimeOffset? LastNotifiedAt { get; set; }

        /// <summary>
        /// Whether the TargetPrice notification has been sent.
        /// </summary>
        public bool IsTargetNotified { get; set; } = false;
    }
}