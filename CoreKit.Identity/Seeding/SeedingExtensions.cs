namespace CoreKit.Identity.Seeding;

public static class SeedingExtensions
{
    /// <summary>Registers the seeder. Reads "Identity:Seed" from configuration.</summary>
    public static IServiceCollection AddIdentitySeeding(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IdentitySeedOptions>()
            .Bind(configuration.GetSection(IdentitySeedOptions.SectionName))
            // Enabled-but-incomplete seed config fails at startup
            // naming the ceremony keys, not as a warning-only skip.
            .Validate(o => !o.Enabled
                    || (!string.IsNullOrWhiteSpace(o.AdminEmail)
                        && !string.IsNullOrWhiteSpace(o.AdminMobile)
                        && !string.IsNullOrWhiteSpace(o.AdminPassword)),
                "Identity:Seed:Enabled is true but Identity:Seed:AdminEmail/AdminMobile/AdminPassword "
                + "are incomplete (operator SEED_ADMIN_EMAIL/SEED_ADMIN_MOBILE/SEED_ADMIN_PASSWORD).")
            .ValidateOnStart();
        services.AddScoped<IdentitySeeder>();
        return services;
    }

    /// <summary>Runs the seeder once and returns the id of the identity it
    /// created, or null when it created none (audit A-02). Call after
    /// migrations, before the app starts serving.</summary>
    public static async Task<Guid?> SeedIdentityAsync(this IServiceProvider provider, CancellationToken ct = default)
    {
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IdentitySeeder>().SeedAsync(ct);
    }
}