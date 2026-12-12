using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Orders.Services;

public static class OrdersServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Orders module FIRST-CLASS (design §7), mirroring
    /// CatalogServiceCollectionExtensions: the Web host's composition root calls
    /// this directly. Integration contributes only the permission/tenant-status
    /// bridges and the endpoint mapping. One scoped OrderService sits behind
    /// both the tenant plane (IOrderService) and the public plane
    /// (IOrderPublicService), like Catalog's resolver surfaces.
    /// </summary>
    public static IServiceCollection AddOrders(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Orders module.");
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema)));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(configuration.GetSection(OrdersOptions.SectionName).Get<OrdersOptions>()
            ?? new OrdersOptions());
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by OrderService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreateStaffOrderRequestValidator>();
        services.AddScoped<OrderService>();
        services.AddScoped<IOrderDeliveryFactsReader, OrderDeliveryFactsReader>();
        services.AddScoped<IOrderPaymentFactsReader, OrderPaymentFactsReader>();
        services.AddScoped<IOrderService>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<CoreKit.Orders.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<IOrderPublicService>(sp => sp.GetRequiredService<OrderService>());
        // D-121 (F5): the dine-in table-session surface sits on the same
        // scoped OrderService (its session operations share the creation
        // path, the guards and the tenant context).
        services.AddScoped<ITableSessionService>(sp => sp.GetRequiredService<OrderService>());
        // D-128 (B-21(a)/B-25(a)): the platform erasure surface and the
        // placement-reference port Catalog's hard-delete guard consumes
        // through the Integration bridge — same scoped service.
        services.AddScoped<IOrderDataErasureService>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<IOrderPlacementReferenceChecker>(sp => sp.GetRequiredService<OrderService>());
        // D-127 (B-17/B-19): the platform-support reads and the CSV export
        // sit on the same scoped OrderService (shared guards, shared list
        // filters, shared projections).
        services.AddScoped<IPlatformOrderReadService>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<IOrderExportService>(sp => sp.GetRequiredService<OrderService>());
        // A-01 (D-131): the customer-management surface sits on the same
        // scoped OrderService (its operations share the guards, the
        // tenant context and the placement upsert).
        services.AddScoped<IOrderCustomerService>(sp => sp.GetRequiredService<OrderService>());
        return services;
    }
}
