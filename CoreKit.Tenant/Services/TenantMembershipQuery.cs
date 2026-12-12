using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Persistence;

namespace CoreKit.Tenant.Services;

public sealed class TenantMembershipQuery : ITenantMembershipQuery
{
    private readonly ITenantMemberRepository _members;
    private readonly IRlsSystemScope? _rls;

    public TenantMembershipQuery(ITenantMemberRepository members, IRlsSystemScope? rls = null)
    {
        _members = members;
        // Optional, the IRlsSystemScope pattern: null (and a no-op) while RLS
        // is disabled, so the query constructs and runs identically.
        _rls = rls;
    }

    public async Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(
        Guid userId, CancellationToken ct = default)
    {
        // By-user, pre-tenant-scope read (RLS plan §5): it runs before any
        // tenant GUC can exist (onboarding status, account-deletion guard),
        // so it takes the system branch — under the tenant_isolation policy
        // the caller's own rows are otherwise invisible. No-op while RLS is
        // disabled (_rls is null then).
        using var _ = _rls?.EnterSystem();
        var rows = await _members.ListForUserIncludingRemovedAsync(userId, ct);
        return rows.Select(m => new TenantMemberSummary(
            m.TenantId, m.UserId, m.IsOwner,
            m.RemovedAt == null && m.SuspendedAt == null, m.MembershipGeneration)).ToList();
    }

    public async Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return Array.Empty<TenantMemberSummary>();

        var rows = await _members.ListAsync(tenantId, ct);
        return rows.Select(m => new TenantMemberSummary(
            m.TenantId, m.UserId, m.IsOwner,
            m.RemovedAt == null && m.SuspendedAt == null, m.MembershipGeneration)).ToList();
    }

    public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default)
        => _members.CountOwnersAsync(tenantId, ct);

    public async Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default)
    {
        // By-user, pre-tenant-scope read (RLS plan §5): this is the lookup
        // the token-claims contributor runs at sign-in / refresh /
        // switch-tenant to decide the token's tenant_id claim. Without the
        // system branch the caller's memberships are invisible under the
        // tenant_isolation policy, the claim is silently omitted, and every
        // tenant-scoped request then fails with access.scope_required.
        using var _ = _rls?.EnterSystem();
        return await _members.FindPreferredTenantIdAsync(userId, ct);
    }

    public async Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default)
    {
        // By-user, pre-tenant-scope read, same as above (account-deletion
        // guard): the caller's own rows across tenants, before any scope.
        using var _ = _rls?.EnterSystem();
        return userId != Guid.Empty
            && await _members.IsSoleOwnerOfAnyActiveTenantAsync(userId, ct);
    }
}
