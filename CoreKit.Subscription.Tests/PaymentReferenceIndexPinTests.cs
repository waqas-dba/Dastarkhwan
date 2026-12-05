using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// DBA-5 / D-055 pin: the payment-reference unique index is INTENTIONALLY migration-only.
/// Migration 20261204120000_AddPaymentReferenceUniqueIndex creates it with raw SQL —
/// a PostgreSQL partial unique index on the expressions (upper("Method"), upper("Reference"))
/// covering every row whose Status is not 'Rejected' (D-031). EF Core cannot model an
/// expression index, so the index must stay OUT of the EF model and the snapshot: modelling
/// it as a plain HasIndex would make the snapshot claim a different index and future
/// scaffolds would fight the raw-SQL one. These tests pin both halves of the arrangement —
/// the migration still carries the exact index definition, and neither the live model nor
/// the committed snapshot claims any (Method, Reference) index — so neither half can be
/// lost or "fixed" silently. (The index is PostgreSQL-only by construction; SQLite test
/// databases never have it, which is the documented residue recorded in D-055.)
/// </summary>
public sealed class PaymentReferenceIndexPinTests
{
    private const string ManualPaymentEntityName = "CoreKit.Subscription.Domain.ManualPayment";
    private const string IndexName = "UX_SUB_ManualPayments_Method_Reference";

    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Subscription"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    [Fact]
    public void TheMigration_StillCreatesTheExpressionUniqueIndex_WithTheRejectedExclusion()
    {
        var migrationPath = Path.Combine(
            RepoRoot().FullName,
            "CoreKit.Subscription", "Persistence", "Migrations",
            "20261204120000_AddPaymentReferenceUniqueIndex.cs");
        Assert.True(File.Exists(migrationPath), $"Migration file not found: {migrationPath}");

        var source = File.ReadAllText(migrationPath);
        Assert.Contains("CREATE UNIQUE INDEX", source, StringComparison.Ordinal);
        Assert.Contains(IndexName, source, StringComparison.Ordinal);
        // The quote-bearing fragments are asserted in the migration's LITERAL source
        // representation: the SQL lives inside a C# string literal in the migration,
        // so each of its double quotes appears in the file text escaped (\" in the
        // raw bytes). Asserting the unescaped SQL value instead searches for text
        // the file never contains — that mismatch, not any change to the migration,
        // is what CI run #175 caught (D-069). The fragments below therefore carry
        // the backslashes the file carries; the pinned content is unchanged: both
        // upper() expressions and the Rejected-exclusion predicate.
        Assert.Contains("upper(\\\"Method\\\")", source, StringComparison.Ordinal);
        Assert.Contains("upper(\\\"Reference\\\")", source, StringComparison.Ordinal);
        Assert.Contains("WHERE \\\"Status\\\" <> 'Rejected'", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheModel_IntentionallyHasNoMethodReferenceIndex()
    {
        AssertNoModelledReferenceIndex(BuildLiveModel());
        AssertNoModelledReferenceIndex(BuildSnapshotModel());
    }

    private static void AssertNoModelledReferenceIndex(IModel model)
    {
        var payment = model.FindEntityType(ManualPaymentEntityName);
        Assert.NotNull(payment);

        // No index may carry the migration-only index's name, and no index may cover
        // (Method, Reference) in any form — either would mean someone modelled the
        // expression index and the snapshot now disagrees with the database.
        Assert.DoesNotContain(payment!.GetIndexes(), i => i.GetDatabaseName() == IndexName);
        Assert.DoesNotContain(payment.GetIndexes(), i =>
            i.Properties.Select(p => p.Name).SequenceEqual(new[] { "Method", "Reference" }));
    }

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
