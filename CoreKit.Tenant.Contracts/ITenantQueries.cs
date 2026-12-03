namespace CoreKit.Tenant.Abstractions;

public sealed record TenantMemberSummary(
    Guid TenantId, Guid UserId, bool IsOwner, bool IsActive, long MembershipGeneration);

public interface ITenantMembershipQuery
{
    Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default);
    Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// True when the user is the sole owner of at least one non-archived tenant.
    /// Evaluated in a single query without N+1 round-trips.
    /// </summary>
    Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default);
}

public interface ITenantIdLookup
{
    Task<IReadOnlyList<Guid>> ListAllTenantIdsAsync(CancellationToken ct = default);

    /// <summary>True when a tenant with this id exists (any status).</summary>
    Task<bool> ExistsAsync(Guid tenantId, CancellationToken ct = default);
}
