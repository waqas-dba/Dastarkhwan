using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Bridges Tenant membership to Access's pluggable <see cref="IScopeMembershipProvider"/> contract,
/// keeping CoreKit.Access completely independent of CoreKit.Tenant.
/// </summary>
public sealed class TenantScopeMembershipProvider
    : IScopeMembershipProvider, ISuspendedScopeMembershipProvider
{
    private readonly ITenantMembershipReader _reader;

    public TenantScopeMembershipProvider(ITenantMembershipReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    public string ScopeType => AccessScope.TenantType;

    public async Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
    {
        var info = await _reader.FindFreshAsync(scopeId, userId, ct);
        return info is null ? null : new AccessMember(info.IsOwner, info.MembershipGeneration);
    }

    /// <summary>Notifications-only leg: a Suspended tenant's current
    /// member still resolves (billing/security alerts + device
    /// management). Ordinary membership above stays Active-only, so
    /// no operational route widens.</summary>
    public async Task<AccessMember?> FindAllowingSuspendedScopeAsync(
        Guid scopeId, Guid userId, CancellationToken ct = default)
    {
        var info = await _reader.FindAllowingSuspendedTenantAsync(scopeId, userId, ct);
        return info is null ? null : new AccessMember(info.IsOwner, info.MembershipGeneration);
    }

    public async Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await _reader.ListForUserIncludingRemovedAsync(userId, ct);
        return rows.Select(r => AccessScope.ForTenant(r.TenantId)).ToList();
    }
}
