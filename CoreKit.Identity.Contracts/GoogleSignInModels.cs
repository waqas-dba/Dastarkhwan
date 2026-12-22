namespace CoreKit.Identity.Models;

/// <summary>
/// Mobile completion for a brand-new Google identity
/// (POST /identity/auth/google/complete). The identity (sub, email,
/// name) comes from the server-side pending record behind the
/// HttpOnly completion cookie — the client supplies only the
/// mobile number Google cannot provide, and a display name when
/// Google gave none. Pakistani format + uniqueness rules are
/// identical to registration; no SMS OTP exists or is invented.
/// </summary>
public sealed class GoogleCompleteRequest
{
    public string Mobile { get; set; } = string.Empty;

    /// <summary>Optional when Google supplied a name; required
    /// (plain-words validation error) when it did not.</summary>
    public string? DisplayName { get; set; }
}

/// <summary>
/// What the completion page shows before asking for the mobile
/// (GET /identity/auth/google/pending, completion cookie).
/// EmailConfirmedByGoogle is the option-A trust verdict: true only
/// for a Google-verified @gmail.com address or a Workspace (hd)
/// account; otherwise Dastarkhwan's own confirmation email decides.
/// </summary>
public sealed record GooglePendingDto(
    string Email, string? DisplayName, bool EmailConfirmedByGoogle);

/// <summary>
/// Completion outcome. When EmailConfirmationRequired is true no
/// session was issued (RequireConfirmedEmail + Google email not
/// authoritative): AccessToken/User are null and the client shows
/// the check-your-email state. Otherwise this carries the same
/// session shape as password login and the dk_refresh cookie was
/// set on the response.
/// </summary>
public sealed class GoogleCompleteResponse
{
    /// <summary>"signed-in" or "check-email" (client contract).</summary>
    public string Outcome { get; set; } = "signed-in";

    public bool EmailConfirmationRequired { get; set; }

    /// <summary>Remember-me mode carried through state, echoed so
    /// the client adopts the session in the same mode.</summary>
    public bool RememberMe { get; set; } = true;

    public string? AccessToken { get; set; }

    public DateTime? AccessTokenExpiresAt { get; set; }

    public UserDto? User { get; set; }

    /// <summary>Validated local return path carried through state.</summary>
    public string? ReturnTo { get; set; }
}

/// <summary>
/// Start linking Google to the signed-in account
/// (POST /identity/auth/google/link). The existing password is
/// re-entered as proof of ownership — an email match alone never
/// links. The response carries only the same-origin start path
/// (no Google authorization URL, no state — security review P1-1:
/// a bearer link state must never ride a response or a URL); the
/// round trip is bound server-side to this user and to the
/// HttpOnly correlation cookie set on this response.
/// </summary>
public sealed class GoogleLinkRequest
{
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional local return path (allowlisted server-side).</summary>
    public string? ReturnTo { get; set; }
}

/// <summary>StartUrl is the same-origin start path the client
/// navigates to. It carries NO state: the start endpoint finds
/// the password-proved link record through the HttpOnly
/// browser-correlation cookie set by POST /link, verifies the
/// same signed-in session, and only then redirects to Google.</summary>
public sealed record GoogleLinkStartResponse(string StartUrl);

/// <summary>
/// Disconnect Google (DELETE /identity/auth/google/link).
/// Password re-entry required; refused when Google is the only
/// credential (no password set) so nobody locks themselves out.
/// </summary>
public sealed class GoogleUnlinkRequest
{
    public string Password { get; set; } = string.Empty;
}

/// <summary>
/// Account-settings Google row (GET /identity/auth/google/status).
/// Enabled is the server truth (config AND born-dark flag) ON the
/// central host; off that host the endpoint masks it false (C-1).
/// When false the client still shows Disconnect for a linked
/// account (removing a credential stays possible while Google
/// sign-in is off, on any host) but offers no Connect. Email is the
/// provider snapshot at link/last login, display only.
/// </summary>
public sealed record GoogleStatusDto(
    bool Enabled, bool Linked, string? Email, DateTime? LinkedAtUtc, bool HasPassword)
{
    /// <summary>Client-contract alias of Linked.</summary>
    public bool Connected => Linked;
}
