using System.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Services;

/// <summary>
/// Answers "who belongs to this tenant" for other modules through the shared kernel.
/// It applies no caller checks of its own: it is server-side code and is never exposed over HTTP.
/// Results are cached for a short time (Tenant:MembershipCacheSeconds) and invalidated when
/// membership changes through <see cref="ITenantMembershipCache"/>.
/// </summary>
public sealed class TenantMembershipReader : ITenantMembershipReader, ITenantMembershipCache
{
    private const string KeyPrefix = "corekit.tenant:membership:";

    private readonly ITenantMemberRepository _members;
    private readonly ITenantRepository _tenants;
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _ttl;
    private readonly IPlatformAdminMembershipResolver? _platformResolver;

    public TenantMembershipReader(
        ITenantMemberRepository members,
        ITenantRepository tenants,
        IMemoryCache cache,
        IOptions<TenantOptions> options,
        IEnumerable<IPlatformAdminMembershipResolver> platformResolvers)
    {
        _members = members;
        _tenants = tenants;
        _cache = cache;
        _ttl = TimeSpan.FromSeconds(Math.Max(options.Value.MembershipCacheSeconds, 0));
        _platformResolver = platformResolvers.FirstOrDefault();
    }

    public async Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || userId == Guid.Empty)
            return null;

        var key = MakeKey(tenantId, userId);

        if (_ttl > TimeSpan.Zero && _cache.TryGetValue(key, out TenantMemberInfo? cached))
            return cached;

        // 1. Check explicit DB membership
        var member = await _members.FindAsync(tenantId, userId, ct);
        if (member is not null)
        {
            var info = new TenantMemberInfo(member.IsOwner, member.MembershipGeneration);
            if (_ttl > TimeSpan.Zero)
                _cache.Set(key, info, _ttl);
            return info;
        }

        // 2. FALLBACK: Implicitly grant membership to platform administrators.
        // This keeps the TenantResolutionMiddleware strict while giving platform
        // admins access to any tenant through the data resolution layer.
        if (_platformResolver is not null && await _platformResolver.IsPlatformAdminAsync(userId, ct))
        {
            var info = new TenantMemberInfo(IsOwner: false, MembershipGeneration: 1);
            if (_ttl > TimeSpan.Zero)
                _cache.Set(key, info, _ttl);
            return info;
        }

        return null;
    }

    public void Invalidate(Guid tenantId, Guid userId)
    {
        _cache.Remove(MakeKey(tenantId, userId));
    }

    public async Task<long> GetLastEventSequenceAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return 0;

        var tenant = await _tenants.FindByIdAsync(tenantId, ct);
        return tenant?.LastEventSequence ?? 0;
    }

    public async Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>> ListForUserIncludingRemovedAsync(
        Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return Array.Empty<(Guid, bool, long)>();

        var members = await _members.ListForUserIncludingRemovedAsync(userId, ct);
        return members
            .Select(m => (m.TenantId, m.IsOwner, m.MembershipGeneration))
            .ToList();
    }

    private static string MakeKey(Guid tenantId, Guid userId)
        => $"{KeyPrefix}{tenantId:N}:{userId:N}";
}