using System.Security.Claims;
using EffortlessInsight.Api.Data;
using EffortlessInsight.Api.DTOs;
using EffortlessInsight.Api.Filters;
using EffortlessInsight.Api.Services;
using EffortlessInsight.Api.Services.Auth;
using EffortlessInsight.Api.Services.Organizations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EffortlessInsight.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthService _authService;
    private readonly ISessionService _sessionService;
    private readonly IOrganizationManagementService _organizationService;
    private readonly IOtpService _otpService;
    private readonly IQrConfirmService _qrConfirmService;
    private readonly ApplicationDbContext _dbContext;
    private readonly IFileStorageService _storage;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        IAuthService authService,
        ISessionService sessionService,
        IOrganizationManagementService organizationService,
        IOtpService otpService,
        IQrConfirmService qrConfirmService,
        ApplicationDbContext dbContext,
        IFileStorageService storage,
        IConfiguration configuration,
        ILogger<AuthController> logger )
    {
        _authService = authService;
        _sessionService = sessionService;
        _organizationService = organizationService;
        _otpService = otpService;
        _qrConfirmService = qrConfirmService;
        _dbContext = dbContext;
        _storage = storage;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Register a new user with email and password
    /// </summary>
    [HttpPost("register")]
    [ProducesResponseType(typeof(ApiResponse<RegisterResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Register( [FromBody] RegisterRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();
            var acceptLanguage = Request.Headers.AcceptLanguage.ToString();

            var result = await _authService.RegisterAsync(request, ipAddress, userAgent, acceptLanguage);

            return StatusCode(StatusCodes.Status201Created, new ApiResponse<RegisterResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "EMAIL_EXISTS")
        {
            return Conflict(new ApiErrorResponse(false, "EMAIL_EXISTS", "Email is already registered"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MOBILE_EXISTS")
        {
            return Conflict(new ApiErrorResponse(false, "MOBILE_EXISTS", "Mobile number is already registered"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MOBILE_REQUIRED")
        {
            return BadRequest(new ApiErrorResponse(false, "MOBILE_REQUIRED", "A mobile number is required to create an account"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MOBILE_NOT_VERIFIED")
        {
            return BadRequest(new ApiErrorResponse(false, "MOBILE_NOT_VERIFIED", "Please verify your mobile number with the OTP before creating the account"));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("REGISTRATION_FAILED"))
        {
            return BadRequest(new ApiErrorResponse(false, "REGISTRATION_FAILED", ex.Message.Replace("REGISTRATION_FAILED: ", "")));
        }
        catch (InvalidOperationException ex) when (ex.Message == "EMAIL_SEND_FAILED")
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new ApiErrorResponse(false, "EMAIL_SEND_FAILED", "We could not send the verification email. Your registration was not saved - please try again."));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == "23505")
        {
            // Handle unique constraint violations (race condition between check and insert)
            _logger.LogWarning(ex, "Registration failed due to unique constraint violation for email: {Email}", request.Email);

            // Check constraint name to provide specific error message
            var constraintName = pg.ConstraintName?.ToLowerInvariant() ?? "";
            if (constraintName.Contains("email") || constraintName.Contains("username"))
            {
                return Conflict(new ApiErrorResponse(false, "EMAIL_EXISTS", "Email is already registered"));
            }
            if (constraintName.Contains("mobile"))
            {
                return Conflict(new ApiErrorResponse(false, "MOBILE_EXISTS", "Mobile number is already registered"));
            }

            // Generic duplicate message if constraint name doesn't match known patterns
            return Conflict(new ApiErrorResponse(false, "DUPLICATE_ACCOUNT", "An account with these details already exists"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Registration failed for email: {Email}", request.Email);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Verify email address using token from email link
    /// </summary>
    [HttpPost("verify-email")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> VerifyEmail( [FromBody] VerifyEmailRequest request )
    {
        try
        {
            await _authService.VerifyEmailAsync(request.Token);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Email verified successfully",
                RedirectUrl = "/onboarding"
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_TOKEN")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_TOKEN", "Verification token is invalid"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "ALREADY_VERIFIED")
        {
            return BadRequest(new ApiErrorResponse(false, "ALREADY_VERIFIED", "Email is already verified"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Email verification failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Login with email and password
    /// </summary>
    [HttpPost("login")]
    [ProducesResponseType(typeof(ApiResponse<LoginResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorRequiredResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Login( [FromBody] LoginRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();
            var acceptLanguage = Request.Headers.AcceptLanguage.ToString();

            var result = await _authService.LoginAsync(request, ipAddress, userAgent, acceptLanguage);

            if (result is TwoFactorRequiredResponse twoFactorResponse)
            {
                return Ok(new ApiResponse<TwoFactorRequiredResponse>(true, twoFactorResponse));
            }

            return Ok(new ApiResponse<LoginResponse>(true, (LoginResponse)result));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_CREDENTIALS")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_CREDENTIALS", "Invalid email or password"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "EMAIL_NOT_VERIFIED")
        {
            return Unauthorized(new ApiErrorResponse(false, "EMAIL_NOT_VERIFIED", "Please verify your email before logging in"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message.StartsWith("ACCOUNT_LOCKED"))
        {
            var minutes = ex.Message.Contains(":") ? ex.Message.Split(':')[1] : "15";
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(false, "ACCOUNT_LOCKED", $"Account locked due to too many failed attempts. Try again in {minutes} minutes."));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "ACCOUNT_DISABLED")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(false, "ACCOUNT_DISABLED", "Account has been disabled"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login failed for email: {Email}", request.Email);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Refresh access token using refresh token
    /// </summary>
    [HttpPost("refresh")]
    [ProducesResponseType(typeof(ApiResponse<TokenResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> RefreshToken( [FromBody] RefreshTokenRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();

            var result = await _authService.RefreshTokenAsync(request.RefreshToken, ipAddress, userAgent);

            return Ok(new ApiResponse<TokenResponse>(true, result));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_REFRESH_TOKEN")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_REFRESH_TOKEN", "Refresh token is invalid"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "REFRESH_TOKEN_EXPIRED")
        {
            return Unauthorized(new ApiErrorResponse(false, "REFRESH_TOKEN_EXPIRED", "Refresh token has expired"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "ACCOUNT_DISABLED")
        {
            return Unauthorized(new ApiErrorResponse(false, "ACCOUNT_DISABLED", "Account has been disabled"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Token refresh failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Request password reset email
    /// </summary>
    [HttpPost("forgot-password")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ForgotPassword( [FromBody] ForgotPasswordRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();

            await _authService.ForgotPasswordAsync(request.Email, ipAddress);

            // Always return success to prevent email enumeration
            return Ok(new ApiResponse<object>(true, new
            {
                Message = "If the email exists, a password reset link has been sent"
            }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Forgot password failed for email: {Email}", request.Email);
            // Still return success to prevent email enumeration
            return Ok(new ApiResponse<object>(true, new
            {
                Message = "If the email exists, a password reset link has been sent"
            }));
        }
    }

    /// <summary>
    /// Reset password using token from email
    /// </summary>
    [HttpPost("reset-password")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResetPassword( [FromBody] ResetPasswordRequest request )
    {
        try
        {
            await _authService.ResetPasswordAsync(request);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Password reset successful. Please log in with your new password."
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PASSWORD_MISMATCH")
        {
            return BadRequest(new ApiErrorResponse(false, "PASSWORD_MISMATCH", "Passwords do not match"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_TOKEN")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_TOKEN", "Reset token is invalid or expired"));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("PASSWORD_RESET_FAILED"))
        {
            return BadRequest(new ApiErrorResponse(false, "PASSWORD_TOO_WEAK", "Password does not meet requirements"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Password reset failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Change password for authenticated user
    /// </summary>
    [Authorize]
    [HttpPut("change-password")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ChangePassword( [FromBody] ChangePasswordRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            await _authService.ChangePasswordAsync(userId, request, GetCurrentSessionId());

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Password changed successfully"
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PASSWORD_MISMATCH")
        {
            return BadRequest(new ApiErrorResponse(false, "PASSWORD_MISMATCH", "Passwords do not match"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_CURRENT_PASSWORD")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_CURRENT_PASSWORD", "Current password is incorrect"));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("PASSWORD_CHANGE_FAILED"))
        {
            return BadRequest(new ApiErrorResponse(false, "PASSWORD_TOO_WEAK", "Password does not meet requirements"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Password change failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Logout current session
    /// </summary>
    [Authorize]
    [AllowUnverifiedMobile]
    [HttpPost("logout")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Logout( [FromBody] LogoutRequest? request )
    {
        try
        {
            var userId = GetCurrentUserId();
            var currentSessionId = GetCurrentSessionId();

            await _authService.LogoutAsync(userId, currentSessionId, request?.AllDevices ?? false);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Logged out successfully"
            }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Logout failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Update the signed-in user's own profile.
    /// </summary>
    /// <remarks>
    /// The mobile client has always PATCHed this route; it simply did not
    /// exist, so every save came back 405 and surfaced as "Failed to update
    /// profile" (TC-MOB-063).
    /// </remarks>
    [Authorize]
    [HttpPatch("me")]
    [ProducesResponseType(typeof(ApiResponse<UserProfileDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateCurrentUser( [FromBody] UpdateProfileRequest request )
    {
        var userId = GetCurrentUserId();

        var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null);
        if (user == null)
        {
            return NotFound(new ApiErrorResponse(false, "USER_NOT_FOUND", "User not found"));
        }

        if (request.Name != null)
        {
            var name = request.Name.Trim();
            if (name.Length < 2)
            {
                return BadRequest(new ApiErrorResponse(
                    false, "INVALID_NAME", "Name must be at least 2 characters"));
            }
            user.Name = name;
        }

        // Email and mobile are not editable here (like email, the mobile is only
        // set through the OTP-verified signup flows); support changes them if needed.

        if (request.AvatarUrl != null)
        {
            user.AvatarUrl = string.IsNullOrWhiteSpace(request.AvatarUrl) ? null : request.AvatarUrl.Trim();
        }

        user.UpdatedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();

        // Return the same shape as GET so the client can reuse its mapping.
        return await GetCurrentUser();
    }

    /// <summary>
    /// Get current user profile
    /// </summary>
    [Authorize]
    [AllowUnverifiedMobile]
    [HttpGet("me")]
    [ProducesResponseType(typeof(ApiResponse<UserProfileDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCurrentUser()
    {
        try
        {
            var userId = GetCurrentUserId();

            var user = await _dbContext.Users
                .Include(u => u.Organization)
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null)
            {
                return NotFound(new ApiErrorResponse(false, "USER_NOT_FOUND", "User not found"));
            }

            // Get all organization memberships for this user
            var memberships = await _dbContext.OrganizationMembers
                .Include(m => m.Organization)
                .Where(m => m.UserId == userId && m.Status == "active" && m.Organization.DeletedAt == null)
                .ToListAsync();

            // Get current organization from claims or user's default
            var currentOrgIdClaim = User.FindFirst("org_id")?.Value;
            Guid? currentOrgId = !string.IsNullOrEmpty(currentOrgIdClaim) && Guid.TryParse(currentOrgIdClaim, out var id) ? id : user.OrganizationId;

            // Determine current organization
            UserOrganizationDto? currentOrg = null;
            var currentMembership = memberships.FirstOrDefault(m => m.OrganizationId == currentOrgId);
            if (currentMembership != null)
            {
                currentOrg = new UserOrganizationDto(
                    currentMembership.OrganizationId,
                    currentMembership.Organization.Name,
                    currentMembership.Role
                );
            }
            else if (user.Organization != null)
            {
                // Fallback to legacy single-org relationship
                currentOrg = new UserOrganizationDto(
                    user.Organization.Id,
                    user.Organization.Name,
                    user.Role
                );
            }

            // Build list of all organizations
            var organizations = memberships.Select(m => new UserOrganizationDto(
                m.OrganizationId,
                m.Organization.Name,
                m.Role
            )).ToList();

            // If no memberships found but user has legacy org, include it
            if (!organizations.Any() && currentOrg != null)
            {
                organizations.Add(currentOrg);
            }

            var profile = new UserProfileDto(
                Id: user.Id,
                Email: user.Email!,
                Name: user.Name,
                Mobile: user.Mobile,
                AvatarUrl: await _storage.ResolveAvatarUrlAsync(user.AvatarUrl),
                EmailVerified: user.EmailConfirmed,
                MobileVerified: user.IsMobileVerified,
                Is2faEnabled: user.Is2faEnabled,
                HasPassword: !string.IsNullOrEmpty(user.PasswordHash),
                Role: currentOrg?.Role ?? user.Role,
                Organization: currentOrg,
                Organizations: organizations,
                Preferences: user.Preferences,
                CreatedAt: user.CreatedAt,
                LastLogin: user.LastLoginAt,
                IsCA: user.IsCA,
                MobileVerificationRequired: !user.IsMobileVerified &&
                    _configuration.GetValue("MobileVerification:RequiredForSignup", true)
            );

            return Ok(new ApiResponse<UserProfileDto>(true, profile));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get current user failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Switch to a different organization
    /// </summary>
    [Authorize]
    [HttpPost("switch-organization")]
    [ProducesResponseType(typeof(ApiResponse<SwitchOrganizationResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SwitchOrganization( [FromBody] SwitchOrganizationRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();

            var result = await _organizationService.SwitchOrganizationAsync(request, userId, ipAddress, userAgent, GetCurrentSessionId());

            return Ok(new ApiResponse<SwitchOrganizationResponse>(true, result));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "NOT_A_MEMBER")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(false, "NOT_A_MEMBER", "You are not a member of this organization or your access has expired"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "SESSION_ALREADY_REPLACED")
        {
            return StatusCode(StatusCodes.Status409Conflict,
                new ApiErrorResponse(false, "SESSION_ALREADY_REPLACED", "This session was already replaced by another request"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Switch organization failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Returns the mobile verification settings (which methods are enabled).
    /// Used by the frontend to conditionally show SMS OTP and/or QR verification options.
    /// </summary>
    [HttpGet("signup/verification-settings")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.MobileVerificationSettingsResponse>), StatusCodes.Status200OK)]
    public IActionResult GetVerificationSettings()
    {
        var smsOtpEnabled = _otpService.IsEnabled();
        var qrEnabled = _qrConfirmService.IsEnabled();
        var verificationRequired = _configuration.GetValue("MobileVerification:RequiredForSignup", true);

        return Ok(new ApiResponse<DTOs.MobileVerificationSettingsResponse>(true,
            new DTOs.MobileVerificationSettingsResponse(smsOtpEnabled, qrEnabled, verificationRequired)));
    }

    /// <summary>
    /// Request an OTP to verify a mobile number during signup.
    /// Rejects numbers that are already registered.
    /// </summary>
    [HttpPost("signup/otp/request")]
    [ProducesResponseType(typeof(ApiResponse<OtpResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> RequestSignupOtp( [FromBody] OtpRequestRequest request )
    {
        try
        {
            if (!_otpService.IsEnabled())
            {
                return BadRequest(new ApiErrorResponse(false, "SMS_OTP_DISABLED", "SMS OTP verification is not enabled"));
            }

            var normalized = new string(request.Mobile.Where(char.IsDigit).ToArray());
            if (normalized.Length < 10)
            {
                return BadRequest(new ApiErrorResponse(false, "INVALID_MOBILE", "Please enter a valid 10-digit mobile number"));
            }

            // Same uniqueness rule as registration, checked up-front so we
            // don't burn SMS credits on numbers that can't sign up anyway.
            var last10 = normalized[^10..];
            var mobileExists = await _dbContext.Users
                .AnyAsync(u => u.MobileNormalized == last10 && u.DeletedAt == null);
            if (mobileExists)
            {
                return Conflict(new ApiErrorResponse(false, "MOBILE_EXISTS", "Mobile number is already registered"));
            }

            var ipAddress = GetClientIpAddress();
            var result = await _otpService.RequestOtpAsync(request.Mobile, "signup", ipAddress);
            return Ok(new ApiResponse<OtpResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("RATE_LIMIT_EXCEEDED"))
        {
            var retryAfter = ex.Message.Split(':').Length > 1 ? ex.Message.Split(':')[1] : "3600";
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new ApiErrorResponse(false, "RATE_LIMIT_EXCEEDED", $"Too many OTP requests. Try again in {retryAfter} seconds."));
        }
        catch (InvalidOperationException ex) when (ex.Message == "SMS_SEND_FAILED")
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new ApiErrorResponse(false, "SMS_SEND_FAILED", "We could not send the OTP right now. Please try again in a moment."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Signup OTP request failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Verify the signup OTP; returns a short-lived single-use token that
    /// must accompany the register call for the same mobile number.
    /// </summary>
    [HttpPost("signup/otp/verify")]
    [ProducesResponseType(typeof(ApiResponse<MobileVerificationResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> VerifySignupOtp( [FromBody] SignupOtpVerifyRequest request )
    {
        try
        {
            if (!_otpService.IsEnabled())
            {
                return BadRequest(new ApiErrorResponse(false, "SMS_OTP_DISABLED", "SMS OTP verification is not enabled"));
            }

            var valid = await _otpService.VerifyOtpAsync(request.Mobile, request.Otp, "signup");
            if (!valid)
            {
                return Unauthorized(new ApiErrorResponse(false, "INVALID_OTP", "Invalid or expired OTP"));
            }

            var token = await _otpService.IssueVerificationTokenAsync(request.Mobile, "signup");

            // Record the verified-but-not-registered lead. Registration deletes
            // it on success; whatever remains is the admin follow-up call list.
            // Never let lead bookkeeping break the user's verification.
            try
            {
                await UpsertSignupAttemptAsync(request);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to record signup attempt for verified mobile");
            }

            return Ok(new ApiResponse<MobileVerificationResponse>(true,
                new MobileVerificationResponse(token, ExpiresIn: 30 * 60)));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MAX_ATTEMPTS_EXCEEDED")
        {
            return BadRequest(new ApiErrorResponse(false, "MAX_ATTEMPTS_EXCEEDED", "Too many invalid OTP attempts. Please request a new OTP."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Signup OTP verification failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    private async Task UpsertSignupAttemptAsync( SignupOtpVerifyRequest request )
    {
        var digits = new string(request.Mobile.Where(char.IsDigit).ToArray());
        if (digits.Length < 10)
        {
            return;
        }

        var normalized = digits[^10..];
        var source = request.Source?.ToLowerInvariant() == "mobile" ? "mobile" : "web";

        var attempt = await _dbContext.SignupAttempts
            .FirstOrDefaultAsync(a => a.MobileNormalized == normalized);

        if (attempt == null)
        {
            attempt = new Data.Entities.SignupAttempt
            {
                Mobile = request.Mobile,
                MobileNormalized = normalized
            };
            _dbContext.SignupAttempts.Add(attempt);
        }
        else
        {
            attempt.UpdatedAt = DateTime.UtcNow;
        }

        attempt.MobileVerifiedAt = DateTime.UtcNow;
        attempt.Source = source;
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            attempt.Name = request.Name.Trim();
        }
        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            attempt.Email = request.Email.Trim();
        }

        // Store UTM parameters
        attempt.UtmSource = request.UtmSource;
        attempt.UtmMedium = request.UtmMedium;
        attempt.UtmCampaign = request.UtmCampaign;
        attempt.UtmTerm = request.UtmTerm;
        attempt.UtmContent = request.UtmContent;

        await _dbContext.SaveChangesAsync();
    }

    // =========================================================================
    // QR Phone Confirmation (alternative to SMS OTP)
    // =========================================================================

    /// <summary>
    /// Create a QR confirmation session for signup.
    /// Returns a session_id for polling and a QR image to display.
    /// </summary>
    [HttpPost("signup/qr/create")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.QrSessionResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CreateSignupQrSession( [FromBody] DTOs.QrSessionRequest request )
    {
        try
        {
            if (!_qrConfirmService.IsEnabled())
            {
                return BadRequest(new ApiErrorResponse(false, "QR_CONFIRMATION_DISABLED", "QR phone confirmation is not enabled"));
            }

            // Normalize and check if mobile is already registered
            var normalizedMobile = NormalizeMobile(request.Mobile);
            var existingUser = await _dbContext.Users
                .FirstOrDefaultAsync(u => u.MobileNormalized == normalizedMobile);

            if (existingUser != null)
            {
                // Return fake session to prevent account enumeration
                return Ok(new ApiResponse<DTOs.QrSessionResponse>(true, new DTOs.QrSessionResponse(
                    SessionId: Guid.NewGuid().ToString("N")[..16],
                    QrUrl: $"https://effortlessinsight.in/confirm-phone?token={Guid.NewGuid():N}",
                    QrImage: "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==",
                    ExpiresIn: 120
                )));
            }

            var ipAddress = GetClientIpAddress();
            var result = await _qrConfirmService.CreateSessionAsync(request.Mobile, ipAddress);

            return Ok(new ApiResponse<DTOs.QrSessionResponse>(true, new DTOs.QrSessionResponse(
                result.SessionId, result.QrUrl, result.QrImage, result.ExpiresIn
            )));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("RATE_LIMIT_EXCEEDED"))
        {
            var retryAfter = ex.Message.Split(':').Length > 1 ? ex.Message.Split(':')[1] : "3600";
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new ApiErrorResponse(false, "RATE_LIMIT_EXCEEDED", $"Too many QR requests. Try again in {retryAfter} seconds."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create QR session");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Poll the status of a QR confirmation session.
    /// </summary>
    [HttpGet("signup/qr/status/{sessionId}")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.QrStatusResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQrSessionStatus( string sessionId )
    {
        var status = await _qrConfirmService.GetSessionStatusAsync(sessionId);
        return Ok(new ApiResponse<DTOs.QrStatusResponse>(true, new DTOs.QrStatusResponse(
            status.Status, status.ExpiresIn, status.ConfirmedAt
        )));
    }

    /// <summary>
    /// Get info about a QR confirmation token (for the mobile confirmation page).
    /// </summary>
    [HttpGet("signup/qr/info")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.QrConfirmInfoResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetQrConfirmInfo( [FromQuery] string token )
    {
        var info = await _qrConfirmService.GetConfirmInfoAsync(token);
        if (info == null)
        {
            return NotFound(new ApiErrorResponse(false, "INVALID_TOKEN", "This confirmation link is invalid or has expired."));
        }

        return Ok(new ApiResponse<DTOs.QrConfirmInfoResponse>(true, new DTOs.QrConfirmInfoResponse(
            info.MaskedMobile, info.ExpiresIn
        )));
    }

    /// <summary>
    /// Confirm a QR session from the mobile device.
    /// </summary>
    [HttpPost("signup/qr/confirm")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.QrConfirmResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status410Gone)]
    public async Task<IActionResult> ConfirmQrSession( [FromBody] DTOs.QrConfirmRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var result = await _qrConfirmService.ConfirmAsync(request.Token, ipAddress);
            return Ok(new ApiResponse<DTOs.QrConfirmResponse>(true, new DTOs.QrConfirmResponse(
                result.Success, result.Message
            )));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_TOKEN")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_TOKEN", "This confirmation link is invalid."));
        }
        catch (InvalidOperationException ex) when (ex.Message == "TOKEN_EXPIRED")
        {
            return StatusCode(StatusCodes.Status410Gone,
                new ApiErrorResponse(false, "TOKEN_EXPIRED", "This confirmation link has expired."));
        }
        catch (InvalidOperationException ex) when (ex.Message == "TOKEN_USED")
        {
            return BadRequest(new ApiErrorResponse(false, "TOKEN_USED", "This confirmation link has already been used."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "QR confirmation failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get a verification token after successful QR confirmation.
    /// </summary>
    [HttpPost("signup/qr/token/{sessionId}")]
    [ProducesResponseType(typeof(ApiResponse<DTOs.QrVerificationTokenResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetQrVerificationToken( string sessionId )
    {
        var token = await _qrConfirmService.IssueVerificationTokenAsync(sessionId);
        if (token == null)
        {
            return BadRequest(new ApiErrorResponse(false, "NOT_CONFIRMED", "Session is not confirmed or has expired"));
        }

        return Ok(new ApiResponse<DTOs.QrVerificationTokenResponse>(true, new DTOs.QrVerificationTokenResponse(
            token, ExpiresIn: 30 * 60
        )));
    }

    private static string NormalizeMobile( string mobile )
    {
        var digits = new string(mobile.Where(char.IsDigit).ToArray());
        return digits.Length >= 10 ? digits[^10..] : digits;
    }

    // =========================================================================
    // Complete Signup (OAuth)
    // =========================================================================

    /// <summary>
    /// Send the OTP that verifies the mobile number of a signed-in user who has none
    /// verified yet (Google/Microsoft sign-ups).
    /// </summary>
    [Authorize]
    [AllowUnverifiedMobile]
    [HttpPost("complete-signup/otp")]
    [ProducesResponseType(typeof(ApiResponse<OtpResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> RequestCompleteSignupOtp( [FromBody] CompleteSignupOtpRequest request )
    {
        try
        {
            var result = await _authService.RequestCompleteSignupOtpAsync(
                GetCurrentUserId(), request.Mobile, GetClientIpAddress());
            return Ok(new ApiResponse<OtpResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("RATE_LIMIT_EXCEEDED"))
        {
            var retryAfter = ex.Message.Split(':').Length > 1 ? ex.Message.Split(':')[1] : "3600";
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new ApiErrorResponse(false, "RATE_LIMIT_EXCEEDED", $"Too many OTP requests. Try again in {retryAfter} seconds."));
        }
        catch (InvalidOperationException ex) when (ex.Message == "SMS_SEND_FAILED")
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new ApiErrorResponse(false, "SMS_SEND_FAILED", "We could not send the OTP right now. Please try again in a moment."));
        }
        catch (InvalidOperationException ex) when (CompleteSignupError(ex.Message) is { } error)
        {
            return error;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Complete signup OTP request failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Verify the OTP, save the mobile as verified, and record terms acceptance and the CA flag.
    /// The client then refreshes its token so it carries mobile_verified=true.
    /// </summary>
    [Authorize]
    [AllowUnverifiedMobile]
    [HttpPost("complete-signup")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompleteSignup( [FromBody] CompleteSignupRequest request )
    {
        try
        {
            await _authService.CompleteSignupAsync(GetCurrentUserId(), request);
            return Ok(new ApiResponse<object>(true, new { Message = "Mobile number verified" }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_OTP")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_OTP", "Invalid or expired OTP"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MAX_ATTEMPTS_EXCEEDED")
        {
            return BadRequest(new ApiErrorResponse(false, "MAX_ATTEMPTS_EXCEEDED", "Too many invalid OTP attempts. Please request a new OTP."));
        }
        catch (InvalidOperationException ex) when (CompleteSignupError(ex.Message) is { } error)
        {
            return error;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Complete signup failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    private IActionResult? CompleteSignupError( string code ) => code switch
    {
        "ALREADY_VERIFIED" => BadRequest(new ApiErrorResponse(false, "ALREADY_VERIFIED", "Your mobile number is already verified")),
        "INVALID_MOBILE" => BadRequest(new ApiErrorResponse(false, "INVALID_MOBILE", "Please enter a valid 10-digit Indian mobile number")),
        "TERMS_REQUIRED" => BadRequest(new ApiErrorResponse(false, "TERMS_REQUIRED", "You must accept the terms and conditions")),
        "MOBILE_EXISTS" => Conflict(new ApiErrorResponse(false, "MOBILE_EXISTS", "Mobile number is already registered")),
        _ => null
    };

    /// <summary>
    /// Request OTP for login
    /// </summary>
    [HttpPost("otp/request")]
    [ProducesResponseType(typeof(ApiResponse<OtpResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> RequestOtp( [FromBody] OtpRequestRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var result = await _authService.RequestOtpLoginAsync(request.Mobile, ipAddress);

            return Ok(new ApiResponse<OtpResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MOBILE_NOT_FOUND")
        {
            return NotFound(new ApiErrorResponse(false, "MOBILE_NOT_FOUND", "Mobile number not registered"));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("RATE_LIMIT_EXCEEDED"))
        {
            var retryAfter = ex.Message.Split(':').Length > 1 ? ex.Message.Split(':')[1] : "3600";
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new ApiErrorResponse(false, "RATE_LIMIT_EXCEEDED", $"Too many OTP requests. Try again in {retryAfter} seconds."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OTP request failed for mobile: {Mobile}", request.Mobile);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Verify OTP and login
    /// </summary>
    [HttpPost("otp/verify")]
    [ProducesResponseType(typeof(ApiResponse<LoginResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorRequiredResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> VerifyOtp( [FromBody] OtpVerifyRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();

            var result = await _authService.VerifyOtpLoginAsync(request, ipAddress, userAgent);

            if (result is TwoFactorRequiredResponse twoFactorResponse)
            {
                return Ok(new ApiResponse<TwoFactorRequiredResponse>(true, twoFactorResponse));
            }

            return Ok(new ApiResponse<LoginResponse>(true, (LoginResponse)result));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_OTP")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_OTP", "Invalid or expired OTP"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "USER_NOT_FOUND")
        {
            return Unauthorized(new ApiErrorResponse(false, "USER_NOT_FOUND", "No account found with this mobile number"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "ACCOUNT_DISABLED")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(false, "ACCOUNT_DISABLED", "Account has been disabled"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MAX_ATTEMPTS_EXCEEDED")
        {
            return BadRequest(new ApiErrorResponse(false, "MAX_ATTEMPTS_EXCEEDED", "Too many invalid OTP attempts. Please request a new OTP."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OTP verification failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Setup two-factor authentication
    /// </summary>
    [Authorize]
    [HttpPost("2fa/setup")]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorSetupResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Setup2fa()
    {
        try
        {
            var userId = GetCurrentUserId();
            var result = await _authService.Setup2faAsync(userId);

            return Ok(new ApiResponse<TwoFactorSetupResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "2FA_ALREADY_ENABLED")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_ALREADY_ENABLED", "Two-factor authentication is already enabled"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "2FA setup failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Verify 2FA setup with TOTP code
    /// </summary>
    [Authorize]
    [HttpPost("2fa/verify-setup")]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorVerifySetupResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> VerifySetup2fa( [FromBody] TwoFactorVerifySetupRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            var result = await _authService.VerifySetup2faAsync(userId, request.Code);

            return Ok(new ApiResponse<TwoFactorVerifySetupResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "2FA_ALREADY_ENABLED")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_ALREADY_ENABLED", "Two-factor authentication is already enabled"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "2FA_SETUP_NOT_FOUND")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_SETUP_NOT_FOUND", "No pending 2FA setup found. Please start setup again."));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_2FA_CODE")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_2FA_CODE", "Invalid verification code"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "2FA verify setup failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Complete login with 2FA code
    /// </summary>
    [HttpPost("2fa/login")]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorLoginResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Login2fa( [FromBody] TwoFactorLoginRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();

            var result = await _authService.Complete2faLoginAsync(request, ipAddress, userAgent);

            return Ok(new ApiResponse<TwoFactorLoginResponse>(true, result));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_PARTIAL_TOKEN")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_PARTIAL_TOKEN", "Session expired. Please login again."));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_2FA_CODE")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_2FA_CODE", "Invalid verification code"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "2FA_NOT_ENABLED")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_NOT_ENABLED", "Two-factor authentication is not enabled"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "2FA login failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Disable two-factor authentication
    /// </summary>
    [Authorize]
    [HttpDelete("2fa")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Disable2fa( [FromBody] TwoFactorDisableRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            await _authService.Disable2faAsync(userId, request.Password, request.Code);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Two-factor authentication disabled successfully"
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "2FA_NOT_ENABLED")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_NOT_ENABLED", "Two-factor authentication is not enabled"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PASSWORD_REQUIRED")
        {
            return BadRequest(new ApiErrorResponse(false, "PASSWORD_REQUIRED", "Password is required for users with password authentication"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "2FA_NOT_CONFIGURED")
        {
            return BadRequest(new ApiErrorResponse(false, "2FA_NOT_CONFIGURED", "Two-factor authentication is not properly configured"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_PASSWORD")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_PASSWORD", "Password is incorrect"));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_2FA_CODE")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_2FA_CODE", "Verification code is invalid"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "2FA disable failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get all active sessions for current user
    /// </summary>
    [Authorize]
    [HttpGet("sessions")]
    [ProducesResponseType(typeof(ApiResponse<SessionListResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSessions()
    {
        try
        {
            var userId = GetCurrentUserId();
            var currentSessionId = GetCurrentSessionId() ?? "";

            var result = await _sessionService.GetUserSessionsAsync(userId, currentSessionId);

            return Ok(new ApiResponse<SessionListResponse>(true, result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get sessions failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Revoke a specific session
    /// </summary>
    [Authorize]
    [HttpDelete("sessions/{sessionId}")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeSession( Guid sessionId )
    {
        try
        {
            var userId = GetCurrentUserId();
            var currentSessionId = GetCurrentSessionId() ?? "";

            await _sessionService.RevokeSessionAsync(userId, sessionId, currentSessionId);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = "Session revoked successfully"
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "SESSION_NOT_FOUND")
        {
            return NotFound(new ApiErrorResponse(false, "SESSION_NOT_FOUND", "Session not found"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "CANNOT_REVOKE_CURRENT_SESSION")
        {
            return BadRequest(new ApiErrorResponse(false, "CANNOT_REVOKE_CURRENT_SESSION", "Cannot revoke current session. Use logout instead."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Revoke session failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get enabled OAuth providers
    /// </summary>
    [HttpGet("oauth/providers")]
    [ProducesResponseType(typeof(ApiResponse<OAuthProvidersResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOAuthProviders()
    {
        try
        {
            var result = await _authService.GetEnabledOAuthProvidersAsync();
            return Ok(new ApiResponse<OAuthProvidersResponse>(true, result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get OAuth providers failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get OAuth login URL for a provider
    /// </summary>
    /// <param name="provider">OAuth provider (google, microsoft)</param>
    /// <param name="state">Optional custom state token</param>
    /// <param name="forceReauth">If true, forces re-authentication even if user is already signed in to provider</param>
    /// <param name="redirectUri">Optional redirect URI for mobile apps (deep link scheme)</param>
    /// <param name="platform">Optional platform identifier (web, ios, android)</param>
    [HttpGet("oauth/{provider}/login")]
    [ProducesResponseType(typeof(ApiResponse<OAuthLoginUrlResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetOAuthLoginUrl(
        string provider,
        [FromQuery] string? state,
        [FromQuery] bool forceReauth = false,
        [FromQuery] string? redirectUri = null,
        [FromQuery] string? platform = null )
    {
        try
        {
            var result = await _authService.GetOAuthLoginUrlAsync(provider, state, forceReauth, redirectUri, platform);
            return Ok(new ApiResponse<OAuthLoginUrlResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message.EndsWith("_NOT_CONFIGURED"))
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_NOT_CONFIGURED",
                $"OAuth provider '{provider}' is not configured"));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_PROVIDER", ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get OAuth login URL failed for provider: {Provider}", provider);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Handle OAuth callback
    /// </summary>
    [HttpPost("oauth/{provider}/callback")]
    [ProducesResponseType(typeof(ApiResponse<LoginResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<TwoFactorRequiredResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> HandleOAuthCallback( string provider, [FromBody] OAuthCallbackRequest request )
    {
        try
        {
            var ipAddress = GetClientIpAddress();
            var userAgent = Request.Headers.UserAgent.ToString();
            var acceptLanguage = Request.Headers.AcceptLanguage.ToString();

            var result = await _authService.HandleOAuthCallbackAsync(provider, request, ipAddress, userAgent, acceptLanguage);

            if (result is TwoFactorRequiredResponse twoFactorResponse)
            {
                return Ok(new ApiResponse<TwoFactorRequiredResponse>(true, twoFactorResponse));
            }

            return Ok(new ApiResponse<LoginResponse>(true, (LoginResponse)result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MISSING_OAUTH_STATE")
        {
            return BadRequest(new ApiErrorResponse(false, "MISSING_STATE", "OAuth state parameter is required"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_OAUTH_STATE")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_STATE", "Invalid or expired OAuth state"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "OAUTH_PROVIDER_MISMATCH")
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_MISMATCH", "OAuth provider mismatch - possible tampering detected"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "FAILED_TO_GET_USER_INFO")
        {
            return BadRequest(new ApiErrorResponse(false, "OAUTH_FAILED", "Failed to retrieve user information from provider"));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("REGISTRATION_FAILED"))
        {
            return BadRequest(new ApiErrorResponse(false, "REGISTRATION_FAILED",
                ex.Message.Replace("REGISTRATION_FAILED: ", "")));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "ACCOUNT_DISABLED")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(false, "ACCOUNT_DISABLED", "Account has been disabled"));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_PROVIDER", ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OAuth callback failed for provider: {Provider}", provider);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get current user's OAuth provider info (legacy single-provider)
    /// </summary>
    [Authorize]
    [HttpGet("oauth/info")]
    [ProducesResponseType(typeof(ApiResponse<UserOAuthInfoResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUserOAuthInfo()
    {
        try
        {
            var userId = GetCurrentUserId();
            var result = await _authService.GetUserOAuthInfoAsync(userId);

            if (result == null)
            {
                return NotFound(new ApiErrorResponse(false, "USER_NOT_FOUND", "User not found"));
            }

            return Ok(new ApiResponse<UserOAuthInfoResponse>(true, result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get OAuth info failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Get all OAuth providers linked to the current user
    /// </summary>
    [Authorize]
    [HttpGet("oauth/providers/linked")]
    [ProducesResponseType(typeof(ApiResponse<UserOAuthProvidersResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUserOAuthProviders()
    {
        try
        {
            var userId = GetCurrentUserId();
            var result = await _authService.GetUserOAuthProvidersAsync(userId);

            return Ok(new ApiResponse<UserOAuthProvidersResponse>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "USER_NOT_FOUND")
        {
            return NotFound(new ApiErrorResponse(false, "USER_NOT_FOUND", "User not found"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get user OAuth providers failed");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Link an additional OAuth provider to the current user's account
    /// </summary>
    [Authorize]
    [HttpPost("oauth/{provider}/link")]
    [ProducesResponseType(typeof(ApiResponse<LinkedOAuthProviderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> LinkOAuthProvider( string provider, [FromBody] OAuthCallbackRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            var result = await _authService.LinkOAuthProviderAsync(userId, provider, request.Code, request.State);

            return Ok(new ApiResponse<LinkedOAuthProviderDto>(true, result));
        }
        catch (InvalidOperationException ex) when (ex.Message == "MISSING_OAUTH_STATE")
        {
            return BadRequest(new ApiErrorResponse(false, "MISSING_STATE", "OAuth state parameter is required"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "INVALID_OAUTH_STATE")
        {
            return BadRequest(new ApiErrorResponse(false, "INVALID_STATE", "Invalid or expired OAuth state"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "OAUTH_PROVIDER_MISMATCH")
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_MISMATCH", "OAuth provider mismatch"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PROVIDER_ALREADY_LINKED")
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_ALREADY_LINKED",
                $"The {provider} provider is already linked to your account"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PROVIDER_LINKED_TO_ANOTHER_USER")
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_LINKED_TO_ANOTHER_USER",
                $"This {provider} account is already linked to a different user"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "FAILED_TO_GET_USER_INFO")
        {
            return BadRequest(new ApiErrorResponse(false, "OAUTH_FAILED", "Failed to retrieve user information from provider"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Link OAuth provider failed for provider: {Provider}", provider);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Disconnect an OAuth provider from user account
    /// </summary>
    /// <remarks>
    /// Requires password verification. Cannot disconnect if it would leave the account without any auth method.
    /// </remarks>
    [Authorize]
    [HttpDelete("oauth/{provider}")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DisconnectOAuth( string provider, [FromBody] DisconnectOAuthRequest request )
    {
        try
        {
            var userId = GetCurrentUserId();
            await _authService.DisconnectOAuthAsync(userId, provider, request.Password);

            return Ok(new ApiResponse<object>(true, new
            {
                Message = $"{provider} provider disconnected successfully"
            }));
        }
        catch (InvalidOperationException ex) when (ex.Message == "PROVIDER_NOT_LINKED")
        {
            return BadRequest(new ApiErrorResponse(false, "PROVIDER_NOT_LINKED",
                $"The {provider} provider is not linked to this account"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "LAST_AUTH_METHOD")
        {
            return BadRequest(new ApiErrorResponse(false, "LAST_AUTH_METHOD",
                "Cannot disconnect the last authentication method. Set a password or link another provider first."));
        }
        catch (UnauthorizedAccessException ex) when (ex.Message == "INVALID_PASSWORD")
        {
            return Unauthorized(new ApiErrorResponse(false, "INVALID_PASSWORD", "Password is incorrect"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Disconnect OAuth failed for provider: {Provider}", provider);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(false, "INTERNAL_ERROR", "An unexpected error occurred"));
        }
    }

    /// <summary>
    /// Disconnect OAuth provider from user account (legacy endpoint)
    /// </summary>
    [Authorize]
    [HttpDelete("oauth")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DisconnectOAuthLegacy( [FromBody] DisconnectOAuthRequest request )
    {
        // Redirect to the new endpoint
        return await DisconnectOAuth(request.Provider, request);
    }

    #region Private Methods

    private string GetClientIpAddress()
    {
        // Check for forwarded headers first (for reverse proxy setups)
        var forwardedFor = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrEmpty(forwardedFor))
        {
            return forwardedFor.Split(',')[0].Trim();
        }

        return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private Guid GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value
            ?? throw new UnauthorizedAccessException("User ID not found in token");

        return Guid.Parse(userIdClaim);
    }

    private string? GetCurrentSessionId() => User.FindFirst("session_id")?.Value;

    #endregion
}
