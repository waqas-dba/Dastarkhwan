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
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(configuration.GetSection(OrdersOptions.SectionName).Get<OrdersOptions>()
            ?? new OrdersOptions());
        // S-02: anonymous anti-spam counters are process-wide state, so the
        // guard is a SINGLETON (a scoped instance would reset per request
        // and count nothing). In-memory = single-instance MVP limit; see
        // AnonymousOrderAntiSpamGuard. Tunables: "Orders:AntiSpam" section.
        services.AddSingleton(configuration
            .GetSection(AnonymousOrderAntiSpamOptions.SectionName)
            .Get<AnonymousOrderAntiSpamOptions>() ?? new AnonymousOrderAntiSpamOptions());
        services.AddSingleton<AnonymousOrderAntiSpamGuard>();
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by OrderService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreateStaffOrderRequestValidator>();
        services.AddScoped<OrderService>();
        services.AddScoped<IOrderDeliveryFactsReader, OrderDeliveryFactsReader>();
        services.AddScoped<IOrderPaymentFactsReader, OrderPaymentFactsReader>();
        // D-173: trusted print snapshot for CoreKit.Printing's order port.
        services.AddScoped<IOrderPrintSnapshotReader, OrderPrintSnapshotReader>();
        services.AddScoped<IOrderService>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<CoreKit.Orders.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<IOrderPublicService>(sp => sp.GetRequiredService<OrderService>());
        // D-121 (F5): the dine-in table-session surface sits on the same
        // scoped OrderService (its session operations share the creation
        // path, the guards and the tenant context).
        services.AddScoped<ITableSessionService>(sp => sp.GetRequiredService<OrderService>());
        // D-128 (B-21(a)): the platform erasure surface — same scoped
        // service. (The B-25(a) placement-reference port retired
        // 2026-12-16: ordered products are permanently deletable, so
        // Catalog no longer asks Orders about order history.)
        services.AddScoped<IOrderDataErasureService>(sp => sp.GetRequiredService<OrderService>());
        // D-127 (B-17/B-19): the platform-support reads and the CSV export
        // sit on the same scoped OrderService (shared guards, shared list
        // filters, shared projections).
        services.AddScoped<IPlatformOrderReadService>(sp => sp.GetRequiredService<OrderService>());
        services.AddScoped<IOrderExportService>(sp => sp.GetRequiredService<OrderService>());
        // A-01 (D-131): the customer-management surface sits on the same
        // scoped OrderService (its operations share the guards, the
        // tenant context and the placement upsert).
        services.AddScoped<IOrderCustomerService>(sp => sp.GetRequiredService<OrderService>());
        // MVP-04: suspicious-order review queue, same scoped service.
        services.AddScoped<ISuspiciousOrderReviewService>(sp => sp.GetRequiredService<OrderService>());
        // MVP-15: cross-module inbox raise seam. Narrow raiser, NOT
        // OrderService: Delivery/Payments consume this seam while
        // OrderService composes Delivery/Payments, so the full service
        // here would close a DI cycle and hang host resolution.
        services.AddScoped<IOrderNotificationRaiser, OrderNotificationRaiser>();
        // Notifications fan-out scan seam (trusted worker caller).
        services.AddScoped<IOrderNotificationScanReader, OrderNotificationScanReader>();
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
