using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities
{
    public sealed class GoogleVerificationChallenge
    {
        [Key]
        public Guid Id { get; set; }
        [Required, StringLength(255)]
        public string Email { get; set; }
        [Required, StringLength(255)]
        public string Subject { get; set; }
        public Guid? ExpectedUserId { get; set; }
        [Required, StringLength(50)]
        public string FirstName { get; set; }
        [Required, StringLength(50)]
        public string LastName { get; set; }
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
