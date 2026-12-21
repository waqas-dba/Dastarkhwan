using CoreKit.Identity.Models;

namespace CoreKit.Identity.Interfaces;

/// <summary>Callback outcome kinds the endpoint turns into a
/// redirect (+ cookie where a session was issued). Identity data
/// never rides in the redirect URL — only the plain outcome code.</summary>
public enum GoogleCallbackOutcome
{
    /// <summary>Session issued; redirect to ReturnTo (or /app).</summary>
    SignedIn,
    /// <summary>New identity; completion cookie set, redirect to the
    /// mobile-completion page.</summary>
    NeedsMobile,
    /// <summary>Email matches an existing account; no auto-link.
    /// Redirect to /login with plain guidance.</summary>
    ExistingAccount,
    /// <summary>Link completed; sessions revoked, sign in again.</summary>
    Linked,
    /// <summary>Link refused (conflict or account state).</summary>
    LinkConflict,
    /// <summary>User cancelled at Google.</summary>
    Cancelled,
    /// <summary>Any other refusal (state/nonce/exchange/gates).</summary>
    Failed,
    /// <summary>Google sign-in disabled/flag off: answer 404.</summary>
    NotAvailable,
}

public sealed record GoogleCallbackResult(
    GoogleCallbackOutcome Outcome,
    string? Intent = null,
    string? ReturnTo = null,
    LoginResponse? Session = null,
    string? CompletionToken = null);

/// <summary>
/// Google sign-in for business accounts (owner-approved
/// 2026-12-21). Every method re-checks config AND the born-dark
/// identity.google_sign_in flag server-side (unlink excepted:
/// removing a credential stays possible while the flag is off).
/// Sessions are issued only through the existing SessionIssuer,
/// tenant audience only.
/// </summary>
public interface IGoogleSignInService
{
    /// <summary>Config + flag gate (fail closed on any error).</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>Starts login/register: creates the pending state
    /// record bound to a fresh browser-correlation token (the
    /// endpoint sets it as an HttpOnly SameSite=Lax cookie) and
    /// returns the Google authorization URL, or null when
    /// unavailable / intent invalid.</summary>
    Task<GoogleStartResult?> StartAsync(
        string? intent, bool rememberMe, string? returnTo, CancellationToken ct = default);

    /// <summary>Rebuilds the Google URL for a password-proved
    /// link pending record (GET start?intent=link). Never
    /// bearer-only: the caller must present the correlation
    /// cookie set by POST /link AND the same signed-in tenant
    /// session (refresh cookie) that proved the password.</summary>
    Task<string?> ResumeLinkAsync(
        string? correlationToken, string? refreshToken, CancellationToken ct = default);

    /// <summary>Callback: the state must arrive in the same
    /// browser that started the flow (correlation cookie hash
    /// bound into the pending record); a link callback must
    /// additionally arrive under the same signed-in session.</summary>
    Task<GoogleCallbackResult> CallbackAsync(
        string? code, string? state, string? error,
        string? correlationToken, string? refreshToken,
        CancellationToken ct = default);

    Task<IdentityResult<GooglePendingDto>> GetPendingAsync(
        string? completionToken, CancellationToken ct = default);

    /// <summary>Completes signup with the mobile number. On success
    /// the response may carry a session (endpoint sets the refresh
    /// cookie from <see cref="GoogleCompleteOutcome.Session"/>).</summary>
    Task<IdentityResult<GoogleCompleteOutcome>> CompleteAsync(
        string? completionToken, GoogleCompleteRequest request, CancellationToken ct = default);

    /// <summary>Authenticated + password-proved link start. The
    /// outcome carries the correlation token server-internally
    /// (endpoint sets the HttpOnly cookie); the client payload
    /// holds only the same-origin start path.</summary>
    Task<IdentityResult<GoogleLinkStartOutcome>> StartLinkAsync(
        GoogleLinkRequest request, CancellationToken ct = default);

    Task<Common.IdentityResult> UnlinkAsync(
        GoogleUnlinkRequest request, CancellationToken ct = default);

    Task<IdentityResult<GoogleStatusDto>> GetStatusAsync(CancellationToken ct = default);
}

/// <summary>Completion result: the client payload plus the
/// server-internal session (refresh token cookie-only, as login).</summary>
public sealed record GoogleCompleteOutcome(
    GoogleCompleteResponse Response, LoginResponse? Session);

/// <summary>Auth start result: the Google authorization URL to
/// redirect to, plus the browser-correlation token the endpoint
/// sets as an HttpOnly SameSite=Lax cookie (hash bound into the
/// pending record; the callback verifies it).</summary>
public sealed record GoogleStartResult(string AuthorizationUrl, string CorrelationToken);

/// <summary>Link start outcome: the client payload plus the
/// server-internal correlation token (cookie-only, never in the
/// response body or any URL).</summary>
public sealed record GoogleLinkStartOutcome(
    GoogleLinkStartResponse Response, string CorrelationToken);
