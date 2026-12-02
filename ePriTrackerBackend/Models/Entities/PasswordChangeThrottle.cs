using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities
{
    public sealed class PasswordChangeThrottle
    {
        [Key, StringLength(64)]
        public string Key { get; set; }

        public int RequestCount { get; set; }
        public DateTime WindowStartedAt { get; set; }
    }
}
