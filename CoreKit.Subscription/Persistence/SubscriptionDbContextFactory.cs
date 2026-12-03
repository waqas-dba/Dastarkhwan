using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Persistence;

/// <summary>Design-time factory reads its connection from process configuration and never stores credentials in source.</summary>
public sealed class SubscriptionDbContextFactory : IDesignTimeDbContextFactory<SubscriptionDbContext>
{
    public SubscriptionDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Subscription.");
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema));
        return new SubscriptionDbContext(options.Options);
    }
}
