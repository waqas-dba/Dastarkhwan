using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Subscription.Services;

public static class SubscriptionServiceCollectionExtensions
{
    public static IServiceCollection AddSubscription(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Subscription module.");
        services.AddHttpContextAccessor();
        // Bound once and registered as a singleton: SubscriptionService takes the plain
        // options object (optional constructor parameter), so tests and other direct
        // compositions keep the defaults without any configuration plumbing.
        services.AddSingleton(configuration.GetSection(SubscriptionOptions.SectionName).Get<SubscriptionOptions>()
            ?? new SubscriptionOptions());
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<SubscriptionDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by SubscriptionService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreatePlanRequestValidator>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<CoreKit.Subscription.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<SubscriptionService>());
        // The segregated audience contracts (D-032) forward to the same scoped instance:
        // one SubscriptionService per scope, whichever interface the caller asked for.
        services.AddScoped<IPlatformSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ITenantSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionLifecycleProcessor>(sp => sp.GetRequiredService<SubscriptionService>());
        // MVP-05 money corrections, same scoped service.
        services.AddScoped<ISubscriptionMoneyCorrectionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionEntitlementReader, SubscriptionEntitlementReader>();
        // Notifications fan-out scan seam (trusted worker caller).
        services.AddScoped<ITenantAlertScanReader, TenantAlertScanReader>();
        // OB-02: onboarding readiness reads subscription state through its
        // own narrow interface (same stateless reader implementation).
        services.AddScoped<ISubscriptionStateReader, SubscriptionEntitlementReader>();
        // D-127 (B-20): the worker's last-sweep record, read by the platform
        // operations health endpoint. Singleton: one record per process,
        // written by the (singleton) hosted worker.
        services.AddSingleton<SubscriptionLifecycleStatus>();
        services.AddHostedService<SubscriptionLifecycleWorker>();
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
