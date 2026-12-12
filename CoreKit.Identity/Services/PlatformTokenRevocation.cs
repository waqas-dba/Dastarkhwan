using System.Security.Cryptography;
using System.Text;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Services;

/// <summary>
/// Revocation list for platform access tokens (audit A-07). Durable in
/// Identity_PlatformRevokedTokens (JTI stored hashed) so logout survives
/// restart and is shared across instances; the memory cache is only a
/// same-process fast path, never the record.
///
/// Review R3 (H-2): every read/write enters the RLS system scope through
/// <see cref="IIdentitySystemScope"/> — the check runs in JWT
/// OnTokenValidated before tenant/platform RLS context exists, and the
/// table's FORCE RLS policy would otherwise hide revocation rows
/// post-activation. The scope is optional (null when RLS is disabled).
/// </summary>
public sealed class PlatformTokenRevocation
{
    private readonly IMemoryCache _cache;
    private readonly IIdentitySystemScope? _systemScope;

    public PlatformTokenRevocation(IMemoryCache cache, IIdentitySystemScope? systemScope = null)
    {
        _cache = cache;
        _systemScope = systemScope;
    }

    private static string Hash(string jti)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jti))).ToLowerInvariant();

    public async Task RevokeAsync(IdentityDbContext db, string jti, DateTime expiresAtUtc,
        DateTime nowUtc, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jti) || expiresAtUtc <= nowUtc) return;
        using var systemScope = _systemScope?.EnterSystem();
        var hash = Hash(jti);
        // Opportunistic purge of expired rows keeps the table bounded by
        // the 10-minute platform token lifetime.
        await db.PlatformRevokedTokens.Where(x => x.ExpiresAtUtc <= nowUtc)
            .ExecuteDeleteAsync(ct);
        if (!await db.PlatformRevokedTokens.AnyAsync(x => x.JtiHash == hash, ct))
        {
            db.PlatformRevokedTokens.Add(new PlatformRevokedToken
            {
                Id = Guid.NewGuid(), JtiHash = hash,
                ExpiresAtUtc = expiresAtUtc, RevokedAtUtc = nowUtc
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); }
        }
        var ttl = expiresAtUtc - nowUtc;
        if (ttl > TimeSpan.Zero)
            _cache.Set($"platform_token_revoked:{jti}", true, ttl);
    }

    public async Task<bool> IsRevokedAsync(IdentityDbContext db, string jti,
        DateTime nowUtc, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jti)) return false;
        if (_cache.TryGetValue($"platform_token_revoked:{jti}", out _)) return true;
        using var systemScope = _systemScope?.EnterSystem();
        var hash = Hash(jti);
        return await db.PlatformRevokedTokens.AsNoTracking()
            .AnyAsync(x => x.JtiHash == hash && x.ExpiresAtUtc > nowUtc, ct);
    }

    /// <summary>Legacy synchronous fast-path check (cache only).</summary>
    public bool IsRevoked(string jti)
        => !string.IsNullOrWhiteSpace(jti)
           && _cache.TryGetValue($"platform_token_revoked:{jti}", out _);
}
