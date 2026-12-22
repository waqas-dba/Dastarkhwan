using System;
using System.IO;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// MVP fix stack (2026-12-22): the legacy multipart
/// POST /catalog/import endpoint accepted the merchant's original .csv
/// server-side, against the binding "browser-parsed, original spreadsheet
/// never uploaded" rule, and no client called it (the FE stages
/// structured JSON rows only). The route was removed; this pin fails if
/// an original-file upload route returns to the catalog surface, and
/// proves the structured-rows route that replaced it is still mapped.
/// </summary>
public sealed class CatalogImportSurfacePinTests
{
    private static string ReadCatalogEndpoints()
    {
        var path = Path.Combine(
            SolutionInventory.SolutionDir,
            "Dastarkhwan.Integration", "Endpoints", "CatalogEndpointExtensions.cs");
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void No_multipart_original_file_import_route_is_mapped()
    {
        var source = ReadCatalogEndpoints();

        // No bare POST /import route (the rows/session sub-routes are
        // "/import/rows", "/import/{sessionId:guid}/…" and stay).
        Assert.DoesNotContain("MapPost(\"/import\"", source, StringComparison.Ordinal);
        // No multipart form reading on the catalog surface at all.
        Assert.DoesNotContain("ReadFormAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("HasFormContentType", source, StringComparison.Ordinal);
        Assert.DoesNotContain("catalog.import_file_required", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Structured_rows_import_route_is_still_mapped()
    {
        var source = ReadCatalogEndpoints();

        Assert.Contains("MapPost(\"/import/rows\"", source, StringComparison.Ordinal);
        Assert.Contains("StageImportRowsAsync", source, StringComparison.Ordinal);
    }
}
