using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// D-154 Integration implementation of Access's narrow seat-limit port:
/// branch → tenant via the DbContext-only branch-scope reader (never
/// IBranchResolver — DI-cycle lesson), tenant → entitlement via Store's
/// employee-limit reader (StoreEntitlementGate: cache + generation
/// freshness, fail-closed mapping). Any unknown/unwired leg answers
/// BranchEmployeeLimit.None; never throws for those.
/// </summary>
public sealed class BranchEmployeeLimitPort : IBranchEmployeeLimitPort
{
    private readonly IStoreBranchScopeReader? _branches;
    private readonly IStoreEmployeeLimitReader? _limits;

    public BranchEmployeeLimitPort(
        IStoreBranchScopeReader? branches = null,
        IStoreEmployeeLimitReader? limits = null)
    {
        _branches = branches;
        _limits = limits;
    }

    public async Task<BranchEmployeeLimit> ResolveAsync(
        Guid branchId, CancellationToken ct = default)
    {
        if (_branches is null || _limits is null || branchId == Guid.Empty)
            return BranchEmployeeLimit.None;
        try
        {
            var branch = await _branches.GetBranchScopeAsync(branchId, ct);
            if (branch is null)
                return BranchEmployeeLimit.None;
            var limit = await _limits.GetEmployeeLimitAsync(branch.TenantId, ct);
            return new BranchEmployeeLimit(limit.IsConfigured, limit.IsUnlimited, limit.Limit);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return BranchEmployeeLimit.None;
        }
    }
}
