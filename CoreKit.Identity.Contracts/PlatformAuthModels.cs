namespace CoreKit.Identity.Models;

public sealed record PlatformAuthRequest(string Email, string Password, string? Code = null, string? CaptchaToken = null);
public sealed record PlatformAuthResponse(string? AccessToken, DateTime? ExpiresAt, string? EnrollmentUri = null);

/// <summary>
/// MFA setup with an admin-issued enrollment token: the member's normal
/// platform credentials plus the raw single-use token they were given.
/// </summary>
public sealed record PlatformMfaSetupWithTokenRequest(PlatformAuthRequest Auth, string EnrollmentToken);
