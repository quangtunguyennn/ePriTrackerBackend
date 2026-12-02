using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.DTOs
{
    public class registerRequestDTO
    {
        [Required, StringLength(50)]
        public string FirstName { get; set; }
        [Required, StringLength(50)]
        public string LastName { get; set; }
        [Required, EmailAddress, StringLength(255)]
        public string Email { get; set; }
        [Required, StringLength(256, MinimumLength = 8)]
        public string Password { get; set; }
    }
}
