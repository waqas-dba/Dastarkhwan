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
        services.AddDbContext<SubscriptionDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema)));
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
        services.AddScoped<ISubscriptionEntitlementReader, SubscriptionEntitlementReader>();
        // D-127 (B-20): the worker's last-sweep record, read by the platform
        // operations health endpoint. Singleton: one record per process,
        // written by the (singleton) hosted worker.
        services.AddSingleton<SubscriptionLifecycleStatus>();
        services.AddHostedService<SubscriptionLifecycleWorker>();
        return services;
    }
}
