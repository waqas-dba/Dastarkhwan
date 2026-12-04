using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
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
        services.AddDbContext<SubscriptionDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema)));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        // The segregated audience contracts (D-032) forward to the same scoped instance:
        // one SubscriptionService per scope, whichever interface the caller asked for.
        services.AddScoped<IPlatformSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ITenantSubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionLifecycleProcessor>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<ISubscriptionEntitlementReader, SubscriptionEntitlementReader>();
        services.AddHostedService<SubscriptionLifecycleWorker>();
        return services;
    }
}
