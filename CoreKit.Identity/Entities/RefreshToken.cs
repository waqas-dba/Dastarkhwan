using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Entities;

/// <summary>
/// Which sign-in surface a refresh-token family belongs to (T5
/// remember-me, 2026-12-13). Tenant and platform sessions share the
/// table and the rotation machinery but never cross: each refresh /
/// logout surface refuses the other purpose's tokens, so a tenant
/// cookie can never mint a platform access token and vice versa.
/// </summary>
public static class RefreshTokenPurposes
{
    public const string Tenant = "tenant";
    public const string Platform = "platform";
}

public sealed class RefreshToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>Hash of the token. The raw token is never stored.</summary>
    public string TokenHash { get; set; } = null!;

    public DateTime ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Family identifier. All tokens in a rotation chain share the same family ID.
    /// Rotating a token revokes the old one (RevokedAt set) and creates a new one with the same FamilyId.
    /// Reuse of a revoked token from a family revokes the entire family.</summary>
    public Guid FamilyId { get; set; }

    /// <summary>Reason for revocation. Null while the token is active.</summary>
    public string? RevokedReason { get; set; }

    /// <summary>When the session (family) began. Null on rows created before this column existed.</summary>
    public DateTime? FamilyStartedAt { get; set; }

    /// <summary>Sign-in surface this family belongs to
    /// (<see cref="RefreshTokenPurposes"/>). Rows created before T5 are
    /// tenant families — the migration defaults them to "tenant".
    /// Carried unchanged through rotation.</summary>
    public string Purpose { get; set; } = RefreshTokenPurposes.Tenant;

    /// <summary>Remember-me mode of the family (T5): true re-issues the
    /// refresh cookie with Expires/Max-Age (survives a browser restart);
    /// false re-issues it as a session-only cookie. Rows created before
    /// T5 are persistent — the migration defaults them to true. Carried
    /// unchanged through rotation; server-side expiry/revocation are
    /// identical in both modes.</summary>
    public bool Persistent { get; set; } = true;

    public User User { get; set; } = null!;

    /// <summary>True while the token has neither been revoked nor expired.</summary>
    public bool IsActive(DateTime utcNow) => RevokedAt is null && ExpiresAt > utcNow;
}
