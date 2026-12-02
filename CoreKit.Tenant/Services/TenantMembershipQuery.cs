using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Persistence;

namespace CoreKit.Tenant.Services;

public sealed class TenantMembershipQuery : ITenantMembershipQuery
{
    private readonly ITenantMemberRepository _members;
    public TenantMembershipQuery(ITenantMemberRepository members) => _members = members;

    public async Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(
        Guid userId, CancellationToken ct = default)
    {
        var rows = await _members.ListForUserIncludingRemovedAsync(userId, ct);
        return rows.Select(m => new TenantMemberSummary(
            m.TenantId, m.UserId, m.IsOwner, m.RemovedAt == null, m.MembershipGeneration)).ToList();
    }

    public async Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return Array.Empty<TenantMemberSummary>();

        var rows = await _members.ListAsync(tenantId, ct);
        return rows.Select(m => new TenantMemberSummary(
            m.TenantId, m.UserId, m.IsOwner, m.RemovedAt == null, m.MembershipGeneration)).ToList();
    }

    public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default)
        => _members.CountOwnersAsync(tenantId, ct);

    public Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default)
        => _members.FindPreferredTenantIdAsync(userId, ct);

    public Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default)
        => userId == Guid.Empty
            ? Task.FromResult(false)
            : _members.IsSoleOwnerOfAnyActiveTenantAsync(userId, ct);
}
