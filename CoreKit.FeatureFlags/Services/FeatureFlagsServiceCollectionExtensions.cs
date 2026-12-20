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
        var internalTenantIds = (configuration.GetSection("FeatureFlags:InternalTenantIds")
                .Get<string[]>() ?? Array.Empty<string>())
            .Select(raw => Guid.TryParse(raw, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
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
        var section = configuration.GetSection("Database");
        var maxPool = section.GetValue<int?>("MaxPoolSize");
        var commandTimeout = section.GetValue<int?>("CommandTimeoutSeconds");
        if (maxPool is <= 0) throw new InvalidOperationException("Database:MaxPoolSize must be positive when set.");
        if (commandTimeout is <= 0) throw new InvalidOperationException("Database:CommandTimeoutSeconds must be positive when set.");
        retry = section.GetValue<bool>("EnableRetryOnFailure");
        retryAttempts = section.GetValue<int?>("MaxRetryAttempts") ?? 6;
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        if (maxPool is > 0) builder.MaxPoolSize = maxPool.Value;
        else if (builder.MaxPoolSize == 100) builder.MaxPoolSize = 50;
        if (commandTimeout is > 0) builder.CommandTimeout = commandTimeout.Value;
        return builder.ConnectionString;
    }
}
