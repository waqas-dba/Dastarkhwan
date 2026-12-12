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
        services.AddDbContext<PaymentsDbContext>(options => options.UseNpgsql(connection, npgsql =>
            npgsql.MigrationsHistoryTable(PaymentsDbContext.MigrationsHistoryTable, PaymentsDbContext.Schema)));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddValidatorsFromAssemblyContaining<CollectCodRequestValidator>();
        services.AddScoped<PaymentsService>();
        services.AddScoped<IPaymentsService>(sp => sp.GetRequiredService<PaymentsService>());
        services.AddScoped<CoreKit.Payments.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<PaymentsService>());
        return services;
    }
}
