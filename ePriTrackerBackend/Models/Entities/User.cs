using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities
{
    public class User
    {
        [Key]
        public Guid UserId { get; set; }
        [Required]
        [StringLength(50)]
        public string FirstName { get; set; }
        [StringLength(50)]
        [Required]
        public string LastName { get; set; }
        [StringLength(255)]
        [Required]
        public string Email { get; set; }
        [StringLength(255)]
        public string NormalizedEmail { get; private set; }
        [Required]
        public string Password { get; set; }
        [StringLength(20)]
      
        public bool? IsActive { get; set; }
        public DateTime? CreatedAt { get; set; }
        public bool EmailVerified { get; set; } = true;
        public int CredentialVersion { get; set; }
        [StringLength(255)]
        public string GoogleSubject { get; set; }
        [StringLength(64)]
        public string EmailVerificationHash { get; set; }
        public DateTime? EmailVerificationExpiresAt { get; set; }
        public DateTime? EmailVerificationSentAt { get; set; }
        public int EmailVerificationAttempts { get; set; }

    }
}
