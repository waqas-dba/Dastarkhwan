using CoreKit.Payments.Contracts;
using CoreKit.Payments.Persistence;
using CoreKit.Payments.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Payments.Services;

public static class PaymentsServiceCollectionExtensions
{
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Payments module.");
        services.AddHttpContextAccessor();
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<PaymentsDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(PaymentsDbContext.MigrationsHistoryTable, PaymentsDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddValidatorsFromAssemblyContaining<CollectCodRequestValidator>();
        services.AddScoped<PaymentsService>();
        services.AddScoped<IPaymentsService>(sp => sp.GetRequiredService<PaymentsService>());
        services.AddScoped<CoreKit.Payments.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<PaymentsService>());
        return services;
    }
    /// <summary>FA-DB-08: honours the shared "Database" options
    /// (MaxPoolSize / CommandTimeoutSeconds / EnableRetryOnFailure) like
    /// Identity/Tenant/Access always did — previously this context ignored
    /// them and, with a differently-shaped connection string, opened its
    /// own uncapped Npgsql pool. The rule is identical in all nine
    /// contexts (explicit config wins, explicit non-default connection
    /// string pool kept, otherwise cap 50 = half of PostgreSQL's default
    /// max_connections, reserving the rest for backup/monitoring/admin),
    /// so all nine share ONE bounded pool.</summary>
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
