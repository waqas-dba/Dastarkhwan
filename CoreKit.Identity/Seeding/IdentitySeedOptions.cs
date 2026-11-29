namespace CoreKit.Identity.Seeding;

/// <summary>
/// Controls the optional first-run administrator seeder.
///
/// Security contract:
/// - <c>Enabled</c> must be <c>true</c> for seeding to run. It defaults to <c>false</c>.
/// - <b>Never set Enabled:true in appsettings.Production.json</b>.
///   Gate it via an environment variable (<c>Identity__Seed__Enabled=true</c>) or user-secrets
///   only during the initial deployment, then immediately revoke it.
/// - AdminPassword must be supplied via user-secrets or an env-var, never in source-controlled JSON.
/// </summary>
public sealed class IdentitySeedOptions
{
    public const string SectionName = "Identity:Seed";

    /// <summary>
    /// Whether the seed step is active. Defaults to <c>false</c>.
    /// The application will not create the initial admin account unless this is explicitly <c>true</c>.
    /// </summary>
    public bool Enabled { get; set; } = false;

    public string? AdminEmail { get; set; }

    public string? AdminMobile { get; set; }

    public string? AdminPassword { get; set; }

    public string? AdminDisplayName { get; set; } = "Administrator";
}