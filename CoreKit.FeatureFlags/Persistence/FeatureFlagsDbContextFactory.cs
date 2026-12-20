using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CoreKit.FeatureFlags.Persistence;

/// <summary>Design-time factory; connection from process configuration only.</summary>
public sealed class FeatureFlagsDbContextFactory : IDesignTimeDbContextFactory<FeatureFlagsDbContext>
{
    public FeatureFlagsDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for FeatureFlags.");
        var options = new DbContextOptionsBuilder<FeatureFlagsDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(FeatureFlagsDbContext.MigrationsHistoryTable, FeatureFlagsDbContext.Schema));
        return new FeatureFlagsDbContext(options.Options);
    }
}
