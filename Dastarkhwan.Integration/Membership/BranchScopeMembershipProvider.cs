using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// D-153 branch membership: the assignment itself is the branch membership
/// (no new staff table). A user is a branch-scope member when the branch
/// exists and they are a current member of the branch's tenant (fresh read,
/// tenant membership generation carried so remove/re-add revokes stale
/// branch assignments exactly like tenant ones). Branch status does NOT
/// gate membership — Closed/Suspended gating lives in the guard/checker so
/// tenant managers can still clean up assignments on a closed branch.
/// </summary>
public sealed class BranchScopeMembershipProvider : IScopeMembershipProvider
{
    private readonly IBranchResolver? _branches;
    private readonly ITenantMembershipReader _members;

    // IBranchResolver is an optional port (the BranchAccessGuard validator
    // precedent): partial compositions without Store (e.g. Tenant-only test
    // hosts) must still activate every IScopeMembershipProvider, and branch
    // membership then fails closed (null) instead of breaking tenant access.
    public BranchScopeMembershipProvider(ITenantMembershipReader members, IBranchResolver? branches = null)
    {
        _branches = branches;
        _members = members;
    }

    public string ScopeType => AccessScope.BranchType;

    public async Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
    {
        if (_branches is null)
            return null;
        var branch = await _branches.GetBranchByIdAsync(scopeId, ct);
        if (branch is null)
            return null;
        var member = await _members.FindFreshAsync(branch.TenantId, userId, ct);
        return member is null ? null : new AccessMember(false, member.MembershipGeneration);
    }

    public Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(Guid userId, CancellationToken ct = default)
        // Branch scopes for a user come from Access assignments
        // (IAccessService.GetBranchAccessAsync), not from membership rows.
        => Task.FromResult<IReadOnlyList<AccessScope>>(Array.Empty<AccessScope>());
}

/// <summary>D-153: proves a branch belongs to the resolved tenant over
/// Store's public resolver; foreign ≡ missing.</summary>
public sealed class BranchScopeValidator : IBranchScopeValidator
{
    private readonly IBranchResolver? _branches;

    // Optional port, fail closed when Store is not composed (see provider).
    public BranchScopeValidator(IBranchResolver? branches = null) => _branches = branches;

    public async Task<BranchScopeInfo?> ValidateAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        if (_branches is null)
            return null;
        var branch = await _branches.GetBranchAsync(tenantId, branchId, ct);
        return branch is null
            ? null
            : new BranchScopeInfo(branch.BranchId, branch.TenantId, branch.Status.ToString());
    }
}
