using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CoreKit.Delivery.Persistence;

/// <summary>Design-time factory; connection from process configuration only.</summary>
public sealed class DeliveryDbContextFactory : IDesignTimeDbContextFactory<DeliveryDbContext>
{
    public DeliveryDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Delivery.");
        var options = new DbContextOptionsBuilder<DeliveryDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(DeliveryDbContext.MigrationsHistoryTable, DeliveryDbContext.Schema));
        return new DeliveryDbContext(options.Options);
    }
}
