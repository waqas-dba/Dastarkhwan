using CoreKit.Identity.Repositories;

namespace CoreKit.Identity.Services;

public static class RefreshTokenRevocation
{
    /// <summary>
    /// Ends every session of a user. Used after a password change, a deactivation
    /// and when a stolen token is detected.
    ///
    /// B-1 (auth audit 2026-12-22): takes the user-row lock first, in
    /// one transaction (joining the caller's ambient transaction when
    /// present — every current caller already updated the user row in
    /// the same transaction, so the lock is already held and this is
    /// the invariant kept in one place). Without the lock, a refresh
    /// rotating concurrently could insert a successor after this
    /// revocation's snapshot and the family would survive.
    /// </summary>
    public static Task<int> RevokeAllForUserAsync(IdentityDbContext db, Guid userId, string reason, DateTime now, CancellationToken ct)
        => IdentityDbExecution.RunInTransactionAsync(db, async (transaction, innerCt) =>
        {
            await db.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion), innerCt);
            var revoked = await db.RefreshTokens
                .Where(t => t.UserId == userId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.RevokedAt, (DateTime?)now)
                    .SetProperty(t => t.RevokedReason, reason), innerCt);
            await transaction.CommitAsync(innerCt);
            return revoked;
        }, ct);
}
