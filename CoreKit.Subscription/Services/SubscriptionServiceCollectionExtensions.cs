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
        services.AddOptions<SubscriptionOptions>()
            .Bind(configuration.GetSection(SubscriptionOptions.SectionName))
            .Validate(o => o.PendingPaymentExpiryDays >= 1 && o.PendingPaymentSlaWarningDays >= 0
                    && o.GraceReminderLeadDays >= 0
                    && o.MaxSubscriptionPrice > 0 && o.MaxEntitlementValue > 0,
                "Subscription options are out of range (expiry >= 1 day, warning/lead days >= 0, price caps > 0).")
            .ValidateOnStart();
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
