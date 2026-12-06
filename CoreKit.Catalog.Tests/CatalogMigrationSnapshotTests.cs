using CoreKit.Catalog.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// What this protects: the committed Catalog migration snapshot stays faithful to
/// the live CatalogDbContext model (the DBA-6 guard every module carries), and the
/// schema backstops the Catalog rules depend on are present in BOTH models: the
/// partial unique index that makes a second default menu per store impossible,
/// the per-menu section-name unique, and the fail-closed tenant query filters on
/// the tenant-owned aggregates. The live model is read through IDesignTimeModel —
/// the read-optimized runtime model strips design-time metadata (D-070).
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class CatalogMigrationSnapshotTests
{
    [Fact]
    public void TheCommittedSnapshotMatchesTheLiveModel()
    {
        Assert.Equal(TableShape(BuildSnapshotModel()), TableShape(BuildLiveModel()));
    }

    [Fact]
    public void Menus_HaveThePartialUniqueDefaultIndex()
    {
        AssertDefaultIndex(BuildSnapshotModel());
        AssertDefaultIndex(BuildLiveModel());
    }

    private static void AssertDefaultIndex(IModel model)
    {
        var menu = model.FindEntityType("CoreKit.Catalog.Domain.CatalogMenu");
        Assert.NotNull(menu);
        var index = menu!.GetIndexes().SingleOrDefault(i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "StoreId" }));
        Assert.NotNull(index);
        Assert.Contains("IsDefault", index!.GetFilter(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sections_HaveThePerMenuNameUniqueIndex()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var section = model.FindEntityType("CoreKit.Catalog.Domain.CatalogMenuSection");
            Assert.NotNull(section);
            Assert.Contains(section!.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "MenuId", "Name" }));
        }
    }

    [Fact]
    public void MenuItems_HaveTheDuplicatePlacementBackstops()
    {
        // The duplicate rule (same product, same section — or same product twice
        // unsectioned) is arbitrated by two partial unique indexes, because NULL
        // section ids are distinct under a single unique index. Both must exist
        // in both models, with their filters.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var item = model.FindEntityType("CoreKit.Catalog.Domain.CatalogMenuItem");
            Assert.NotNull(item);
            var sectioned = item!.GetIndexes().SingleOrDefault(i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "MenuId", "ProductId", "SectionId" }));
            Assert.NotNull(sectioned);
            Assert.Contains("IS NOT NULL", sectioned!.GetFilter(), StringComparison.Ordinal);
            var unsectioned = item.GetIndexes().SingleOrDefault(i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "MenuId", "ProductId" })
                && i.GetFilter() is not null);
            Assert.NotNull(unsectioned);
            Assert.Contains("IS NULL", unsectioned!.GetFilter(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TenantOwnedAggregates_HaveFailClosedQueryFilters()
    {
        var model = BuildLiveModel();
        foreach (var entity in new[]
        {
            "CoreKit.Catalog.Domain.CatalogProduct",
            "CoreKit.Catalog.Domain.CatalogMenu",
            "CoreKit.Catalog.Domain.CatalogPublishedMenu",
            "CoreKit.Catalog.Domain.CatalogImportSession",
            "CoreKit.Catalog.Domain.CatalogAuditLog"
        })
        {
            var type = model.FindEntityType(entity);
            Assert.NotNull(type);
            Assert.NotEmpty(type!.GetDeclaredQueryFilters());
        }
        // Grandchildren carry NO filter by design (reached through filtered parents).
        foreach (var entity in new[]
        {
            "CoreKit.Catalog.Domain.CatalogMenuSection",
            "CoreKit.Catalog.Domain.CatalogMenuItem",
            "CoreKit.Catalog.Domain.CatalogProductVariant",
            "CoreKit.Catalog.Domain.CatalogModifierGroup",
            "CoreKit.Catalog.Domain.CatalogModifier",
            "CoreKit.Catalog.Domain.CatalogBranchItemOverride",
            "CoreKit.Catalog.Domain.CatalogMenuBranch",
            "CoreKit.Catalog.Domain.CatalogImportRow"
        })
        {
            var type = model.FindEntityType(entity);
            Assert.NotNull(type);
            Assert.Empty(type!.GetDeclaredQueryFilters());
        }
    }

    [Fact]
    public void Phase3_Uniques_AndTheSelectionRulesCheck_ArePresent()
    {
        // Phase 3 backstops: variant names unique per product, group names unique
        // per product, modifier names unique per group, one override per
        // (item, branch) — and the modifier selection rules restated as a check
        // constraint the service cannot bypass.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            AssertUnique(model, "CoreKit.Catalog.Domain.CatalogProductVariant", "ProductId", "Name");
            AssertUnique(model, "CoreKit.Catalog.Domain.CatalogModifierGroup", "ProductId", "Name");
            AssertUnique(model, "CoreKit.Catalog.Domain.CatalogModifier", "GroupId", "Name");
            AssertUnique(model, "CoreKit.Catalog.Domain.CatalogBranchItemOverride", "MenuItemId", "BranchId");

            var group = model.FindEntityType("CoreKit.Catalog.Domain.CatalogModifierGroup");
            Assert.NotNull(group);
            var check = group!.GetCheckConstraints()
                .SingleOrDefault(c => c.Name == "CK_CAT_ModifierGroups_SelectionRules");
            Assert.NotNull(check);
            Assert.Contains("MinSelections", check!.Sql, StringComparison.Ordinal);
            Assert.Contains("MaxSelections", check.Sql, StringComparison.Ordinal);
        }
    }

    private static void AssertUnique(IModel model, string entityName, params string[] properties)
    {
        var type = model.FindEntityType(entityName);
        Assert.NotNull(type);
        Assert.Contains(type!.GetIndexes(), i => i.IsUnique
            && i.Properties.Select(p => p.Name).SequenceEqual(properties));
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
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new CatalogDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new CatalogDbContext(options);
        // IDesignTimeModel: the full (non-read-optimized) model, which carries the
        // index filters and check metadata the runtime model strips (D-070).
        return db.GetService<IDesignTimeModel>().Model;
    }
}
