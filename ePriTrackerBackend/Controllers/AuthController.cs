using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace ePriTrackerBackend.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly IAuthService _authService;
        private readonly IEmailVerificationService _verification;
        private readonly IGoogleLoginService _google;
        private readonly IPasswordSetupService _passwordSetup;
        private readonly IPasswordChangeService _passwordChange;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AuthController> _logger;
        private readonly ILoginAttemptTracker _loginAttempts;

        public AuthController(IAuthService authService, IEmailVerificationService verification, IGoogleLoginService google,
            IPasswordSetupService passwordSetup, IPasswordChangeService passwordChange,
            IConfiguration configuration, ILogger<AuthController> logger, ILoginAttemptTracker loginAttempts = null)
        {
            _loginAttempts = loginAttempts ?? new LoginAttemptTracker();
            _authService = authService;
            _verification = verification;
            _google = google;
            _passwordSetup = passwordSetup;
            _passwordChange = passwordChange;
            _configuration = configuration;
            _logger = logger;
        }

        [HttpPost("/api/auth/login")]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> Login([FromBody] LoginRequestDTO request)
        {
            // Too many failed attempts on this account → refuse without checking the password (even a correct one)
            if (_loginAttempts.IsLockedOut(request.Email, out _))
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many failed sign-in attempts. Please try again later." });

            var result = await _authService.LoginAsync(request.Email, request.Password);

            if (result == null)
            {
                if (_loginAttempts.RecordFailure(request.Email))
                    _logger.LogWarning("Sign-in locked for {Minutes} minutes after {Count} failed attempts.", LoginAttemptTracker.LockoutDuration.TotalMinutes, LoginAttemptTracker.MaxFailures);
                return Unauthorized(new { message = "Invalid email or password." });
            }

            _loginAttempts.Reset(request.Email);
            return Ok(new
            {
                token = result.Token,
                userRoles = result.Roles
            });
        }

        [HttpPost("/api/auth/register")]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> Register([FromBody] registerRequestDTO request)
        {
            try
            {
                if (!await _authService.RegisterAsync(request))
                    return BadRequest(new { message = "Email is already in use." });
                return Ok(new { message = "Check your email for the verification code." });
            }
            catch (VerificationEmailException ex)
            {
                _logger.LogError(ex, "Unable to send registration verification email.");
                return StatusCode(503, new { message = "Unable to send the verification email. Please try resending the code later." });
            }
            catch (DefaultRoleUnavailableException)
            {
                _logger.LogError("Unable to register: the default User role is missing.");
                return StatusCode(503, new { code = "default_role_unavailable", message = "Registration is temporarily unavailable." });
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex))
            {
                _logger.LogWarning("A concurrent registration operation conflicted.");
                return Conflict(new { message = "The account changed. Please try again." });
            }
        }

        /// <summary>Verify a new account using its one-time email code.</summary>
        [HttpPost("/api/auth/verify-email")]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> VerifyEmail([FromBody] VerifyEmailRequest request)
            => await _verification.VerifyAsync(request.Email, request.Code)
                ? Ok(new { message = "Email verified. You can now sign in." })
                : BadRequest(new { message = "Invalid or expired verification code." });

        /// <summary>Request another email verification code.</summary>
        [HttpPost("/api/auth/resend-verification")]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> ResendVerification([FromBody] ResendVerificationRequest request)
        {
            try
            {
                await _verification.SendAsync(request.Email);
                return Ok(new { message = "If the account is awaiting verification, a code will be sent. Please wait one minute between requests." });
            }
            catch (VerificationEmailException ex)
            {
                _logger.LogError(ex, "Unable to resend verification email.");
                return StatusCode(503, new { message = "Unable to send the verification email. Please try again later." });
            }
        }

        /// <summary>Return the public Google client ID when Google login is configured.</summary>
        [HttpGet("/api/auth/google-config")]
        public IActionResult GoogleConfig()
            => Ok(new { clientId = _configuration["Authentication:Google:ClientId"] });

        /// <summary>Sign in with Google or start email verification.</summary>
        [HttpPost("/api/auth/google")]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> GoogleLogin([FromBody] GoogleLoginRequest request, CancellationToken cancellationToken)
            => GoogleOperationAsync(() => _google.LoginAsync(request.Credential, cancellationToken));

        /// <summary>Verify a Google email challenge and complete sign-in.</summary>
        [HttpPost("/api/auth/google/verify")]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> VerifyGoogle([FromBody] VerifyGoogleRequest request, CancellationToken cancellationToken)
            => GoogleOperationAsync(() => _google.VerifyAsync(request.ChallengeId, request.Code, cancellationToken));

        /// <summary>Request another code for a Google email challenge.</summary>
        [HttpPost("/api/auth/google/resend")]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> ResendGoogle([FromBody] ResendGoogleRequest request, CancellationToken cancellationToken)
            => GoogleOperationAsync(() => _google.ResendAsync(request.ChallengeId, cancellationToken));

        private async Task<IActionResult> GoogleOperationAsync(Func<Task<GoogleLoginResult>> operation)
        {
            GoogleLoginResult result;
            try
            {
                result = await operation();
            }
            catch (VerificationEmailException)
            {
                _logger.LogWarning("Unable to send Google verification email.");
                return StatusCode(503, new { code = "email_unavailable", message = "Unable to send the verification email. Please try again later." });
            }
            catch (DefaultRoleUnavailableException)
            {
                _logger.LogError("Unable to complete Google sign-in: the default User role is missing.");
                return StatusCode(503, new { code = "default_role_unavailable", message = "Registration is temporarily unavailable." });
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex))
            {
                _logger.LogWarning("A concurrent Google authentication operation conflicted.");
                return Conflict(new { code = "google_link_conflict", message = "The account changed. Please start Google sign-in again." });
            }
            return result.Status switch
            {
                GoogleLoginStatus.Success => Ok(new { token = result.Login.Token, userRoles = result.Login.Roles }),
                GoogleLoginStatus.OtpRequired => Ok(new { status = "otp_required", challengeId = result.ChallengeId, maskedEmail = result.MaskedEmail }),
                GoogleLoginStatus.OtpSent => Ok(new { status = "otp_sent" }),
                GoogleLoginStatus.InvalidOtp => BadRequest(new { code = "invalid_otp", message = "Invalid or expired verification code." }),
                GoogleLoginStatus.ChallengeExpired => BadRequest(new { code = "challenge_expired", message = "The challenge is invalid or expired. Start Google sign-in again." }),
                GoogleLoginStatus.AttemptsExceeded => BadRequest(new { code = "attempts_exceeded", message = "Too many attempts. Start again after the challenge expires." }),
                GoogleLoginStatus.RateLimited => StatusCode(429, new { code = "rate_limited", message = "Please wait before requesting another code." }),
                GoogleLoginStatus.AccountUnavailable => StatusCode(403, new { code = "account_unavailable", message = "This account cannot sign in." }),
                GoogleLoginStatus.LinkNotAllowed => StatusCode(403, new { code = "link_not_allowed", message = "Google linking is not available for this account." }),
                GoogleLoginStatus.Conflict => Conflict(new { code = "google_link_conflict", message = "This Google account cannot be linked." }),
                GoogleLoginStatus.NotConfigured => StatusCode(503, new { code = "google_not_configured", message = "Google sign-in is not configured." }),
                GoogleLoginStatus.InvalidCredential => Unauthorized(new { code = "invalid_google_credential", message = "Invalid Google credential." }),
                _ => throw new InvalidOperationException("Unexpected Google authentication status.")
            };
        }

        private static bool IsConcurrencyConflict(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is DbUpdateConcurrencyException)
                    return true;
                if (current is SqlException sql && (sql.Number == 1205 || sql.Number == 2601 || sql.Number == 2627))
                    return true;
            }
            return false;
        }

        /// <summary>Start email verification for adding a password to the current account.</summary>
        [HttpPost("/api/auth/password/setup")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> StartPasswordSetup(CancellationToken cancellationToken)
            => PasswordOperationAsync(id => _passwordSetup.StartAsync(id, cancellationToken));

        /// <summary>Resend a password setup verification code.</summary>
        [HttpPost("/api/auth/password/setup/resend")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> ResendPasswordSetup([FromBody] ResendPasswordSetupRequest request, CancellationToken cancellationToken)
            => PasswordOperationAsync(id => _passwordSetup.ResendAsync(id, request.ChallengeId, cancellationToken));

        /// <summary>Verify the code and add the first password.</summary>
        [HttpPost("/api/auth/password/setup/verify")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> VerifyPasswordSetup([FromBody] VerifyPasswordSetupRequest request, CancellationToken cancellationToken)
            => PasswordOperationAsync(id => _passwordSetup.VerifyAsync(id, request.ChallengeId, request.Code, request.Password, cancellationToken));

        private async Task<IActionResult> PasswordOperationAsync(Func<Guid, Task<PasswordSetupResult>> operation)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Unauthorized(new { code = "invalid_session", message = "Sign in again." });
            PasswordSetupResult result;
            try
            {
                result = await operation(userId);
            }
            catch (VerificationEmailException)
            {
                _logger.LogWarning("Unable to send password setup verification email.");
                return StatusCode(503, new { code = "email_unavailable", message = "Unable to send the verification email. Please try again later." });
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex))
            {
                _logger.LogWarning("A concurrent password setup operation conflicted.");
                return Conflict(new { code = "concurrent_request", message = "The account changed. Check password status and try again." });
            }
            return result.Status switch
            {
                PasswordSetupStatus.Success => Ok(new { status = "password_added" }),
                PasswordSetupStatus.OtpRequired => Ok(new { status = "otp_required", challengeId = result.ChallengeId, maskedEmail = result.MaskedEmail }),
                PasswordSetupStatus.OtpSent => Ok(new { status = "otp_sent" }),
                PasswordSetupStatus.InvalidOtp => BadRequest(new { code = "invalid_otp", message = "Invalid or expired verification code." }),
                PasswordSetupStatus.InvalidPassword => BadRequest(new { code = "invalid_password", message = "Password must contain 8 to 256 characters." }),
                PasswordSetupStatus.ChallengeExpired => BadRequest(new { code = "challenge_expired", message = "The challenge is invalid or expired. Start again." }),
                PasswordSetupStatus.AttemptsExceeded => BadRequest(new { code = "attempts_exceeded", message = "Too many attempts. Start again after the challenge expires." }),
                PasswordSetupStatus.RateLimited => StatusCode(429, new { code = "rate_limited", message = "Please wait before requesting another code." }),
                PasswordSetupStatus.AlreadyHasPassword => Conflict(new { code = "password_exists", message = "This account already has a password." }),
                PasswordSetupStatus.NotEligible => StatusCode(403, new { code = "not_eligible", message = "Password setup is not available for this account." }),
                PasswordSetupStatus.AccountUnavailable => StatusCode(403, new { code = "account_unavailable", message = "This account is unavailable." }),
                _ => throw new InvalidOperationException("Unexpected password setup status.")
            };
        }

        [HttpGet("/api/auth/me")]
        [Authorize]
        public async Task<IActionResult> GetMe()
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Unauthorized(new { code = "invalid_session", message = "Sign in again." });
            var currentUser = await _authService.GetCurrentUserAsync(userId);

            if (currentUser == null) return NotFound(new { message = "User not found." });

            return Ok(currentUser);
        }

        /// <summary>Update the authenticated user's first and last name.</summary>
        [HttpPatch("/api/auth/me")]
        [Authorize]
        public async Task<IActionResult> UpdateMe(
            [FromBody] UpdateCurrentUserRequest request,
            CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Unauthorized(new { code = "invalid_session", message = "Sign in again." });

            var firstName = request.FirstName?.Trim();
            var lastName = request.LastName?.Trim();
            if (string.IsNullOrEmpty(firstName) || firstName.Length > 50
                || string.IsNullOrEmpty(lastName) || lastName.Length > 50)
                return BadRequest(new { code = "invalid_name", message = "First and last names must contain 1 to 50 characters." });

            try
            {
                var result = await _authService.UpdateCurrentUserAsync(userId, firstName, lastName);
                return result.Status switch
                {
                    CurrentUserUpdateStatus.Success => Ok(result.User),
                    CurrentUserUpdateStatus.AccountUnavailable => NotFound(new { code = "account_unavailable", message = "The account is unavailable." }),
                    CurrentUserUpdateStatus.NotEligible => StatusCode(403, new { code = "not_eligible", message = "Profile updates are not available for this account." }),
                    _ => throw new InvalidOperationException("Unexpected profile update status.")
                };
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex))
            {
                _logger.LogWarning("A concurrent profile update conflicted.");
                return Conflict(new { code = "concurrent_request", message = "The account changed. Please try again." });
            }
        }

        /// <summary>Start a password change after checking the current password and sending an email code.</summary>
        [HttpPost("/api/auth/password/change")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> StartPasswordChange(
            [FromBody] StartPasswordChangeRequest request,
            CancellationToken cancellationToken)
            => PasswordChangeOperationAsync(
                id => _passwordChange.StartAsync(id, request.CurrentPassword, ClientIp(), cancellationToken));

        /// <summary>Resend the code for an active password change challenge.</summary>
        [HttpPost("/api/auth/password/change/resend")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> ResendPasswordChange(
            [FromBody] ResendPasswordChangeRequest request,
            CancellationToken cancellationToken)
            => PasswordChangeOperationAsync(
                id => _passwordChange.ResendAsync(id, request.ChallengeId, ClientIp(), cancellationToken));

        /// <summary>Verify the email code and change the authenticated user's password.</summary>
        [HttpPost("/api/auth/password/change/verify")]
        [Authorize]
        [EnableRateLimiting("auth")]
        public Task<IActionResult> VerifyPasswordChange(
            [FromBody] VerifyPasswordChangeRequest request,
            CancellationToken cancellationToken)
            => PasswordChangeOperationAsync(
                id => _passwordChange.VerifyAsync(
                    id, request.ChallengeId, request.Code, request.NewPassword, ClientIp(), cancellationToken));

        private string ClientIp()
            => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        private async Task<IActionResult> PasswordChangeOperationAsync(
            Func<Guid, Task<PasswordChangeResult>> operation)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Unauthorized(new { code = "invalid_session", message = "Sign in again." });

            PasswordChangeResult result;
            try
            {
                result = await operation(userId);
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex))
            {
                _logger.LogWarning("A concurrent password change operation conflicted.");
                return Conflict(new { code = "concurrent_request", message = "The account changed. Check password status and try again." });
            }

            if (result.Status == PasswordChangeStatus.RateLimited)
                Response.Headers["Retry-After"] = result.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

            return result.Status switch
            {
                PasswordChangeStatus.OtpRequired => Ok(new { status = "otp_required", challengeId = result.ChallengeId, maskedEmail = result.MaskedEmail }),
                PasswordChangeStatus.OtpSent => Ok(new { status = "otp_sent" }),
                PasswordChangeStatus.PasswordChanged => Ok(new { status = "password_changed" }),
                PasswordChangeStatus.InvalidCurrentPassword => BadRequest(new { code = "invalid_current_password", message = "The current password is incorrect." }),
                PasswordChangeStatus.InvalidPassword => BadRequest(new { code = "invalid_password", message = "Password must contain 8 to 256 characters." }),
                PasswordChangeStatus.InvalidOtp => BadRequest(new { code = "invalid_otp", message = "Invalid or expired verification code." }),
                PasswordChangeStatus.ChallengeExpired => BadRequest(new { code = "challenge_expired", message = "The challenge is invalid or expired. Start again." }),
                PasswordChangeStatus.AttemptsExceeded => BadRequest(new { code = "attempts_exceeded", message = "Too many attempts. Start again after the challenge expires." }),
                PasswordChangeStatus.RateLimited => StatusCode(429, new { code = "rate_limited", message = "Please wait before requesting another code." }),
                PasswordChangeStatus.PasswordNotSet => Conflict(new { code = "password_not_set", message = "Use password setup to add your first password." }),
                PasswordChangeStatus.NotEligible => StatusCode(403, new { code = "not_eligible", message = "Password changes are not available for this account." }),
                PasswordChangeStatus.AccountUnavailable => StatusCode(403, new { code = "account_unavailable", message = "This account is unavailable." }),
                PasswordChangeStatus.CredentialsChanged => Conflict(new { code = "credentials_changed", message = "The account credentials changed. Start again." }),
                PasswordChangeStatus.ConcurrentRequest => Conflict(new { code = "concurrent_request", message = "The account changed. Check password status and try again." }),
                PasswordChangeStatus.EmailUnavailable => StatusCode(503, new { code = "email_unavailable", message = "Unable to send the verification email. Please try again later." }),
                PasswordChangeStatus.DeliveryUncertain => StatusCode(503, new { code = "delivery_uncertain", message = "Email delivery could not be confirmed. Resend the code before continuing." }),
                PasswordChangeStatus.Ready => throw new InvalidOperationException("Unexpected password change status."),
                _ => throw new InvalidOperationException("Unexpected password change status.")
            };
        }
    }
}
