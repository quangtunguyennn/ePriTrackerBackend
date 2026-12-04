using System.Text.Json;

namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>One notification in the bell. The FE builds the sentence from <see cref="Type"/> + <see cref="Data"/>; unknown types use Title/Content.</summary>
    public class NotificationDTO
    {
        public Guid NotificationId { get; set; }
        public string Type { get; set; }

        /// <summary>Parameters (JSON object) – null for old notifications.</summary>
        public JsonElement? Data { get; set; }

        public string Title { get; set; }
        public string Content { get; set; }
        public Guid? ProductId { get; set; }

        /// <summary>Whether the user still tracks this product (false → the FE does not open the product page).</summary>
        public bool ProductTracked { get; set; }

        public bool IsRead { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    /// <summary>GET /api/notifications</summary>
    public class NotificationPageDTO
    {
        public List<NotificationDTO> Items { get; set; } = new();
        public int UnreadCount { get; set; }

        /// <summary>Older notifications exist – call again with before = CreatedAt of the last row.</summary>
        public bool HasMore { get; set; }
    }
}
