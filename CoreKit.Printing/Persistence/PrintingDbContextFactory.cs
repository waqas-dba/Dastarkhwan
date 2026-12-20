using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CoreKit.Printing.Persistence;

/// <summary>Design-time factory; connection from process configuration only.</summary>
public sealed class PrintingDbContextFactory : IDesignTimeDbContextFactory<PrintingDbContext>
{
    public PrintingDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running dotnet ef for Printing.");
        var options = new DbContextOptionsBuilder<PrintingDbContext>();
        options.UseNpgsql(connection, x => x.MigrationsHistoryTable(PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema));
        return new PrintingDbContext(options.Options);
    }
}
