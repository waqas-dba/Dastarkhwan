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

    public TenantMembershipReader(
        ITenantMemberRepository members,
        ITenantRepository tenants,
        IMemoryCache cache,
        IOptions<TenantOptions> options)
    {
        _members = members;
        _tenants = tenants;
        _cache = cache;
        _ttl = TimeSpan.FromSeconds(Math.Max(options.Value.MembershipCacheSeconds, 0));
    }

    public async Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || userId == Guid.Empty)
            return null;

        var key = MakeKey(tenantId, userId);

        if (_ttl > TimeSpan.Zero && _cache.TryGetValue(key, out TenantMemberInfo? cached))
            return cached;

        var info = await FindFreshAsync(tenantId, userId, ct);
        if (info is not null && _ttl > TimeSpan.Zero)
            _cache.Set(key, info, _ttl);
        return info;
    }

    public Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindCoreAsync(tenantId, userId, allowSuspendedTenant: false, ct);

    /// <summary>Notifications-only leg (see the contract): a Suspended
    /// tenant's current member answers; Pending/Archived tenants and
    /// deactivated members still answer null. Never an authorization
    /// input for operational routes.</summary>
    public Task<TenantMemberInfo?> FindAllowingSuspendedTenantAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindCoreAsync(tenantId, userId, allowSuspendedTenant: true, ct);

    private async Task<TenantMemberInfo?> FindCoreAsync(
        Guid tenantId, Guid userId, bool allowSuspendedTenant, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || userId == Guid.Empty)
            return null;

        // Authorization must be based on current membership and an active tenant. Platform
        // administrators are never implicit tenant members.
        var member = await _members.FindAsync(tenantId, userId, ct);
        // D-154: suspended (deactivated) members are non-members for
        // authorization and tenant resolution.
        if (member is null || member.SuspendedAt is not null)
            return null;

        var tenant = await _tenants.FindByIdAsync(tenantId, ct);
        if (tenant is null
            || (tenant.Status != TenantStatus.Active
                && !(allowSuspendedTenant && tenant.Status == TenantStatus.Suspended)))
            return null;

        return new TenantMemberInfo(member.IsOwner, member.MembershipGeneration);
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

    public Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAsync(
        Guid tenantId, CancellationToken ct = default)
        => ListMembersCoreAsync(tenantId, allowSuspendedTenant: false, ct);

    /// <summary>Notifications-only list leg, same rules as
    /// FindAllowingSuspendedTenantAsync.</summary>
    public Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAllowingSuspendedTenantAsync(
        Guid tenantId, CancellationToken ct = default)
        => ListMembersCoreAsync(tenantId, allowSuspendedTenant: true, ct);

    private async Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersCoreAsync(
        Guid tenantId, bool allowSuspendedTenant, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            return Array.Empty<(Guid, bool)>();
        var tenant = await _tenants.FindByIdAsync(tenantId, ct);
        if (tenant is null
            || (tenant.Status != TenantStatus.Active
                && !(allowSuspendedTenant && tenant.Status == TenantStatus.Suspended)))
            return Array.Empty<(Guid, bool)>();
        var members = await _members.ListAsync(tenantId, ct);
        return members.Where(m => m.SuspendedAt is null)
            .Select(m => (m.UserId, m.IsOwner)).ToList();
    }

    public async Task<IReadOnlyList<EmployeeMemberInfo>> ListEmployeeMembersAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return Array.Empty<EmployeeMemberInfo>();
        var tenant = await _tenants.FindByIdAsync(tenantId, ct);
        if (tenant is not { Status: TenantStatus.Active })
            return Array.Empty<EmployeeMemberInfo>();
        var members = await _members.ListAsync(tenantId, ct);
        return members.Select(m => new EmployeeMemberInfo(
            m.UserId, m.IsOwner, m.MembershipGeneration, m.SuspendedAt)).ToList();
    }

    private static string MakeKey(Guid tenantId, Guid userId)
        => $"{KeyPrefix}{tenantId:N}:{userId:N}";
}
