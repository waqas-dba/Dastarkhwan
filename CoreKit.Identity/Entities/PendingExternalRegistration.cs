namespace CoreKit.Identity.Entities;

/// <summary>
/// Short-lived, single-use server-side state for the Google
/// authorization-code flow (owner-approved 2026-12-21). One table,
/// three kinds:
///
/// - <c>auth</c>: created at /google/start, binds intent
///   (login/register), remember-me and the validated returnTo to
///   the state/nonce pair sent to Google. Consumed atomically at
///   the callback before the code exchange.
/// - <c>link</c>: created by the authenticated, password-proved
///   POST /google/link, binds the Google round trip to that user
///   id. The callback never trusts a client-supplied user id.
/// - <c>complete</c>: created at the callback for a brand-new
///   Google identity, holds sub/email/name until the mobile
///   completion step creates the account. Referenced by an
///   HttpOnly cookie; identity data never rides in a URL.
///
/// Only hashes are stored for state, nonce and the completion
/// token (house stored-token standard). The PKCE verifier is never
/// stored at all: it is derived server-side from the presented
/// state with a key derived from the JWT signing key, so a database
/// read yields nothing that can redeem an intercepted code.
/// Abandoned rows expire in minutes and are purged by the identity
/// token retention service; no half-accounts, no reserved emails.
/// </summary>
public sealed class PendingExternalRegistration
{
    public Guid Id { get; set; }

    /// <summary>One of <see cref="PendingExternalKinds"/>.</summary>
    public string Kind { get; set; } = null!;

    public string Provider { get; set; } = null!;

    /// <summary>login | register | link — the intent bound into state.</summary>
    public string Intent { get; set; } = null!;

    /// <summary>SHA-256 hash of the OAuth state value (auth/link kinds).</summary>
    public string? StateHash { get; set; }

    /// <summary>SHA-256 hash of the OIDC nonce (auth/link kinds).</summary>
    public string? NonceHash { get; set; }

    /// <summary>SHA-256 hash of the HttpOnly browser-correlation
    /// cookie value set when the flow started (auth/link kinds,
    /// security review P1-1). The callback must present the same
    /// browser's cookie; a captured state/code pair alone redeems
    /// nothing in another browser (login/link CSRF defence).</summary>
    public string? BrowserBindingHash { get; set; }

    /// <summary>Mobile-completion attempts spent (complete kind,
    /// security review P1-3): capped server-side so the generic
    /// conflict answer cannot be used as a registered-mobile
    /// enumeration oracle with unlimited retries.</summary>
    public int CompletionAttempts { get; set; }

    /// <summary>SHA-256 hash of the completion cookie token (complete kind).</summary>
    public string? TokenHash { get; set; }

    /// <summary>Provider subject, known only after the callback (complete kind).</summary>
    public string? ProviderSubject { get; set; }

    public string? Email { get; set; }

    public string? NormalizedEmail { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>Google's email_verified claim as validated.</summary>
    public bool EmailVerified { get; set; }

    /// <summary>Google's hd (Workspace domain) claim, when present.</summary>
    public string? HostedDomain { get; set; }

    /// <summary>The authenticated user a link flow belongs to (link kind).</summary>
    public Guid? LinkUserId { get; set; }

    /// <summary>Remember-me choice carried through state.</summary>
    public bool RememberMe { get; set; } = true;

    /// <summary>Validated local return path (allowlist), never a URL.</summary>
    public string? ReturnTo { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }
}

public static class PendingExternalKinds
{
    public const string Auth = "auth";
    public const string Link = "link";
    public const string Complete = "complete";
}
