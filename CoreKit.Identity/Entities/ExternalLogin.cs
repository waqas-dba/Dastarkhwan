namespace CoreKit.Identity.Entities;

/// <summary>
/// A linked external identity beside the password credential
/// (Google sign-in, owner-approved 2026-12-21). The account key is
/// (Provider, ProviderSubject) — Google's stable, never-reused
/// <c>sub</c> claim — NEVER the email, which is a mutable attribute
/// kept only as a display snapshot. One subject maps to exactly one
/// user and (MVP) one user holds at most one Google link; both are
/// database-enforced unique indexes, so races cannot double-link.
/// Global identity table (no TenantId), like Identity_Users; the
/// migration records the explicit RLS decision (system/platform-only
/// policy, D-033 pattern) because rows carry provider subjects and
/// email snapshots.
/// </summary>
public sealed class ExternalLogin
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>Provider key, e.g. "google". Lowercase, closed vocabulary.</summary>
    public string Provider { get; set; } = null!;

    /// <summary>The provider's stable subject id (Google <c>sub</c>, ≤255 ASCII).</summary>
    public string ProviderSubject { get; set; } = null!;

    /// <summary>Email the provider reported at link/last login. Display
    /// snapshot only — account email changes go through the verified
    /// change flow, never silently from the provider.</summary>
    public string? EmailAtLink { get; set; }

    public string? DisplayNameAtLink { get; set; }

    public DateTime LinkedAtUtc { get; set; }

    public DateTime? LastLoginAtUtc { get; set; }

    public User User { get; set; } = null!;
}

/// <summary>The closed provider vocabulary for external logins.</summary>
public static class ExternalLoginProviders
{
    public const string Google = "google";
}
