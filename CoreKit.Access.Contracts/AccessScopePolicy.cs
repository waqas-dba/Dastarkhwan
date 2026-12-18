namespace CoreKit.Access.Contracts;

public enum AccessPermissionScope
{
    TenantOnly = 1,
    PlatformOnly = 2,
    Both = 3
}

/// <summary>
/// The branch-scope permission policy (D-153): the closed set of permissions
/// a branch role may carry. Everything else — store.manage, subscription.*,
/// tenants.members.manage, access.roles.manage, access.audit.read, billing,
/// platform/identity — is tenant- or platform-scope only and is stripped /
/// rejected in branch scope (fail closed). This replaces the former dead
/// IsPlatformOnly parallel definition; the catalogue Scope field remains the
/// tenant/platform mechanism and this set is the branch leg of it.
/// </summary>
public static class AccessScopePolicy
{
    public static IReadOnlySet<string> BranchAllowablePermissions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "store.view", "branches.manage", "catalog.view", "catalog.manage",
        "orders.view", "orders.create", "orders.update", "orders.discount",
        "payments.confirm", "tables.view", "tables.manage",
        "kitchen.view", "kitchen.update", "discounts.approve",
        "access.roles.read", "access.assignments.read", "access.assignments.manage",
        "tenants.members.read"
    };

    /// <summary>On a Suspended branch only these branch permissions still
    /// resolve, so a branch manager can clean up staffing; operational
    /// permissions deny until reactivation. Closed denies all branch grants.</summary>
    public static IReadOnlySet<string> SuspendedBranchPermissions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "access.roles.read", "access.assignments.read", "access.assignments.manage"
    };

    public static bool IsBranchAllowable(string? permission)
        => permission is not null && BranchAllowablePermissions.Contains(permission);
}
