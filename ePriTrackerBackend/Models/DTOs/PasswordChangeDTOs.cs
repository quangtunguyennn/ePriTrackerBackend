namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>Names to update on the authenticated user's profile.</summary>
    public sealed class UpdateCurrentUserRequest
    {
        public string FirstName { get; set; }

        public string LastName { get; set; }
    }

    /// <summary>Current password required to start a password change.</summary>
    public sealed class StartPasswordChangeRequest
    {
        public string CurrentPassword { get; set; }
    }

    /// <summary>Challenge identifier used to resend a password change code.</summary>
    public sealed class ResendPasswordChangeRequest
    {
        public string ChallengeId { get; set; }
    }

    /// <summary>One-time code and new password used to complete a password change.</summary>
    public sealed class VerifyPasswordChangeRequest
    {
        public string ChallengeId { get; set; }

        public string Code { get; set; }

        public string NewPassword { get; set; }
    }
}
