namespace CoreKit.Tenant.Abstractions;

/// <summary>
/// Answers "who belongs to this tenant" for other modules through the Tenant contracts.
/// Server-side code only; never exposed over HTTP.
/// </summary>
public interface ITenantMembershipReader
{
    /// <summary>
    /// Returns membership info for a user in a tenant, or null when the user is not a member.
    /// Results may be cached for a short time; callers should not depend on real-time consistency.
    /// </summary>
    Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Reads current membership and tenant state without using the local membership cache.</summary>
    Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// All tenants a user is or was a member of, including soft-deleted rows. Used by Access cleanup
    /// when a user is deleted from Identity, so assignments in every tenant they ever belonged to
    /// can be removed.
    /// </summary>
    Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>> ListForUserIncludingRemovedAsync(
        Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Current members of one tenant (user id + owner flag only — no contact
    /// channels). Trusted server-side callers only; the HTTP surface that
    /// exposes it (branch assignable-members, D-153 R-02) authorizes first.
    /// Default keeps existing implementers compiling; production overrides.
    /// </summary>
    Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<(Guid, bool)>>(Array.Empty<(Guid, bool)>());

    /// <summary>D-154 employee list source: every current member
    /// INCLUDING suspended (deactivated), with generation + SuspendedAt.
    /// Trusted server-side callers only; the employee endpoint
    /// authorizes first. Default empty for fakes.</summary>
    Task<IReadOnlyList<EmployeeMemberInfo>> ListEmployeeMembersAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<EmployeeMemberInfo>>(Array.Empty<EmployeeMemberInfo>());

    /// <summary>Narrow Notifications leg: like FindFreshAsync, but a
    /// SUSPENDED tenant's current (non-deactivated) member still
    /// answers — a suspended business's owner is exactly who billing
    /// and account-safety phone alerts are for, and device
    /// registration/status/preferences/test must stay reachable for
    /// them. Pending/Archived tenants and deactivated members still
    /// answer null. This grants NO operational access: authorization,
    /// tenant resolution for ordinary routes and every other caller
    /// keep the Active-only FindFreshAsync. Only the Notifications
    /// path (and its Access/HTTP legs) may call this. Default falls
    /// back to FindFreshAsync for fakes; production overrides.</summary>
    Task<TenantMemberInfo?> FindAllowingSuspendedTenantAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
        => FindFreshAsync(tenantId, userId, ct);

    /// <summary>ListMembersAsync counterpart of
    /// FindAllowingSuspendedTenantAsync, same narrow scope and
    /// fail-closed rules. Default falls back to ListMembersAsync.</summary>
    Task<IReadOnlyList<(Guid UserId, bool IsOwner)>> ListMembersAllowingSuspendedTenantAsync(
        Guid tenantId, CancellationToken ct = default)
        => ListMembersAsync(tenantId, ct);
}

/// <summary>One member row for the D-154 employee composition.</summary>
public sealed record EmployeeMemberInfo(
    Guid UserId, bool IsOwner, long MembershipGeneration, DateTime? SuspendedAt);

/// <summary>Membership information returned by <see cref="ITenantMembershipReader"/>.</summary>
public sealed record TenantMemberInfo(bool IsOwner, long MembershipGeneration = 1);
