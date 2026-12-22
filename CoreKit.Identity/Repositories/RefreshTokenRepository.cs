using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Repositories;

public sealed class RefreshTokenRepository : IRefreshTokenRepository
{
    private readonly IdentityDbContext _db;

    public RefreshTokenRepository(IdentityDbContext db) => _db = db;

    public Task<RefreshToken?> FindByHashWithUserAsync(string tokenHash, CancellationToken ct = default)
        => _db.RefreshTokens
            .AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public Task<GuardedIssuanceResult> TryIssueGuardedAsync(
        Guid userId,
        int expectedSecurityVersion,
        bool requireUnlocked,
        DateTime now,
        RefreshToken token,
        CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            try
            {
                var guarded = await _db.Users
                    .Where(u => u.Id == userId
                        && u.IsActive
                        && u.SecurityVersion == expectedSecurityVersion
                        && (!requireUnlocked || u.LockoutEnd == null || u.LockoutEnd <= now))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion),
                        innerCt);

                if (guarded == 0)
                {
                    await transaction.RollbackAsync(innerCt);
                    return GuardedIssuanceResult.UserUnavailable;
                }

                _db.RefreshTokens.Add(token);
                await _db.SaveChangesAsync(innerCt);

                await transaction.CommitAsync(innerCt);
                return GuardedIssuanceResult.Issued;
            }
            catch (DbUpdateException)
            {
                // The insert violated a database constraint (for example the unique token hash).
                // Roll back and leave the context clean: the rejected token must not linger in the
                // change tracker and be retried by a later SaveChanges.
                await transaction.RollbackAsync(CancellationToken.None);
                _db.Entry(token).State = EntityState.Detached;
                return GuardedIssuanceResult.InsertFailed;
            }
        }, ct);

    public async Task<bool> TryRevokeAsync(Guid tokenId, string reason, DateTime now, CancellationToken ct = default)
    {
        var changed = await _db.RefreshTokens
            .Where(t => t.Id == tokenId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, (DateTime?)now)
                .SetProperty(t => t.RevokedReason, reason), ct);

        return changed > 0;
    }

    public async Task RevokeByHashAsync(string tokenHash, string reason, DateTime now, CancellationToken ct = default)
    {
        await _db.RefreshTokens
            .Where(t => t.TokenHash == tokenHash && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, (DateTime?)now)
                .SetProperty(t => t.RevokedReason, reason), ct);
    }

    // B-1 (auth audit 2026-12-22): every bulk revocation takes the
    // user-row lock first, in one transaction — the same no-op guard
    // update rotation (TryRotateAsync) and guarded issuance use.
    // Without it, a revocation UPDATE that starts while a refresh is
    // rotating blocks on the old token row, then runs under READ
    // COMMITTED with a snapshot that excludes the successor the
    // refresh just inserted: the family survives logout / MFA
    // enrollment revocation. Locking the user row serializes the
    // revocation after any in-flight rotation commits, so the
    // successor row is visible to the revocation statement.
    private Task LockUserRowAsync(Guid userId, CancellationToken ct)
        => _db.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion), ct);

    public Task<int> RevokeAllForUserAsync(Guid userId, string reason, DateTime now, CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            await LockUserRowAsync(userId, innerCt);
            var revoked = await _db.RefreshTokens
                .Where(t => t.UserId == userId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.RevokedAt, (DateTime?)now)
                    .SetProperty(t => t.RevokedReason, reason), innerCt);
            await transaction.CommitAsync(innerCt);
            return revoked;
        }, ct);

    public Task<int> RevokeAllForUserByPurposeAsync(Guid userId, string purpose, string reason, DateTime now, CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            await LockUserRowAsync(userId, innerCt);
            var revoked = await _db.RefreshTokens
                .Where(t => t.UserId == userId && t.Purpose == purpose && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.RevokedAt, (DateTime?)now)
                    .SetProperty(t => t.RevokedReason, reason), innerCt);
            await transaction.CommitAsync(innerCt);
            return revoked;
        }, ct);

    public async Task<bool> HasActiveTokenInFamilyAsync(Guid familyId, DateTime now, CancellationToken ct = default)
        => await _db.RefreshTokens
            .AnyAsync(t => t.FamilyId == familyId && t.RevokedAt == null && t.ExpiresAt > now, ct);

    public Task<int> RevokeAllInFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            // B-1: resolve the family's owner (immutable for a family),
            // lock that user row, then revoke — see LockUserRowAsync.
            // An unknown family revokes nothing and is not an error.
            var ownerId = await _db.RefreshTokens
                .Where(t => t.FamilyId == familyId)
                .Select(t => (Guid?)t.UserId)
                .FirstOrDefaultAsync(innerCt);
            if (ownerId is not { } userId)
            {
                await transaction.CommitAsync(innerCt);
                return 0;
            }

            await LockUserRowAsync(userId, innerCt);
            var revoked = await _db.RefreshTokens
                .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.RevokedAt, (DateTime?)now)
                    .SetProperty(t => t.RevokedReason, reason), innerCt);
            await transaction.CommitAsync(innerCt);
            return revoked;
        }, ct);

    public Task<RotationResult> TryRotateAsync(
        Guid userId,
        Guid oldTokenId,
        Guid familyId,
        int expectedSecurityVersion,
        DateTime now,
        string reason,
        TimeSpan reuseGrace,
        RefreshToken newToken,
        CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            try
            {
                // Guard: re-check user state under row lock
                var guarded = await _db.Users
                    .Where(u => u.Id == userId
                        && u.IsActive
                        && u.SecurityVersion == expectedSecurityVersion)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion),
                        innerCt);

                if (guarded == 0)
                {
                    await transaction.RollbackAsync(innerCt);
                    return RotationResult.UserUnavailable;
                }

                // Revoke old token. If it was already revoked, this is replay.
                var oldTokenRevoked = await _db.RefreshTokens
                    .Where(t => t.Id == oldTokenId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.RevokedAt, (DateTime?)now)
                        .SetProperty(t => t.RevokedReason, reason), innerCt);

                if (oldTokenRevoked == 0)
                {
                    // Someone else already revoked it. If that was a rotation a moment ago it is a benign race
                    // (double submit, two tabs): refuse this call but leave the session alone.
                    var previous = await _db.RefreshTokens
                        .AsNoTracking()
                        .Where(t => t.Id == oldTokenId)
                        .Select(t => new { t.RevokedAt, t.RevokedReason })
                        .FirstOrDefaultAsync(innerCt);

                    var grace = reuseGrace > TimeSpan.Zero ? reuseGrace : TimeSpan.Zero;

                    // REV-A-03: 409 (concurrent rotation) only while the
                    // family is actually alive — an active successor the
                    // loser can retry with. If the family has no active
                    // token (logout/revocation/expiry already ended it),
                    // this presentation is invalid/replay, not a retryable
                    // race. Future revokedAt (clock skew between writers)
                    // is clamped: small skew counts as "just now", skew
                    // beyond the grace window is not a benign race.
                    var elapsed = previous is { RevokedAt: { } revokedAtValue }
                        ? now - revokedAtValue
                        : TimeSpan.MaxValue;
                    if (grace > TimeSpan.Zero
                        && previous is { RevokedAt: not null }
                        && previous.RevokedReason == RefreshTokenRevokedReasons.Rotated
                        && elapsed <= grace
                        && elapsed >= -grace
                        && await _db.RefreshTokens.AnyAsync(
                            t => t.FamilyId == familyId && t.RevokedAt == null && t.ExpiresAt > now,
                            innerCt))
                    {
                        await transaction.RollbackAsync(innerCt);
                        return RotationResult.ConcurrentRotation;
                    }

                    // Beyond the grace window (or no rotation reason on record) this is theft: revoke the family.
                    await _db.RefreshTokens
                        .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.RevokedAt, (DateTime?)now)
                            .SetProperty(t => t.RevokedReason, RefreshTokenRevokedReasons.ReplayDetected), innerCt);
                    await transaction.CommitAsync(innerCt);
                    return RotationResult.ReplayDetected;
                }

                _db.RefreshTokens.Add(newToken);
                await _db.SaveChangesAsync(innerCt);

                await transaction.CommitAsync(innerCt);
                return RotationResult.Rotated;
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _db.Entry(newToken).State = EntityState.Detached;
                return RotationResult.InsertFailed;
            }
        }, ct);
}