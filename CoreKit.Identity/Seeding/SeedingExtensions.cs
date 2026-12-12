namespace CoreKit.Identity.Seeding;

public static class SeedingExtensions
{
    /// <summary>Registers the seeder. Reads "Identity:Seed" from configuration.</summary>
    public static IServiceCollection AddIdentitySeeding(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IdentitySeedOptions>().Bind(configuration.GetSection(IdentitySeedOptions.SectionName));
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