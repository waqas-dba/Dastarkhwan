using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Persistence;

/// <summary>Design-time factory reads its connection from process configuration and never stores credentials in source.</summary>
public sealed class StoreDbContextFactory : IDesignTimeDbContextFactory<StoreDbContext>
{
    public StoreDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Store.");
        var options = new DbContextOptionsBuilder<StoreDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema));
        return new StoreDbContext(options.Options);
    }
}
