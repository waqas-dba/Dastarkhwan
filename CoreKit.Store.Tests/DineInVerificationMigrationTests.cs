using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// Regression pin (owner database, 2026-12-17): migration
/// 20261216210000_AddBranchDineInVerification aborted startup with
/// Postgres 23502 because legacy BranchTables rows carried a NULL
/// Name — btrim(NULL) is NULL, so the NormalizedName backfill left
/// NULLs and SET NOT NULL failed. The migration must repair
/// NULL/blank names to a deterministic unique fallback for BOTH
/// tables and sections BEFORE the backfill, treat a blank
/// NormalizedName from a partial run like NULL, and keep failing
/// loudly on genuine duplicate names. Current write validation
/// already requires a non-blank name (ValidateTable/ValidateSection),
/// so no new row can recreate the legacy state.
/// </summary>
public sealed class DineInVerificationMigrationTests
{
    private static string MigrationSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        var path = Path.Combine(dir!.FullName, "CoreKit.Store", "Persistence", "Migrations",
            "20261216210000_AddBranchDineInVerification.cs");
        Assert.True(File.Exists(path), $"Migration not found at '{path}'.");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Null_or_blank_names_are_repaired_before_the_normalized_name_backfill()
    {
        var source = MigrationSource();

        var sectionRepair = source.IndexOf(
            "UPDATE store.\\\"STO_BranchSections\\\" SET \\\"Name\\\" = 'Section '",
            StringComparison.Ordinal);
        var tableRepair = source.IndexOf(
            "UPDATE store.\\\"STO_BranchTables\\\" SET \\\"Name\\\" = 'Table '",
            StringComparison.Ordinal);
        var backfill = source.IndexOf(
            "SET \\\"NormalizedName\\\" = upper(regexp_replace",
            StringComparison.Ordinal);
        var setNotNull = source.IndexOf(
            "ALTER COLUMN \\\"NormalizedName\\\" SET NOT NULL",
            StringComparison.Ordinal);

        Assert.True(sectionRepair >= 0, "Section NULL/blank name repair is missing.");
        Assert.True(tableRepair >= 0, "Table NULL/blank name repair is missing.");
        Assert.True(backfill > sectionRepair && backfill > tableRepair,
            "Name repair must run before the NormalizedName backfill.");
        Assert.True(setNotNull > backfill,
            "SET NOT NULL must run after the backfill.");

        // Both repairs cover NULL and blank, and a blank NormalizedName
        // left by a partial earlier run is recomputed, not kept.
        Assert.Contains("\\\"Name\\\" IS NULL OR btrim(\\\"Name\\\") = ''", source);
        Assert.Contains(
            "\\\"NormalizedName\\\" IS NULL OR btrim(\\\"NormalizedName\\\") = ''", source);

        // Genuine duplicates still fail loudly; nothing is merged.
        Assert.Contains("NormalizedName conflicts must be renamed", source);
    }
}
