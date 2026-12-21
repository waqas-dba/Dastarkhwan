using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CoreKit.Notifications.Persistence;

/// <summary>Design-time factory; connection from process configuration only.</summary>
public sealed class NotificationsDbContextFactory : IDesignTimeDbContextFactory<NotificationsDbContext>
{
    public NotificationsDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Notifications.");
        var options = new DbContextOptionsBuilder<NotificationsDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(
            NotificationsDbContext.MigrationsHistoryTable, NotificationsDbContext.Schema));
        return new NotificationsDbContext(options.Options);
    }
}
