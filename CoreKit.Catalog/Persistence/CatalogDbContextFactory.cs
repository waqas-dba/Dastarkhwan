using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Catalog.Persistence;

/// <summary>Design-time factory reads its connection from process configuration and never stores credentials in source.</summary>
public sealed class CatalogDbContextFactory : IDesignTimeDbContextFactory<CatalogDbContext>
{
    public CatalogDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Catalog.");
        var options = new DbContextOptionsBuilder<CatalogDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(CatalogDbContext.MigrationsHistoryTable, CatalogDbContext.Schema));
        return new CatalogDbContext(options.Options);
    }
}
