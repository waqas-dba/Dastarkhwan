using CoreKit.Identity.Entities;

namespace CoreKit.Identity.Interfaces;

public interface IRefreshTokenRepository
{
    /// <summary>Read-only, with the user, the user's roles and each role.</summary>
    Task<RefreshToken?> FindByHashWithUserAsync(string tokenHash, CancellationToken ct = default);

    /// <summary>
    /// The single permitted refresh-token insertion route. One transaction on the shared
    /// scoped IdentityDbContext: takes a row lock on the user, re-checks that the account is
    /// active and its SecurityVersion still equals the expected version (and, for login, that
    /// it is not currently locked out), and only then inserts the token. The row lock is held
    /// until the transaction commits, so a concurrent credential change or lockout cannot slip
    /// between the guard and the insertion. On refusal nothing is inserted; on insertion
    /// failure the transaction is rolled back and the context is left clean.
    /// </summary>
    Task<GuardedIssuanceResult> TryIssueGuardedAsync(
        Guid userId,
        int expectedSecurityVersion,
        bool requireUnlocked,
        DateTime now,
        RefreshToken token,
        CancellationToken ct = default);

    /// <summary>
    /// Atomic. Of two requests using the same token at the same moment, only one gets true.
    /// </summary>
    Task<bool> TryRevokeAsync(Guid tokenId, string reason, DateTime now, CancellationToken ct = default);

    /// <summary>Revoking an unknown or already revoked token is not an error.</summary>
    Task RevokeByHashAsync(string tokenHash, string reason, DateTime now, CancellationToken ct = default);

    /// <summary>Ends every session of a user. Takes the user-row lock
    /// first in one transaction (B-1) so a successor minted by an
    /// in-flight rotation is revoked too, never missed.</summary>
    Task<int> RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default);

    /// <summary>Ends every session of a user on ONE surface (purpose),
    /// leaving the other surface's families untouched
    /// (AUTH-PL-10: MFA enrollment revokes platform families only).
    /// User-row lock first, one transaction (B-1).</summary>
    Task<int> RevokeAllForUserByPurposeAsync(Guid userId, string purpose, string reason, DateTime now, CancellationToken ct = default);

    /// <summary>Returns true if any token in the family is unrevoked and not expired.</summary>
    Task<bool> HasActiveTokenInFamilyAsync(Guid familyId, DateTime now, CancellationToken ct = default);

    /// <summary>Revokes every unrevoked token in the family. Locks the
    /// family owner's user row first in one transaction (B-1) so a
    /// successor minted by an in-flight rotation cannot survive logout.</summary>
    Task<int> RevokeAllInFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default);

    /// <summary>
    /// Atomic refresh-token rotation: revokes the old token and issues the new one in a single transaction.
    /// The guard re-checks the user row (active, security version) while holding a row lock until commit.
    /// Returns the result of the rotation attempt.
    /// </summary>
    /// <param name="reuseGrace">
    /// How long after a rotation the previous token may be presented again without being treated as theft
    /// (two tabs, a retried request). Within the grace window a late caller gets
    /// <see cref="RotationResult.ConcurrentRotation"/> and the family stays alive; beyond it the family is
    /// revoked as <see cref="RotationResult.ReplayDetected"/>.
    /// </param>
    Task<RotationResult> TryRotateAsync(
        Guid userId,
        Guid oldTokenId,
        Guid familyId,
        int expectedSecurityVersion,
        DateTime now,
        string reason,
        TimeSpan reuseGrace,
        RefreshToken newToken,
        CancellationToken ct = default);
}

/// <summary>Outcome of a guarded refresh-token rotation.</summary>
public enum RotationResult
{
    /// <summary>The guard passed and the token was rotated (old revoked, new issued) and committed.</summary>
    Rotated,

    /// <summary>
    /// The user-row guard refused: the account is missing, inactive, its security version moved
    /// on (password change, reset, deactivation).
    /// </summary>
    UserUnavailable,

    /// <summary>The old token was already revoked (replay detected). No rotation performed.</summary>
    ReplayDetected,

    /// <summary>The token was rotated moments ago by a concurrent request. Reject this call, keep the family.</summary>
    ConcurrentRotation,

    /// <summary>The token insert failed; the transaction was rolled back and nothing was stored.</summary>
    InsertFailed
}

/// <summary>Outcome of a guarded refresh-token issuance.</summary>
public enum GuardedIssuanceResult
{
    /// <summary>The guard passed and the token was inserted and committed.</summary>
    Issued,

    /// <summary>
    /// The user-row guard refused: the account is missing, inactive, its security version moved
    /// on (password change, reset, deactivation), or — for login — it is currently locked out.
    /// </summary>
    UserUnavailable,

    /// <summary>The token insert failed; the transaction was rolled back and nothing was stored.</summary>
    InsertFailed
}