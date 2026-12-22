using CoreKit.Identity.Repositories;
using CoreKit.Identity.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Tests;

/// <summary>
/// B-1 (auth audit 2026-12-22), SQLite leg: bulk revocation revokes
/// the successor a rotation minted, on both the family (logout) and
/// purpose (MFA enrollment) surfaces, and an unknown family is a
/// no-op. The true race — revocation starting while a rotation is
/// in flight — needs PostgreSQL row locking and lives in
/// PostgresLoginTransitionTests
/// (Revocation_RacingInFlightRotation_RevokesSuccessor_OnPostgres);
/// SQLite serializes writers database-wide and cannot reproduce the
/// READ COMMITTED snapshot miss.
/// </summary>
public sealed class RefreshRevocationTests : IDisposable
{
    private readonly TestEnv _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task RevokeAllInFamily_RevokesRotatedSuccessor_UnknownFamilyIsNoOp()
    {
        var familyId = Guid.NewGuid();
        var now = _env.Time.GetUtcNow().UtcDateTime;
        using (var seed = _env.NewContext())
        {
            seed.RefreshTokens.AddRange(
                Token(familyId, "old", now, revoked: true),
                Token(familyId, "successor", now, revoked: false));
            await seed.SaveChangesAsync();
        }

        using var db = _env.NewContext();
        var repo = new RefreshTokenRepository(db);
        Assert.Equal(1, await repo.RevokeAllInFamilyAsync(
            familyId, RefreshTokenRevokedReasons.Logout, now));
        Assert.Equal(0, await repo.RevokeAllInFamilyAsync(
            Guid.NewGuid(), RefreshTokenRevokedReasons.Logout, now));

        using var read = _env.NewContext();
        var tokens = await read.RefreshTokens.AsNoTracking()
            .Where(t => t.FamilyId == familyId).ToListAsync();
        Assert.All(tokens, t => Assert.NotNull(t.RevokedAt));
        Assert.Contains(tokens, t =>
            t.RevokedReason == RefreshTokenRevokedReasons.Logout);
    }

    [Fact]
    public async Task RevokeAllForUserByPurpose_RevokesOnlyThatPurpose()
    {
        var now = _env.Time.GetUtcNow().UtcDateTime;
        var platformFamily = Guid.NewGuid();
        var tenantFamily = Guid.NewGuid();
        using (var seed = _env.NewContext())
        {
            seed.RefreshTokens.AddRange(
                Token(platformFamily, "platform-old", now, revoked: true,
                    purpose: RefreshTokenPurposes.Platform),
                Token(platformFamily, "platform-successor", now, revoked: false,
                    purpose: RefreshTokenPurposes.Platform),
                Token(tenantFamily, "tenant-live", now, revoked: false,
                    purpose: RefreshTokenPurposes.Tenant));
            await seed.SaveChangesAsync();
        }

        using var db = _env.NewContext();
        var repo = new RefreshTokenRepository(db);
        Assert.Equal(1, await repo.RevokeAllForUserByPurposeAsync(
            _env.StaffUserId, RefreshTokenPurposes.Platform,
            RefreshTokenRevokedReasons.MfaEnrolled, now));

        using var read = _env.NewContext();
        var tokens = await read.RefreshTokens.AsNoTracking().ToListAsync();
        Assert.All(tokens.Where(t => t.FamilyId == platformFamily),
            t => Assert.NotNull(t.RevokedAt));
        Assert.Null(tokens.Single(t => t.FamilyId == tenantFamily).RevokedAt);
    }

    private RefreshToken Token(Guid familyId, string hash, DateTime now,
        bool revoked, string purpose = RefreshTokenPurposes.Tenant) => new()
    {
        Id = Guid.NewGuid(),
        UserId = _env.StaffUserId,
        TokenHash = "hash-" + hash,
        CreatedAt = now,
        FamilyStartedAt = now,
        ExpiresAt = now.AddDays(14),
        RevokedAt = revoked ? now : null,
        RevokedReason = revoked ? RefreshTokenRevokedReasons.Rotated : null,
        FamilyId = familyId,
        Purpose = purpose,
        Persistent = true
    };
}
