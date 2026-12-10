using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Models;


public sealed class LoginRequest
{
    /// <summary>
    /// The login identifier: the account's email address, or — since D-044 —
    /// its Pakistani mobile number in any accepted spelling (03…, 923…, +923…).
    /// The property keeps its original name for API compatibility.
    /// </summary>
    public string Email { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
    public string? CaptchaToken { get; set; }
}

public sealed class RefreshTokenRequest
{
    public string RefreshToken { get; set; } = string.Empty;
}

public sealed class LoginResponse
{
    public string AccessToken { get; set; } = null!;

    public DateTime AccessTokenExpiresAt { get; set; }

    public string RefreshToken { get; set; } = null!;

    public DateTime RefreshTokenExpiresAt { get; set; }

    public UserDto User { get; set; } = null!;
}

public sealed class ForgotPasswordRequest
{
    public string Email { get; set; } = string.Empty;

    /// <summary>Optional sign-in surface to return to after the reset.
    /// Allow-listed server-side: only "platform" is honoured (staff sign-in);
    /// anything else is ignored — never an open redirect.</summary>
    public string? ReturnTo { get; set; }
}

public sealed class ResetPasswordRequest
{
    /// <summary>The token from the emailed link.</summary>
    public string Token { get; set; } = string.Empty;

    public string NewPassword { get; set; } = string.Empty;
}