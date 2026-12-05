using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// What this protects: the committed Subscription migration snapshot stays faithful to the
/// live SubscriptionDbContext model — the same guard Access and Tenant already carry (DBA-6).
/// Why it matters: Subscription has the most hand-written migration work in the repo
/// (including raw-SQL migrations), so snapshot drift here would silently rewrite what the
/// next migration scaffolds. The rule under test: every mapped table and column in the
/// snapshot equals the live model's, and the lifecycle sweep's range scans keep their
/// composite indexes in both models (DBA-11) — invoices by (Status, DueAtUtc) for the
/// overdue scan, subscriptions by (Status, GraceEndsAtUtc) for the PastDue legs of
/// SubscriptionLifecycleOperations.ProcessDueAsync.
/// </summary>
public sealed class MigrationSnapshotTests
{
    private const string InvoiceEntityName = "CoreKit.Subscription.Domain.SubscriptionInvoice";
    private const string SubscriptionEntityName = "CoreKit.Subscription.Domain.TenantSubscription";

    /// <summary>
    /// The committed snapshot is generated from the live model. If they drift, the next migration would
    /// contain changes nobody asked for (or miss the ones they did).
    /// </summary>
    [Fact]
    public void TheCommittedSnapshotMatchesTheLiveModel()
    {
        Assert.Equal(TableShape(BuildSnapshotModel()), TableShape(BuildLiveModel()));
    }

    [Fact]
    public void SubscriptionInvoice_HasLifecycleScanIndex_Status_DueAtUtc()
    {
        AssertCompositeIndex(BuildSnapshotModel(), InvoiceEntityName, "Status", "DueAtUtc");
        AssertCompositeIndex(BuildLiveModel(), InvoiceEntityName, "Status", "DueAtUtc");
    }

    [Fact]
    public void TenantSubscription_HasLifecycleScanIndex_Status_GraceEndsAtUtc()
    {
        AssertCompositeIndex(BuildSnapshotModel(), SubscriptionEntityName, "Status", "GraceEndsAtUtc");
        AssertCompositeIndex(BuildLiveModel(), SubscriptionEntityName, "Status", "GraceEndsAtUtc");
    }

    private static void AssertCompositeIndex(IModel model, string entityName, params string[] properties)
    {
        var entity = model.FindEntityType(entityName);
        Assert.NotNull(entity);

        var index = entity!.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(properties));

        Assert.NotNull(index);
        Assert.False(index!.IsUnique);
    }

    /// <summary>Every mapped table with its columns, independent of the database provider's store types.</summary>
    private static Dictionary<string, string[]> TableShape(IModel model)
        => model.GetEntityTypes()
            .Where(t => t.GetTableName() is not null)
            .ToDictionary(
                t => t.GetTableName()!,
                t => t.GetProperties()
                    .Select(p => p.GetColumnName()!)
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new SubscriptionDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new SubscriptionDbContext(options);
        return db.Model;
    }
}
