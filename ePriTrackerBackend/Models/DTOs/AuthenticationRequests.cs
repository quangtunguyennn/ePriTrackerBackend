using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>Email address for requesting another verification code.</summary>
    public sealed record ResendVerificationRequest
    {
        [Required, EmailAddress, MaxLength(255)]
        public string Email { get; init; }
    }

    /// <summary>Email address and six-digit verification code.</summary>
    public sealed record VerifyEmailRequest
    {
        [Required, EmailAddress, MaxLength(255)]
        public string Email { get; init; }
        [Required, RegularExpression("^[0-9]{6}$")]
        public string Code { get; init; }
    }

    /// <summary>Google Identity Services ID token.</summary>
    public sealed record GoogleLoginRequest
    {
        [Required, MaxLength(16384)]
        public string Credential { get; init; }
    }

    /// <summary>Google verification challenge and its six-digit email code.</summary>
    public sealed record VerifyGoogleRequest
    {
        [Required, StringLength(43, MinimumLength = 43), RegularExpression("^[A-Za-z0-9_-]{43}$")]
        public string ChallengeId { get; init; }
        [Required, RegularExpression("^[0-9]{6}$")]
        public string Code { get; init; }
    }

    /// <summary>Google verification challenge for requesting another email code.</summary>
    public sealed record ResendGoogleRequest
    {
        [Required, StringLength(43, MinimumLength = 43), RegularExpression("^[A-Za-z0-9_-]{43}$")]
        public string ChallengeId { get; init; }
    }

    /// <summary>A password setup challenge to resend.</summary>
    public sealed record ResendPasswordSetupRequest
    {
        [Required, StringLength(43, MinimumLength = 43), RegularExpression("^[A-Za-z0-9_-]{43}$")]
        public string ChallengeId { get; init; }
    }

    /// <summary>A password setup challenge, email code, and new password.</summary>
    public sealed record VerifyPasswordSetupRequest
    {
        [Required, StringLength(43, MinimumLength = 43), RegularExpression("^[A-Za-z0-9_-]{43}$")]
        public string ChallengeId { get; init; }
        [Required, RegularExpression("^[0-9]{6}$")]
        public string Code { get; init; }
        [Required, StringLength(256, MinimumLength = 8)]
        public string Password { get; init; }
    }
}
