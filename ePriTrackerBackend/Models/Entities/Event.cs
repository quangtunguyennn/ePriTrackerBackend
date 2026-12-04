using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ePriTrackerBackend.Models.Entities
{
    public class Event
    {
        [Key]
        public Guid EventId { get; set; } = Guid.NewGuid();

        public int TikiEventId { get; set; }

        [Required]
        [MaxLength(255)]
        public string Title { get; set; } = string.Empty;

        [Required]
        public string ImageUrl { get; set; } = string.Empty;

        [Required]
        public string EventLink { get; set; } = string.Empty;

        public string Content { get; set; }

        public bool IsPublished { get; set; } = false;

        /// <summary>
        /// Auto-published events only: the Admin clicks "Hide" → the sync job keeps updating it but users do not see it (IsPublished = false)
        /// until the Admin clicks "Show". Migration AddIsHiddenByAdminToEvent.
        /// </summary>
        public bool IsHiddenByAdmin { get; set; }

        [MaxLength(100)]
        public string GroupZone { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Platform of the event. Tiki: reviewed/published by the Admin. Auto-publishing platforms (CellphoneS...): added/removed by the sync job, not shown on the Admin page.
        /// The migration set "Tiki" for existing rows.
        /// </summary>
        [Required]
        [MaxLength(50)]
        public string Platform { get; set; } = string.Empty;

        /// <summary>Expiry time (null = unknown, Tiki only). Once expired it is no longer shown to users.</summary>
        public DateTimeOffset? EndsAt { get; set; }

        /// <summary>
        /// true: EndsAt is the real end time published by the platform (flash sale slot) → the FE shows "Ends at ...".
        /// false: EndsAt is only a temporary deadline extended on every sync (e.g. "Deal sốc mỗi ngày") → not shown.
        /// </summary>
        public bool EndsAtIsExact { get; set; }

        /// <summary>
        /// Up to 4 product images for the FE to build a 2×2 grid – for events without their own banner (CellphoneS).
        /// Null for Tiki events (they use ImageUrl). EF stores it as JSON in one column.
        /// </summary>
        public List<string> PreviewImageUrls { get; set; }

        [NotMapped]
        public bool IsExpired { get; set; } = false;

        /// <summary>
        /// Admin page only: latest scraped product count (from the cache) – 0 = the page has no products (coupon page, sale not open yet...),
        /// null = not scraped yet or the cache expired.
        /// </summary>
        [NotMapped]
        public int? LiveProductCount { get; set; }
    }
}
