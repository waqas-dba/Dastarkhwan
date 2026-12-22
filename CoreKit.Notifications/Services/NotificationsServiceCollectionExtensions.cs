using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Persistence;
using CoreKit.Notifications.Push;
using CoreKit.Notifications.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace CoreKit.Notifications.Services;

public static class NotificationsServiceCollectionExtensions
{
    /// <summary>Registers Notifications FIRST-CLASS from the Web
    /// composition root (Printing/FeatureFlags precedent).
    /// Integration contributes the source-reader/tenant-status
    /// bridges, lifecycle revocation handlers and endpoint mapping
    /// only. The FCM sender is config-gated: without owner Firebase
    /// custody the disabled sender is composed and no real delivery
    /// is claimed.</summary>
    public static IServiceCollection AddNotifications(
        this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Notifications module.");
        services.AddHttpContextAccessor();
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<NotificationsDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(NotificationsDbContext.MigrationsHistoryTable, NotificationsDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);

        // ValidateOnStart: Enabled=true with partial/invalid FCM
        // config refuses startup naming the keys; Enabled=false is
        // cleanly off. The plain singleton stays for existing
        // consumers, sourced from the validated options.
        services.AddOptions<PushOptions>()
            .Bind(configuration.GetSection(PushOptions.SectionName))
            .Validate(o => PushOptionsValidator.Validate(o) is null,
                "Notifications:Push is enabled but not fully/validly configured "
                + "(see PushOptionsValidator: public config complete, service-account "
                + "file readable, project match, token_uri pinned).")
            .ValidateOnStart();
        var pushOptions = new PushOptions();
        configuration.GetSection(PushOptions.SectionName).Bind(pushOptions);
        // Fail at composition too, with the detailed key-naming
        // message ValidateOnStart's generic text cannot carry.
        if (PushOptionsValidator.Validate(pushOptions) is { } pushError)
            throw new InvalidOperationException(pushError);
        services.TryAddSingleton(pushOptions);

        services.AddValidatorsFromAssemblyContaining<RegisterDeviceRequestValidator>();
        services.AddScoped<RecipientResolver>();
        services.AddScoped<PushEligibility>();
        if (pushOptions.IsConfigured)
        {
            // Singleton sender so the OAuth token cache survives
            // across dispatch passes; the HttpClient comes from the
            // factory (named client, default handler lifetime).
            services.AddHttpClient(nameof(FcmPushSender));
            services.AddSingleton<IPushSender>(sp => new FcmPushSender(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FcmPushSender)),
                pushOptions,
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<FcmPushSender>>()));
        }
        else
        {
            services.TryAddSingleton<IPushSender, DisabledPushSender>();
        }
        services.AddScoped<NotificationsService>();
        services.AddScoped<INotificationsService>(sp => sp.GetRequiredService<NotificationsService>());
        services.AddScoped<INotificationEventRaiser>(sp => sp.GetRequiredService<NotificationsService>());
        services.AddScoped<CoreKit.Notifications.Contracts.ITenantDataPurge>(
            sp => sp.GetRequiredService<NotificationsService>());
        services.AddHostedService<PushDispatchWorker>();
        return services;
    }

    /// <summary>FA-DB-08: honours the shared "Database" options
    /// (MaxPoolSize / CommandTimeoutSeconds / EnableRetryOnFailure)
    /// with the identical rule in every context (explicit config
    /// wins, explicit non-default connection string pool kept,
    /// otherwise cap 50), so all contexts share ONE bounded pool.</summary>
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
