using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// BILL-03 composition-root implementation of Subscription's
/// ICommissionScopeDirectory port (BILL-02 §3.2): Subscription has no
/// Store.Contracts reference and must not gain one, so tenant existence
/// delegates to Tenant's ITenantIdLookup and branch↔tenant pairing to
/// Store's IStoreBranchScopeReader (branch by id, TenantId compared —
/// bool only, another tenant's identity never travels). A missing leg
/// throws, which CommissionRateService maps to fail-closed 503
/// subscription.commission_scope_unverifiable: an unverifiable scope
/// is never reported as merely unknown, and never written.
/// </summary>
public sealed class CommissionScopeDirectory
    : ICommissionScopeDirectory, ICommissionBranchDirectory
{
    private readonly ITenantIdLookup? _tenants;
    private readonly IStoreBranchScopeReader? _branches;
    private readonly IStoreBranchFactsReader? _branchFacts;

    public CommissionScopeDirectory(ITenantIdLookup? tenants = null,
        IStoreBranchScopeReader? branches = null,
        IStoreBranchFactsReader? branchFacts = null)
    {
        _tenants = tenants;
        _branches = branches;
        _branchFacts = branchFacts;
    }

    /// <summary>BILL-11 branch directory: the tenant's branch
    /// ids from Store's scope reader plus display names from
    /// the batch facts reader — id + name only, no other
    /// tenant data. A branch whose name no longer resolves
    /// (deleted mid-read, facts leg absent) lists with a null
    /// name; a missing scope reader throws so the service
    /// fails closed 503 instead of answering an empty list.</summary>
    public async Task<IReadOnlyList<CommissionBranchDto>> ListBranchesAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (_branches is null)
            throw new InvalidOperationException("Branch scope reader is not registered.");
        var ids = await _branches.ListBranchIdsAsync(tenantId, ct);
        if (ids.Count == 0) return Array.Empty<CommissionBranchDto>();
        var names = new Dictionary<Guid, string>();
        if (_branchFacts is not null)
        {
            var facts = await _branchFacts.GetBranchFactsAsync(
                tenantId, ids, ct);
            foreach (var fact in facts) names[fact.BranchId] = fact.Name;
        }
        return ids
            .Select(id => new CommissionBranchDto(
                id, names.GetValueOrDefault(id)))
            .ToList();
    }

    public Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default)
        => _tenants is null
            ? throw new InvalidOperationException("Tenant existence lookup is not registered.")
            : _tenants.ExistsAsync(tenantId, ct);

    public async Task<bool> BranchBelongsToTenantAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        if (_branches is null)
            throw new InvalidOperationException("Branch scope reader is not registered.");
        var scope = await _branches.GetBranchScopeAsync(branchId, ct);
        return scope is not null && scope.TenantId == tenantId;
    }
}
