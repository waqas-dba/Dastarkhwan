using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// M4 (independent review 2026-12-14) source pin, following the
/// AnonymousSurfaceHardeningTests precedent: every QR issue/rotate route
/// that composes a payload URL must resolve/validate the payload base
/// (ResolveQrBaseUrl — which throws in Production when
/// PublicStorefront:BaseUrl is unset) BEFORE the issue-or-rotate service
/// call, because rotating kills the printed code already in use. A
/// missing production base must fail without touching the live code.
/// The WebHttp harness boots in Development (where the request-host
/// fallback applies), so the ordering is pinned at source level here;
/// the happy-path image/issue behaviour stays covered over HTTP in
/// StoreQrHttpTests.
/// </summary>
public sealed class QrBaseUrlOrderingTests
{
    private static string EndpointSource()
    {
        // AppContext.BaseDirectory is the test bin under vstest but the
        // runner's own folder under xunit.console — try the assembly
        // location and the working directory too.
        var starts = new[]
        {
            AppContext.BaseDirectory,
            Path.GetDirectoryName(typeof(QrBaseUrlOrderingTests).Assembly.Location),
            Directory.GetCurrentDirectory(),
        };
        foreach (var start in starts)
        {
            if (string.IsNullOrEmpty(start)) continue;
            var dir = new DirectoryInfo(start);
            while (dir is not null
                   && !(Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))
                        && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web"))))
                dir = dir.Parent;
            if (dir is not null)
                return File.ReadAllText(Path.Combine(
                    dir.FullName, "Dastarkhwan.Integration", "Endpoints",
                    "StoreEndpointExtensions.cs"));
        }
        Assert.Fail(
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return string.Empty; // unreachable; Assert.Fail throws
    }

    [Theory]
    // The three QR image routes (store / branch / table).
    [InlineData("group.MapPost(\"/qr/image\"", "IssueStoreQrAsync")]
    [InlineData("group.MapPost(\"/branches/{branchId:guid}/qr/image\"", "IssueBranchQrAsync")]
    [InlineData(
        "group.MapPost(\"/branches/{branchId:guid}/tables/{tableId:guid}/qr/image\"",
        "IssueTableQrAsync")]
    // The JSON issue routes compose the same payload — same discipline.
    [InlineData("group.MapPost(\"/qr\",", "IssueStoreQrAsync")]
    [InlineData("group.MapPost(\"/branches/{branchId:guid}/qr\",", "IssueBranchQrAsync")]
    public void Qr_issue_routes_validate_the_base_url_before_rotating(
        string routeMarker, string issueCall)
    {
        var source = EndpointSource();
        var routeStart = source.IndexOf(routeMarker, StringComparison.Ordinal);
        Assert.True(routeStart >= 0, $"Route not found: {routeMarker}");
        var handler = source[routeStart..];

        var resolveAt = handler.IndexOf("ResolveQrBaseUrl(http, options)", StringComparison.Ordinal);
        var issueAt = handler.IndexOf(issueCall, StringComparison.Ordinal);
        Assert.True(resolveAt >= 0, $"{routeMarker}: handler never resolves the QR base URL.");
        Assert.True(issueAt >= 0, $"{routeMarker}: handler never calls {issueCall}.");
        Assert.True(resolveAt < issueAt,
            $"{routeMarker}: ResolveQrBaseUrl must run before {issueCall} " +
            "(rotate-then-throw would kill the printed code in use).");
    }
}
