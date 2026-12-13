using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Serialization;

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

    /// <summary>
    /// Remember-me (T5, 2026-12-13): absent/null or true issues the
    /// persistent dk_refresh cookie (Expires/Max-Age set, survives a
    /// browser restart — the behaviour existing clients already have);
    /// false issues a session-only cookie (no Expires/Max-Age, discarded
    /// when the browser closes). The server-side refresh token, its
    /// sliding/absolute expiry and revocation are identical either way.
    /// </summary>
    public bool? RememberMe { get; set; }
}

/// <summary>
/// Public captcha configuration for the sign-in widget (B4), served by
/// GET /identity/auth/captcha-config. Everything here is public-safe:
/// the provider name and its public site key are what page markup
/// carries anyway; the secret key is never exposed. When captcha is
/// off, Enabled is false, Mode is "off" and Provider/SiteKey are null
/// (an unused configured key is not advertised). Mode is "always"
/// (render the widget up front) or "onSuspicious" (render it when a
/// login answers auth.captcha_required). The widget's token is sent
/// back as captchaToken on POST /identity/auth/login and
/// POST /platform/auth/login (and the platform MFA setup/confirm
/// calls, which authenticate the same way).
/// </summary>
public sealed record CaptchaConfigDto(bool Enabled, string Mode, string? Provider, string? SiteKey);

public sealed class RefreshTokenRequest
{
    public string RefreshToken { get; set; } = string.Empty;
}

public sealed class LoginResponse
{
    public string AccessToken { get; set; } = null!;

    public DateTime AccessTokenExpiresAt { get; set; }

    /// <summary>Audit A-01: the refresh token travels ONLY in the HttpOnly
    /// dk_refresh cookie, never in a JSON body any script can read. The
    /// property stays for server-internal issuance (cookie append, platform
    /// login revocation) and is excluded from serialization.</summary>
    [JsonIgnore]
    public string RefreshToken { get; set; } = null!;

    [JsonIgnore]
    public DateTime RefreshTokenExpiresAt { get; set; }

    /// <summary>Server-internal (T5): the refresh family's persistence
    /// mode, so the cookie layer re-issues the cookie in the family's
    /// mode on login and on every rotation. Never serialized.</summary>
    [JsonIgnore]
    public bool RefreshPersistent { get; set; } = true;

    public UserDto User { get; set; } = null!;
}

/// <summary>Self-service profile edit (D-146A): display name only. Email is
/// immutable after account creation (the UpdateUserRequest rule) and the
/// mobile is a login identifier with no verification flow to confirm a
/// change, so neither is self-service editable; an administrator can still
/// correct a mobile through platform user administration. An empty string
/// clears the display name.</summary>
public sealed class UpdateProfileRequest
{
    public string? DisplayName { get; set; }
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