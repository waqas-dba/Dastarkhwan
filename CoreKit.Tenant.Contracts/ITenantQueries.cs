namespace CoreKit.Tenant.Abstractions;

public sealed record TenantMemberSummary(
    Guid TenantId, Guid UserId, bool IsOwner, bool IsActive, long MembershipGeneration);

public interface ITenantMembershipQuery
{
    Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(Guid userId, CancellationToken ct = default);
    Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default);
    Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default);
}

public interface ITenantSlugLookup
{
    Task<IReadOnlyList<Guid>> ListAllTenantIdsAsync(CancellationToken ct = default);
}
