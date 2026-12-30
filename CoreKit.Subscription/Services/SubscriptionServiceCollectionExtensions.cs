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
        // D-175: trusted default-plan assignment entry for onboarding.
        services.AddScoped<IDefaultPlanAssignmentService>(sp => sp.GetRequiredService<SubscriptionService>());
        // The segregated audience contracts (D-032) forward to the same scoped instance:
        // one SubscriptionService per scope, whichever interface the caller asked for.
        services.AddScoped<IPlatformSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ITenantSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionLifecycleProcessor>(sp => sp.GetRequiredService<SubscriptionService>());
        // MVP-05 money corrections, same scoped service.
        services.AddScoped<ISubscriptionMoneyCorrectionService>(sp => sp.GetRequiredService<SubscriptionService>());
        // Plan/billing Phase 4: media-delete guard read (proof of a
        // payment awaiting review is not deletable), same instance.
        services.AddScoped<IPaymentProofReferenceReader>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionEntitlementReader, SubscriptionEntitlementReader>();
        // BILL-03 commission rate configuration + resolution. The
        // ICommissionScopeDirectory port is implemented by the
        // composition root (Integration); without it tenant/branch
        // rate operations fail closed with 503 in the service.
        services.AddScoped<CommissionRateService>();
        services.AddScoped<ICommissionRateService>(sp => sp.GetRequiredService<CommissionRateService>());
        services.AddScoped<CommissionRateResolver>();
        // BILL-04 commission enablement/accrual/exceptions (dark).
        // The flag evaluator arrives from FeatureFlags composition,
        // the order-facts port from Integration; either absent fails
        // closed (flag off / facts unavailable), never open.
        services.AddScoped<CommissionBillingService>();
        services.AddScoped<ICommissionBillingService>(
            sp => sp.GetRequiredService<CommissionBillingService>());
        services.AddScoped<CommissionAccrualProcessor>();
        services.AddScoped<ICommissionAccrualProcessor>(
            sp => sp.GetRequiredService<CommissionAccrualProcessor>());
        // BILL-05 manual adjustments (endpoints #19/#20 + detail).
        // The refund-facts port arrives from Integration; absent,
        // refund processing defers to the sweep cursor discipline
        // (no cursor advances past unread refund rows).
        services.AddScoped<CommissionAdjustmentService>();
        services.AddScoped<ICommissionAdjustmentService>(
            sp => sp.GetRequiredService<CommissionAdjustmentService>());
        // BILL-06 statement reads + shadow preview (#13/#14/#22)
        // and the trusted internal generator (generate-due
        // endpoint + invoice issuance are BILL-07).
        services.AddScoped<CommissionStatementService>();
        services.AddScoped<ICommissionStatementService>(
            sp => sp.GetRequiredService<CommissionStatementService>());
        services.AddScoped<ICommissionStatementGenerator>(
            sp => sp.GetRequiredService<CommissionStatementService>());
        // BILL-08 tenant commission reads (§9.2): subscription.view
        // re-checked in service, resolved-tenant only, filtered
        // sets. Optional ports (scope directory, flag evaluator)
        // arrive from Integration composition; absent scope
        // directory fails branch validation closed, absent flag
        // evaluator reads as paused, never as live processing.
        services.AddScoped<ICommissionTenantService, CommissionTenantService>();
        // CT-04/CT-06 (D-176): platform dashboard/export +
        // trial-start activation readiness (server aggregates).
        services.AddScoped<ICommissionReportService, CommissionReportService>();
        // CT-05 (D-176): automatic statement generation sweep,
        // driven by the lifecycle worker; manual generate-due
        // retained. Flag-off tenants generate nothing.
        services.AddScoped<CommissionStatementSweepService>();
        // Notifications fan-out scan seam (trusted worker caller).
        services.AddScoped<ITenantAlertScanReader, TenantAlertScanReader>();
        // OB-02: onboarding readiness reads subscription state through its
        // own narrow interface (same stateless reader implementation).
        services.AddScoped<ISubscriptionStateReader, SubscriptionEntitlementReader>();
        // D-127 (B-20): the worker's last-sweep record, read by the platform
        // operations health endpoint. Singleton: one record per process,
        // written by the (singleton) hosted worker.
        // BILL-11 reconciliation scan (§15): scoped scan over the
        // module DbContext + facts/flag ports from composition,
        // publishing to the singleton snapshot the queue-counts/
        // attention health fields read. The lifecycle worker runs
        // it on a 24h throttle; absent ports degrade honestly
        // (missing-orders leg unknown, flag-off reads deferred).
        services.AddSingleton<CommissionReconciliationSnapshot>();
        services.AddScoped<CommissionReconciliationScan>();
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
