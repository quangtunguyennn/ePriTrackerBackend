using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities
{
    public sealed class PasswordSetupChallenge
    {
        [Key]
        public Guid UserId { get; set; }
        [Required, StringLength(255)]
        public string Email { get; set; }
        [Required, StringLength(64)]
        public string ChallengeHash { get; set; }
        [Required, StringLength(64)]
        public string CodeHash { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime CodeExpiresAt { get; set; }
        public DateTime SentAt { get; set; }
        public int Attempts { get; set; }
        public int SendCount { get; set; }
        public bool Consumed { get; set; }
    }
}
