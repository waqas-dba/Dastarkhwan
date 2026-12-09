using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Persistence;

/// <summary>Design-time factory reads its connection from process configuration and never stores credentials in source.</summary>
public sealed class OrdersDbContextFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Orders.");
        var options = new DbContextOptionsBuilder<OrdersDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema));
        return new OrdersDbContext(options.Options);
    }
}
