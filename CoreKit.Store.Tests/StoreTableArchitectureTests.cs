using CoreKit.Store.Domain;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-08 architecture pins (the ST-02/ST-06/ST-07 source-scan precedent):
/// (A) the QR entity can store ONLY a token hash — no raw-token property exists
///     for a future change to accidentally fill;
/// (B) the section/table/QR DbSets (no TenantId, no query filter) are touched
///     only by the two anchored files — the service, which reaches them through
///     a branch resolved inside the caller's tenant scope, and the resolver,
///     whose chain is established by the token itself;
/// (C) token generation happens in exactly one helper at its sanctioned
///     call sites, stable derivation (2027-01-02) only from the table-QR
///     service partial, and the hash only at its sanctioned sites —
///     token material has no other way to move;
/// (D) Integration consumes ITableContextResolver in exactly one place, the
///     deliberate anonymous validation endpoint (STR-SEC-017's grep-audit,
///     brought forward as in ST-06);
/// (E) the generic validation failure code exists in exactly one place, so no
///     second failure shape can grow beside it and split the oracle.
/// </summary>
public sealed class StoreTableArchitectureTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static IEnumerable<string> ProductionFiles(string projectDir)
        => Directory
            .EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void The_qr_entity_stores_only_a_token_hash()
    {
        var properties = typeof(BranchTableQr).GetProperties();
        Assert.Contains(properties, p => p.Name == "TokenHash");
        // No property may carry the raw token: anything named like a token that
        // is not the hash is a storage accident waiting to happen.
        var tokenLike = properties
            .Where(p => p.Name.Contains("Token", StringComparison.Ordinal) && p.Name != "TokenHash")
            .Select(p => p.Name)
            .ToArray();
        Assert.True(tokenLike.Length == 0,
            $"BranchTableQr must never gain a raw-token property: {string.Join(", ", tokenLike)}");
        // The only string columns are the hash and the closed revocation reason.
        var strings = properties.Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "RevocationReason", "TokenHash" }, strings);
    }

    [Fact]
    public void Section_table_and_qr_dbsets_are_touched_only_by_the_service_and_the_resolver()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var patterns = new[]
        {
            ".BranchSections", ".BranchTables", ".BranchTableQrs",
            "Set<BranchSection", "Set<BranchTable", "Set<BranchTableQr"
        };
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine("Persistence", "StoreDbContext.cs"),
            Path.Combine("Services", "StoreService.Tables.cs"),
            Path.Combine("Services", "StoreResolver.cs"),
            Path.Combine("Services", "StoreService.Purge.cs"), // F-04 tenant purge
            // OB-07 (2026-12-17 gaps stack): same StoreService partial class,
            // branch-scoped AnyAsync existence checks only (dine-in needs an
            // active table) on a branch already resolved in tenant scope.
            Path.Combine("Services", "StoreService.Channels.cs"),
            Path.Combine("Services", "StoreService.Completeness.cs"),
            // Business activity (2027-01-02): name-only enrichment read
            // (table/section names for audit rows), scoped to the
            // tenant's own branch ids; no QR set, no writes.
            Path.Combine("Services", "StoreActivityReader.cs")
        };
        var offenders = ProductionFiles(storeDir)
            .Where(path => patterns.Any(p => File.ReadAllText(path).Contains(p, StringComparison.Ordinal)))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"Section/table/QR DbSets accessed outside the anchored files: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Token_generation_and_hashing_have_exactly_their_sanctioned_call_sites()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var files = ProductionFiles(storeDir).ToArray();

        var rng = files
            .Where(path => File.ReadAllText(path).Contains("RandomNumberGenerator", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Services", "TableQrToken.cs") }, rng);

        // A-02 (D-134): the store/branch QR service partial joins the
        // sanctioned set — it reuses this same helper as-is (no rename, no
        // second helper), so generation gains exactly one call-site file
        // and hashing exactly one.
        var generate = files
            .Where(path => File.ReadAllText(path).Contains("TableQrToken.Generate", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .OrderBy(x => x)
            .ToArray();
        Assert.Equal(new[]
        {
            // Completion program (A5b): the custom-domain service partial
            // joins the sanctioned set — it reuses this same helper as-is
            // for the domain verification token (no second helper), so
            // generation and hashing each gain exactly one call-site file.
            // Stable QR (2027-01-02): StoreService.Tables.cs LEAVES the
            // random-generation set — table cards derive deterministically
            // (DeriveStable below), never from the CSPRNG.
            Path.Combine("Services", "StoreService.Domains.cs"),
            Path.Combine("Services", "StoreService.StoreQrs.cs")
        }, generate);

        // Stable derivation call sites: the helper definition plus the
        // table-QR service partial (print/issue/replace) — nowhere else,
        // so the derivation key has exactly one consumer surface.
        var derive = files
            .Where(path => File.ReadAllText(path).Contains("TableQrToken.DeriveStable", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .OrderBy(x => x)
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Services", "StoreService.Tables.cs") }, derive);

        var hash = files
            .Where(path => File.ReadAllText(path).Contains("TableQrToken.Hash", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .OrderBy(x => x)
            .ToArray();
        Assert.Equal(new[]
        {
            Path.Combine("Services", "StoreResolver.cs"),
            Path.Combine("Services", "StoreService.Domains.cs"),
            Path.Combine("Services", "StoreService.StoreQrs.cs"),
            Path.Combine("Services", "StoreService.Tables.cs")
        }, hash);
    }

    [Fact]
    public void Integration_consumes_the_table_context_resolver_only_in_the_validation_endpoint()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var consumers = ProductionFiles(integrationDir)
            .Where(path => File.ReadAllText(path).Contains("ITableContextResolver", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .ToArray();
        // Exactly one consumer: the anonymous validate endpoint (ST-08's
        // deliberate wiring point). Any second consumer is a new public surface
        // and must arrive as its own reviewed round, not a quiet addition.
        Assert.Equal(new[] { Path.Combine("Endpoints", "StoreEndpointExtensions.cs") }, consumers);
    }

    [Fact]
    public void The_generic_qr_failure_shape_exists_in_exactly_one_place()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var offenders = ProductionFiles(integrationDir)
            .Where(path => File.ReadAllText(path).Contains("store.qr_invalid", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Endpoints", "StoreEndpointExtensions.cs") }, offenders);
    }
}
