using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Catalog.Services;

public static class CatalogServiceCollectionExtensions
{
    /// <summary>Keyed-service key for Catalog's DEDICATED published-menu
    /// cache (review R1-03/R3-02). It is deliberately not the shared
    /// process-wide IMemoryCache singleton: that singleton also carries
    /// Access/Identity security caches, whose entries set no Size, so a
    /// SizeLimit on the shared cache would either break them or force
    /// size accounting onto every module. A dedicated bounded instance
    /// bounds menu memory without touching security-cache behaviour.</summary>
    public const string PublishedMenuCacheKey = "catalog-published-menu";

    /// <summary>Published-menu cache budget in estimated bytes (entry
    /// Size = 4 x JSON chars, covering the deserialized object graph and
    /// UTF-16 strings). 128 MiB is 1/8 of the shipped 1 GiB web
    /// container limit — menus can never OOM the host; over-budget
    /// entries are simply not retained / evicted (Low priority).</summary>
    public const long PublishedMenuCacheSizeLimitBytes = 128L * 1024 * 1024;

    /// <summary>The bounded cache instance AddCatalog registers keyed;
    /// public so tests exercise the production bound, not a copy.</summary>
    public static IMemoryCache CreatePublishedMenuCache() =>
        new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = PublishedMenuCacheSizeLimitBytes,
        });

    /// <summary>
    /// Registers the Catalog module FIRST-CLASS (D-076): the Web host's composition
    /// root calls this directly, the same way it registers Identity, Tenant, Access,
    /// Subscription and Store — Catalog is deliberately NOT registered from inside
    /// Integration. Integration contributes only the permission bridge, the catalog
    /// declarations and the endpoint mapping.
    /// </summary>
    public static IServiceCollection AddCatalog(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Catalog module.");
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        services.AddKeyedSingleton<IMemoryCache>(
            PublishedMenuCacheKey, (_, _) => CreatePublishedMenuCache());
        services.AddDbContext<CatalogDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(CatalogDbContext.MigrationsHistoryTable, CatalogDbContext.Schema)));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by CatalogService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreateCatalogProductRequestValidator>();
        services.AddScoped<CatalogService>();
        services.AddScoped<ICatalogService>(sp => sp.GetRequiredService<CatalogService>());
        services.AddScoped<CoreKit.Catalog.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<CatalogService>());
        services.AddScoped<ICatalogExcelService>(sp => sp.GetRequiredService<CatalogService>());
        // Phase 4 resolver surface: the anonymous published menu and the Order
        // module's validation contract — one scoped resolver behind both
        // interfaces, registered under its own interfaces like Store's
        // resolver surfaces (an anonymous handler is handed only
        // ICatalogPublicMenu).
        services.AddScoped<CatalogResolver>();
        services.AddScoped<ICatalogPublicMenu>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogOrderValidator>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogPublishedMenuReader>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogPublicOrderResolver>(sp => sp.GetRequiredService<CatalogResolver>());
        return services;
    }
}
