using System;
using System.IO;
using System.Linq;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// A-02 source pins (D-134), in the SweepOneSourcePinTests precedent —
/// wiring facts a unit suite cannot execute:
/// (A) MapStoreQrResolution exists in the Integration endpoint file, is
///     mapped in the Web pipeline beside MapStoreQrValidation, and its
///     endpoint is anonymous-only (AllowAnonymous on the resolve route,
///     which coexists with the table-QR routes);
/// (B) the strict rate-limit partition predicate covers /qr/table and
///     NOT /qr as a whole (so /qr/{token} falls into the generous
///     partition — 300/min IP-only for storeless routes since FQA-018);
/// (C) QRCoder's package reference lives in Dastarkhwan.Integration only —
///     no other production project references it (the module-boundary
///     matrix covers project references; this pins the PACKAGE).
/// </summary>
public sealed class StoreQrResolutionPinTests
{
    private static string ReadProduction(params string[] segments)
    {
        var path = Path.Combine(new[] { SolutionInventory.SolutionDir }.Concat(segments).ToArray());
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void The_store_qr_resolution_route_exists_anonymous_only_and_coexists_with_the_table_routes()
    {
        var endpoints = ReadProduction("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        Assert.Contains("MapStoreQrResolution", endpoints, StringComparison.Ordinal);
        Assert.Contains("MapGet(\"/qr/{token}\"", endpoints, StringComparison.Ordinal);
        // The resolve route's own registration chain is the anonymous one.
        var start = endpoints.IndexOf("MapGet(\"/qr/{token}\"", StringComparison.Ordinal);
        var chain = endpoints[start..];
        var chainEnd = chain.IndexOf("return app;", StringComparison.Ordinal);
        if (chainEnd > 0) chain = chain[..chainEnd];
        Assert.Contains(".AllowAnonymous()", chain, StringComparison.Ordinal);
        Assert.Contains("StorePublicPolicy", chain, StringComparison.Ordinal);
        // Coexistence: the table-QR plane's routes are still registered in
        // the same file — the literal "table" segment wins over {token} in
        // endpoint routing, and both surfaces stay live.
        Assert.Contains("MapPost(\"/qr/table/validate\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("\"/qr/table/orders\"", endpoints + ReadProduction(
            "Dastarkhwan.Integration", "Endpoints", "OrdersEndpointExtensions.cs"), StringComparison.Ordinal);

        var pipeline = ReadProduction("Dastarkhwan.Web", "Composition", "PipelineComposition.cs");
        Assert.Contains("app.MapStoreQrValidation();", pipeline, StringComparison.Ordinal);
        Assert.Contains("app.MapStoreQrResolution();", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void The_table_validate_success_projection_carries_the_branch_code()
    {
        // Overhaul 2026-12-10: without branchCode the guest page could only
        // fetch the store-context menu, whose prices/availability placement
        // (against the real branch) then contradicts. The code is already
        // public (every public branch URL carries it); ids stay out. The
        // executed happy path needs a seeded table QR, which the WebHttp
        // harness cannot create (no entitlements) — hence the source pin.
        var endpoints = ReadProduction("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        Assert.Contains("context.BranchCode", endpoints, StringComparison.Ordinal);
        Assert.Contains("string StoreSlug, string BranchCode", endpoints, StringComparison.Ordinal);
    }

    [Fact]
    public void The_table_policy_route_and_validate_terms_exposure_are_pinned_without_guids()
    {
        // Table/QR terms consent: validate appends the published-terms
        // exposure and POST /qr/table/policy serves the published text,
        // both off the token-resolved store only. The executed happy
        // paths live in Integration.Tests (TableQrPolicyEndpointTests);
        // this pin keeps the route + projection shape from drifting —
        // above all, no VersionId/internal Guid may enter either body.
        var endpoints = ReadProduction("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        Assert.Contains("MapPost(\"/qr/table/policy\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("bool HasPublishedOrderingTerms = false", endpoints, StringComparison.Ordinal);
        Assert.Contains("int? OrderingTermsVersion = null", endpoints, StringComparison.Ordinal);
        Assert.Contains("string? OrderingTermsContentSha256 = null", endpoints, StringComparison.Ordinal);
        Assert.Contains("bool HasPublishedPrivacyPolicy = false", endpoints, StringComparison.Ordinal);
        var start = endpoints.IndexOf("record TableQrPolicyResponse", StringComparison.Ordinal);
        Assert.True(start >= 0, "TableQrPolicyResponse is missing.");
        var declaration = endpoints[start..endpoints.IndexOf(");", start, StringComparison.Ordinal)];
        Assert.Contains("string Kind, int Version, string Content", declaration, StringComparison.Ordinal);
        Assert.DoesNotContain("Guid", declaration, StringComparison.Ordinal);
        Assert.DoesNotContain("VersionId", declaration, StringComparison.Ordinal);
    }

    [Fact]
    public void The_strict_rate_limit_partition_covers_qr_table_paths_only()
    {
        var endpoints = ReadProduction("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        // FQA-018: the predicate is the segment-array form inside
        // ResolveStorePublicPartition (segment-exact, case-insensitive;
        // behavioural coverage in StorePublicRateLimitPartitionTests).
        Assert.Contains("string.Equals(table, \"table\"", endpoints, StringComparison.Ordinal);
        Assert.Contains("StorePublicQrTablePermitLimit", endpoints, StringComparison.Ordinal);
        // The pre-A-02 whole-/qr predicate must not survive anywhere in the
        // limiter: /qr/{token} belongs to the generous partition (D-134).
        Assert.DoesNotContain("StartsWithSegments(\"/qr\")", endpoints, StringComparison.Ordinal);
    }

    [Fact]
    public void The_table_token_reaches_ordering_and_bill_surfaces_only()
    {
        // S-03 token scope: ResolveTableContextAsync is the one
        // credential entry point for a printed table QR. Its only
        // production callers may be the ordering+bill plane
        // (OrderService.TableSessions: placement, public bill,
        // validate state) and the validate/menu endpoints — never a
        // staff/management surface. A new caller fails this pin and
        // must justify the scope widening in review.
        var allowed = new[]
        {
            Path.Combine("CoreKit.Orders", "Services", "OrderService.TableSessions.cs"),
            Path.Combine("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs"),
            Path.Combine("CoreKit.Store", "Services", "StoreResolver.cs"),
            Path.Combine("CoreKit.Store.Contracts", "StoreContracts.cs"),
        };
        var offenders = Directory
            .EnumerateFiles(SolutionInventory.SolutionDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                           && !path.Contains("Tests", StringComparison.Ordinal)
                           && !path.Contains("Migrations", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("ResolveTableContextAsync", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(SolutionInventory.SolutionDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public void QrCoder_is_referenced_only_by_the_integration_project()
    {
        var offenders = Directory
            .EnumerateFiles(SolutionInventory.SolutionDir, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                           && !path.Contains("Tests", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("QRCoder", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(SolutionInventory.SolutionDir, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Dastarkhwan.Integration", "Dastarkhwan.Integration.csproj") }, offenders);
    }
}
