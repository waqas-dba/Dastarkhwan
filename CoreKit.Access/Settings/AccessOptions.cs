namespace CoreKit.Access.Settings;

public sealed class AccessOptions
{
    public const string SectionName = "Access";

    public int MaxRolesPerScope { get; set; } = 50;

    public int MaxRolesPerUser { get; set; } = 20;

    public int CacheSeconds { get; set; } = 30;

    /// <summary>
    /// Minimum interval between cross-instance invalidation checks for a warm cached entry.
    /// 0 checks on every call; positive values avoid hitting the database on every request.
    /// </summary>
    public int CrossInstanceInvalidationCheckSeconds { get; set; } = 5;

    public string UserIdClaimType { get; set; } = "sub";

    public bool SyncAdministratorRoleOnStartup { get; set; } = true;

    /// <summary>
    /// When true, existing scopes also get any template ROLE they are missing (for example a newly
    /// added template role, or one removed on purpose and recreated by accident). When false, new
    /// scopes get template roles but existing scopes are never touched. Defaults to true.
    /// This option governs missing roles only: provisioning is provision-once for permissions, so
    /// an existing role's permission set is never backfilled — permissions a tenant removed from a
    /// template role on purpose stay removed (review R6).
    /// </summary>
    public bool AddMissingTemplateRolesToExistingScopes { get; set; } = true;
}
