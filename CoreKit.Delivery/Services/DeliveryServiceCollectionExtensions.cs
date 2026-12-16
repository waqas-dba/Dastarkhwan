using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Persistence;
using CoreKit.Delivery.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Delivery.Services;

public static class DeliveryServiceCollectionExtensions
{
    /// <summary>Registers Delivery FIRST-CLASS from the Web composition
    /// root (Store/Orders precedent). Integration contributes the port
    /// adapters, permission bridge and endpoint mapping only.</summary>
    public static IServiceCollection AddDelivery(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Delivery module.");
        services.AddHttpContextAccessor();
        services.Configure<DeliveryOptions>(configuration.GetSection("Delivery"));
        services.AddDbContext<DeliveryDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(DeliveryDbContext.MigrationsHistoryTable, DeliveryDbContext.Schema)));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddValidatorsFromAssemblyContaining<UpdateDeliverySettingsRequestValidator>();
        services.AddScoped<DeliveryService>();
        services.AddScoped<IDeliveryService>(sp => sp.GetRequiredService<DeliveryService>());
        services.AddScoped<CoreKit.Delivery.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<DeliveryService>());
        return services;
    }
}
