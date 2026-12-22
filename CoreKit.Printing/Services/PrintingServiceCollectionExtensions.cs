using CoreKit.Printing.Contracts;
using CoreKit.Printing.Persistence;
using CoreKit.Printing.Validation;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Printing.Services;

public static class PrintingServiceCollectionExtensions
{
    /// <summary>Registers Printing FIRST-CLASS from the Web composition
    /// root (Delivery precedent, D-173). Integration contributes the port
    /// adapters, permission bridge and endpoint mapping only.</summary>
    public static IServiceCollection AddPrinting(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Printing module.");
        services.AddHttpContextAccessor();
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<PrintingDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddValidatorsFromAssemblyContaining<UpdateBranchPrintSettingsRequestValidator>();
        services.AddScoped<PrintingService>();
        services.AddScoped<IPrintingService>(sp => sp.GetRequiredService<PrintingService>());
        services.AddScoped<CoreKit.Printing.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<PrintingService>());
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
