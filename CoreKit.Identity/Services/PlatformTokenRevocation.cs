using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Services;

/// <summary>
/// Revocation list for platform access tokens. Revoked JTIs are held in
/// <see cref="IMemoryCache"/> for the remainder of the token's lifetime, so a
/// logged-out platform token cannot be used until it expires. All lookups are
/// O(1) and fail open only if the cache is unavailable — a missing entry means
/// "not revoked", never "revoked in doubt".
/// </summary>
public sealed class PlatformTokenRevocation
{
    private readonly IMemoryCache _cache;

    public PlatformTokenRevocation(IMemoryCache cache)
    {
        _cache = cache;
    }

    /// <summary>Revokes a platform access token identified by its JTI until <paramref name="expiresAt"/>.</summary>
    public void Revoke(string jti, DateTime expiresAt)
    {
        if (string.IsNullOrWhiteSpace(jti)) return;
        var ttl = expiresAt - DateTime.UtcNow;
        if (ttl <= TimeSpan.Zero) return;
        _cache.Set($"platform_token_revoked:{jti}", true, ttl);
    }

    /// <summary>Returns true when the token identified by <paramref name="jti"/> has been revoked.</summary>
    public bool IsRevoked(string jti)
    {
        if (string.IsNullOrWhiteSpace(jti)) return false;
        return _cache.TryGetValue($"platform_token_revoked:{jti}", out _);
    }
}
