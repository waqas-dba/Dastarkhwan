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
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<CatalogDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(CatalogDbContext.MigrationsHistoryTable, CatalogDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by CatalogService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreateCatalogProductRequestValidator>();
        services.AddScoped<CatalogService>();
        services.AddScoped<ICatalogService>(sp => sp.GetRequiredService<CatalogService>());
        services.AddScoped<CoreKit.Catalog.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<CatalogService>());
        services.AddScoped<ICatalogExcelService>(sp => sp.GetRequiredService<CatalogService>());
        // OB-02: onboarding readiness reads the menu summary through its
        // own narrow interface, forwarded to the same scoped service.
        services.AddScoped<ICatalogMenuSummaryReader>(sp => sp.GetRequiredService<CatalogService>());
        // OB-08: idempotent first-food composite, same scoped service.
        services.AddScoped<ICatalogFirstFoodService>(sp => sp.GetRequiredService<CatalogService>());
        services.AddScoped<ICatalogMediaReferences>(sp => sp.GetRequiredService<CatalogService>());
        // Business tab unified activity: trusted menu-activity feed read.
        services.AddScoped<ICatalogMenuActivityReader, CatalogMenuActivityReader>();
        // Phase 4 resolver surface: the anonymous published menu and the Order
        // module's validation contract — one scoped resolver behind both
        // interfaces, registered under its own interfaces like Store's
        // resolver surfaces (an anonymous handler is handed only
        // ICatalogPublicMenu).
        services.AddScoped<CatalogResolver>();
        services.AddScoped<ICatalogPublicMenu>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogOrderValidator>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogPublishedMenuReader>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogUsageReader>(sp => sp.GetRequiredService<CatalogResolver>());
        services.AddScoped<ICatalogPublicOrderResolver>(sp => sp.GetRequiredService<CatalogResolver>());
        return services;
    }
    /// <summary>FA-DB-08: honours the shared "Database" options
    /// (MaxPoolSize / CommandTimeoutSeconds / EnableRetryOnFailure) like
    /// Identity/Tenant/Access always did — previously this context ignored
    /// them and, with a differently-shaped connection string, opened its
    /// own uncapped Npgsql pool. The rule is identical in all ten
    /// contexts (explicit config wins, explicit non-default connection
    /// string pool kept, otherwise cap 50 = half of PostgreSQL's default
    /// max_connections, reserving the rest for backup/monitoring/admin),
    /// so all ten share ONE bounded pool.</summary>
    internal static string ApplyDatabaseOptions(string connection, IConfiguration configuration, out bool retry, out int retryAttempts)
    {
        // Single-owner decision: CoreKit.Shared.DatabasePoolPolicy.
        var section = configuration.GetSection(CoreKit.Shared.DatabaseOptions.SectionName);
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        // Refuse Pooling=false / Multiplexing=true / unlimited timeouts
        // smuggled in the connection string (DB lifecycle audit A-2/C-2).
        CoreKit.Shared.DatabasePoolPolicy.ValidateConnectionStringParameters(
            builder.Pooling, builder.Multiplexing, builder.Timeout, builder.CommandTimeout);
        var (pool, timeout, retryOnFailure, attempts) = CoreKit.Shared.DatabasePoolPolicy.Resolve(
            CoreKit.Shared.DatabasePoolPolicy.FromValues(
                section.GetValue<int?>("MaxPoolSize"),
                section.GetValue<int?>("CommandTimeoutSeconds"),
                section.GetValue<bool>("EnableRetryOnFailure"),
                section.GetValue<int?>("MaxRetryAttempts")),
            builder.MaxPoolSize);
        builder.MaxPoolSize = pool;
        if (timeout is > 0) builder.CommandTimeout = timeout.Value;
        retry = retryOnFailure;
        retryAttempts = attempts;
        return builder.ConnectionString;
    }

}
