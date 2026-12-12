namespace CoreKit.Access.Services;

internal static class AccessMapper
{
    /// <summary>The role must be loaded with its Permissions.</summary>
    public static AccessRoleDto ToDto(AccessRole role, int memberCount) => new()
    {
        Id = role.Id,
        Name = role.Name,
        Description = role.Description,
        Permissions = role.Permissions.Select(p => p.Permission).Order(StringComparer.Ordinal).ToList(),
        MemberCount = memberCount,
        CreatedAt = role.CreatedAt,
        UpdatedAt = role.UpdatedAt,
        ConcurrencyStamp = role.ConcurrencyStamp,
        ScopeType = role.ScopeType,
        ScopeId = role.ScopeId,
        IsProtected = IsProtected(role)
    };

    /// <summary>
    /// The one protected-role rule (B8), shared by the DTO flag and
    /// AccessRoleService's rename/re-permission/delete guards: system
    /// roles are protected by normalized name within their own scope
    /// type — tenant "Owner", platform "Administrator". A role that
    /// merely shares the name in the other scope type is ordinary.
    /// </summary>
    public static bool IsProtected(AccessRole role)
        => role.ScopeType switch
        {
            AccessScope.TenantType => string.Equals(role.NormalizedName,
                AccessValidation.NormalizeName(AccessPlatformInvariants.TenantOwnerRoleName),
                StringComparison.Ordinal),
            AccessScope.PlatformType => string.Equals(role.NormalizedName,
                AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName),
                StringComparison.Ordinal),
            // D-153: branch roles (incl. "Branch Manager") are ordinary roles.
            _ => false
        };
}