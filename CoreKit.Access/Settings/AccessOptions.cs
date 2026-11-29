namespace CoreKit.Access.Settings;

public sealed class AccessOptions
{
    public const string SectionName = "Access";

    public int MaxRolesPerScope { get; set; } = 50;

    public int MaxRolesPerUser { get; set; } = 20;

    public int CacheSeconds { get; set; } = 30;

    public string UserIdClaimType { get; set; } = "sub";

    public bool SyncAdministratorRoleOnStartup { get; set; } = true;
}
