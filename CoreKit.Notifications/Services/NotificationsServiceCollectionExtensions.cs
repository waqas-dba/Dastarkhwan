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

        var pushOptions = new PushOptions();
        configuration.GetSection(PushOptions.SectionName).Bind(pushOptions);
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
