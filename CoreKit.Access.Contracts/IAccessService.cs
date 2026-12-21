namespace CoreKit.Access.Contracts;

/// <summary>What a person may do in a scope, resolved from membership and roles.
/// <paramref name="MfaEnrolled"/> (T4-06) is populated only on the
/// platform-scope self read (GET /platform/access/me) so the portal can
/// offer in-portal authenticator enrolment; it stays false elsewhere.</summary>
public sealed record EffectiveAccess(
    bool IsMember, bool IsOwner, IReadOnlySet<string> Permissions, IReadOnlyList<string> Roles,
    IReadOnlySet<string>? OwnerPermissions = null,
    IReadOnlyList<BranchAccessDto>? Branches = null,
    bool MfaEnrolled = false)
{
    public static EffectiveAccess None { get; } =
        new(false, false, new HashSet<string>(StringComparer.Ordinal), Array.Empty<string>(),
            null, Array.Empty<BranchAccessDto>());

    public bool Has(string permission) => IsMember && Permissions.Contains(permission);
}

/// <summary>Role DTO returned by Access queries.</summary>
public sealed class AccessRoleDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = null!;

    public string? Description { get; set; }

    public IReadOnlyList<string> Permissions { get; set; } = Array.Empty<string>();

    /// <summary>How many people hold this role.</summary>
    public int MemberCount { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    /// <summary>Changes on every update. Clients must send it back when updating to avoid lost changes.</summary>
    public Guid ConcurrencyStamp { get; set; }

    /// <summary>The scope type this role belongs to (e.g., "Tenant", "Platform").</summary>
    public string ScopeType { get; set; } = null!;

    /// <summary>The scope ID this role belongs to.</summary>
    public Guid ScopeId { get; set; }

    /// <summary>
    /// True for the built-in protected role of its scope — the tenant
    /// "Owner" role in a tenant scope, the platform "Administrator"
    /// role in a platform scope (B8). Protected roles cannot be
    /// renamed, re-permissioned or deleted; clients must use this flag
    /// instead of matching on the role name (a custom role that merely
    /// shares the name in the other scope type is NOT protected).
    /// </summary>
    public bool IsProtected { get; set; }
}

/// <summary>Permission DTO (the role-editor catalogue row).</summary>
public sealed class AccessPermissionDto
{
    public string Name { get; set; } = null!;

    public string Description { get; set; } = null!;

    /// <summary>False for legacy/intent permissions no endpoint or
    /// service enforces (sales.*, products.*): they remain assignable so
    /// existing roles keep resolving, but a role editor must hide or
    /// clearly label them — granting one changes nothing. The enforced
    /// equivalent is named in <see cref="Description"/>. Additive field;
    /// older clients ignore it.</summary>
    public bool IsEnforced { get; set; } = true;
}

public interface IAccessService
{
    Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default);

    Task<bool> HasPermissionAsync(Guid userId, AccessScope scope, string permission, CancellationToken ct = default);

    /// <summary>For the signed-in user in the current scope. False when either is missing.</summary>
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>For the signed-in user in the current scope.</summary>
    Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default);

    /// <summary>Fresh (cache-bypassing) ambient check, same tenant-or-selected-branch
    /// union as HasPermissionAsync(string). Default falls back to the cached check
    /// for fakes; the real service overrides it.</summary>
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        => HasPermissionAsync(permission, ct);

    /// <summary>User ids holding a role by name in a scope (current membership generation). Used by platform
    /// administration to find, for example, the active administrators of the platform.</summary>
    Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default);

    /// <summary>Whether one user holds a role by name in a scope (same membership-generation
    /// rules as <see cref="ListUserIdsWithRoleAsync"/>). For callers that need a boolean for a
    /// single user — for example the platform-administrator check on every token issue (D-031) —
    /// instead of materializing the full holder list.</summary>
    Task<bool> UserHasRoleAsync(AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default);

    /// <summary>All roles of a scope (read-only, unguarded). For callers that have already authorized their
    /// operation, for example Identity user management validating role ids and detecting the Administrator role.</summary>
    Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default);

    /// <summary>Fresh access for a user in a scope, bypassing any cache. Used for security-critical
    /// authorization decisions that must reflect the latest membership and role state.</summary>
    Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default);

    /// <summary>Narrow Notifications leg: fresh access whose membership
    /// lookup tolerates a SUSPENDED tenant, so billing/security phone
    /// alerts can resolve recipients (subscription.view) and device
    /// management stays reachable for a suspended business. Role/
    /// permission resolution, scope-allowlist stripping and the
    /// manage⇒view expansion are the ordinary ones; only the
    /// membership leg widens, and only for tenant scope. This must
    /// NEVER authorize an operational route or write — ordinary
    /// authorization keeps GetFreshAccessAsync. Default falls back
    /// to GetFreshAccessAsync for fakes; the real service overrides.</summary>
    Task<EffectiveAccess> GetFreshAccessAllowingSuspendedScopeAsync(
        Guid userId, AccessScope scope, CancellationToken ct = default)
        => GetFreshAccessAsync(userId, scope, ct);

    /// <summary>Branch-scope access for every branch the user holds assignments in
    /// (D-153), unfiltered by tenant: trusted server callers intersect with the
    /// branches of the resolved tenant. Default: none, for fakes.</summary>
    Task<IReadOnlyList<BranchAccessDto>> GetBranchAccessAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<BranchAccessDto>>(Array.Empty<BranchAccessDto>());

    /// <summary>All assignment rows of a scope (read-only, unguarded; the
    /// ListRolesAsync posture). Default: none, for fakes.</summary>
    Task<IReadOnlyList<ScopeAssignmentDto>> ListScopeAssignmentsAsync(AccessScope scope, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ScopeAssignmentDto>>(Array.Empty<ScopeAssignmentDto>());
}

public static class AccessServiceCompatExtensions
{
    [Obsolete("Pass membershipGeneration for tenant scopes. Will be removed in v2.")]
    public static Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        this IAccessService service,
        AccessScope scope,
        string roleName,
        CancellationToken ct = default)
        => service.ListUserIdsWithRoleAsync(scope, roleName, null, ct);
}
