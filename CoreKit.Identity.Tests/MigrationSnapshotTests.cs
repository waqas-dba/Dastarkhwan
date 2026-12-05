using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.Identity.Tests;

/// <summary>
/// What this protects: the committed Identity migration snapshot stays faithful to the live
/// IdentityDbContext model, so the next hand-written migration is generated from the model
/// everyone thinks exists — the same guard Access and Tenant already carry (DBA-6).
/// Why it matters: Identity's migrations are hand-written and split across two folders
/// (DBA-8: the snapshot lives in CoreKit.Identity/Migrations/ while the newest migrations
/// live in Persistence/Migrations/), which makes silent snapshot drift easier here than
/// anywhere else. The rule under test: every mapped table and column in the snapshot equals
/// the live model's, and RefreshToken keeps the indexes its repository hot paths filter on —
/// the unique TokenHash, and the FamilyId index the family-wide reuse-detection probes and
/// revocations filter on (DBA-4, RefreshTokenRepository).
/// </summary>
public sealed class MigrationSnapshotTests
{
    private const string RefreshTokenEntityName = "CoreKit.Identity.Entities.RefreshToken";
    private const string AuditLogEntityName = "CoreKit.Identity.Entities.IdentityAuditLog";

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
    public void RefreshToken_HasIndexOnFamilyId()
    {
        AssertFamilyIdIndex(BuildSnapshotModel());
        AssertFamilyIdIndex(BuildLiveModel());
    }

    [Fact]
    public void RefreshToken_HasUniqueIndexOnTokenHash()
    {
        AssertTokenHashIndex(BuildSnapshotModel());
        AssertTokenHashIndex(BuildLiveModel());
    }

    /// <summary>
    /// SEC-4: the audit trail's forensic indexes — one account's history
    /// (UserId, CreatedAtUtc) and the whole trail in time order (CreatedAtUtc) —
    /// must exist in both the snapshot and the live model, or forensic queries
    /// scan the append-only table.
    /// </summary>
    [Fact]
    public void IdentityAuditLog_HasForensicIndexes()
    {
        AssertAuditLogIndexes(BuildSnapshotModel());
        AssertAuditLogIndexes(BuildLiveModel());
    }

    private static void AssertAuditLogIndexes(IModel model)
    {
        var audit = model.FindEntityType(AuditLogEntityName);
        Assert.NotNull(audit);
        Assert.Equal("Identity_AuditLogs", audit!.GetTableName());

        var byUser = audit.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "UserId", "CreatedAtUtc" }));
        Assert.NotNull(byUser);
        Assert.False(byUser!.IsUnique);
        Assert.Equal("IX_Identity_AuditLogs_UserId_CreatedAtUtc", byUser.GetDatabaseName());

        var byTime = audit.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "CreatedAtUtc" }));
        Assert.NotNull(byTime);
        Assert.False(byTime!.IsUnique);
        Assert.Equal("IX_Identity_AuditLogs_CreatedAtUtc", byTime.GetDatabaseName());
    }

    private static void AssertFamilyIdIndex(IModel model)
    {
        var token = model.FindEntityType(RefreshTokenEntityName);
        Assert.NotNull(token);

        var index = token!.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "FamilyId" }));

        Assert.NotNull(index);
        Assert.False(index!.IsUnique);
    }

    private static void AssertTokenHashIndex(IModel model)
    {
        var token = model.FindEntityType(RefreshTokenEntityName);
        Assert.NotNull(token);

        var index = token!.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TokenHash" }));

        Assert.NotNull(index);
        Assert.True(index!.IsUnique);
        Assert.Equal("UX_Identity_RefreshTokens_TokenHash", index.GetDatabaseName());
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
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new IdentityDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new IdentityDbContext(options);
        return db.Model;
    }
}
