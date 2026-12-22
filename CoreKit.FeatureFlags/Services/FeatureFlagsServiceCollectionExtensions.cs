using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.FeatureFlags.Services;

public static class FeatureFlagsServiceCollectionExtensions
{
    /// <summary>Registers FeatureFlags FIRST-CLASS from the Web
    /// composition root (the Printing precedent). Integration
    /// contributes the permission bridge and endpoint mapping only.
    /// The host environment name is evaluation's environment leg;
    /// internal/test tenants come from
    /// "FeatureFlags:InternalTenantIds" (array of tenant ids).</summary>
    public static IServiceCollection AddFeatureFlags(
        this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the FeatureFlags module.");
        services.AddHttpContextAccessor();
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<FeatureFlagsDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(FeatureFlagsDbContext.MigrationsHistoryTable, FeatureFlagsDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<FeatureFlagSnapshotCache>();
        services.TryAddSingleton<IFeatureFlagRegistry, ApplicationFeatureFlagRegistry>();
        // Malformed internal-tenant ids fail startup naming the key
        // instead of being silently dropped (a dropped id quietly
        // changes who receives Preview flags).
        var internalTenantIds = (configuration.GetSection("FeatureFlags:InternalTenantIds")
                .Get<string[]>() ?? Array.Empty<string>())
            // Compose forwards one comma-separated operator value.
            .SelectMany(raw => (raw ?? string.Empty).Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(raw => Guid.TryParse(raw, out var id) && id != Guid.Empty
                ? id
                : throw new InvalidOperationException(
                    "FeatureFlags:InternalTenantIds contains a value that is not a valid tenant GUID."))
            .ToArray();
        services.TryAddSingleton(new FeatureFlagOptions
        {
            EnvironmentName = environmentName,
            InternalTenantIds = internalTenantIds,
        });
        services.AddValidatorsFromAssemblyContaining<CreateFeatureFlagRequestValidator>();
        services.AddScoped<FeatureFlagService>();
        services.AddScoped<FeatureFlagRegistrySynchronizer>();
        services.AddScoped<IFeatureFlagService>(sp => sp.GetRequiredService<FeatureFlagService>());
        services.AddScoped<IFeatureFlagEvaluator>(sp => sp.GetRequiredService<FeatureFlagService>());
        services.AddScoped<CoreKit.FeatureFlags.Contracts.ITenantDataPurge>(
            sp => sp.GetRequiredService<FeatureFlagService>());
        return services;
    }

    /// <summary>FA-DB-08: honours the shared "Database" options
    /// (MaxPoolSize / CommandTimeoutSeconds / EnableRetryOnFailure)
    /// with the identical rule in every context (explicit config wins,
    /// explicit non-default connection string pool kept, otherwise
    /// cap 50), so all contexts share ONE bounded pool.</summary>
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
