namespace CoreKit.Identity.Models;

public sealed record PlatformAuthRequest(string Email, string Password, string? Code = null, string? CaptchaToken = null);
public sealed record PlatformAuthResponse(string? AccessToken, DateTime? ExpiresAt, string? EnrollmentUri = null);
