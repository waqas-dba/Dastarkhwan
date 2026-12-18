using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// OB-05 verified-email gate extension — source pins (the
/// ErrorVocabularyConvergenceTests precedent) that the DB-checked
/// RequireVerifiedEmail filter (403 auth.email_not_confirmed) sits on
/// store creation, plan request/renewal/plan-change, payment submit,
/// employee create and member add — and NOT on exit paths (cancellation,
/// payment withdraw) or platform-provisioned subscription routes, which
/// must keep working for platform staff. The filter's own behaviour
/// (unverified → 403, verified → next) is the pre-existing onboarding
/// business gate, unchanged by OB-05.
/// </summary>
public sealed class VerifiedEmailGateExtensionTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static string ReadSource(params string[] segments)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot().FullName }.Concat(segments).ToArray()));

    /// <summary>The source segment from a route marker to the next route
    /// registration (or a bounded window), so a gate assertion binds to
    /// THAT route and not a neighbouring one.</summary>
    private static string RouteSegment(string source, string marker)
    {
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Route marker not found: {marker}");
        var next = source.IndexOf(".Map", start + marker.Length, StringComparison.Ordinal);
        var end = next < 0 ? Math.Min(source.Length, start + 1200) : next;
        return source[start..end];
    }

    [Fact]
    public void Store_creation_requires_a_verified_email()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        var segment = RouteSegment(source, "group.MapPost(\"/\", async (CreateStoreRequest");
        Assert.Contains("RequireVerifiedEmail()", segment, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("group.MapPost(\"/plans\", async (TenantPlanRequest")]
    [InlineData("group.MapPost(\"/renewals\"")]
    [InlineData("group.MapPost(\"/plan-change\"")]
    [InlineData("group.MapPost(\"/payments\", async (SubmitManualPaymentRequest")]
    public void Plan_and_payment_writes_require_a_verified_email(string marker)
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "SubscriptionEndpointExtensions.cs");
        Assert.Contains("RequireVerifiedEmail()", RouteSegment(source, marker), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("group.MapPost(\"/cancellation\"")]
    [InlineData("group.MapPost(\"/payments/{paymentId:guid}/withdraw\"")]
    public void Exit_paths_stay_ungated(string marker)
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "SubscriptionEndpointExtensions.cs");
        Assert.DoesNotContain("RequireVerifiedEmail()", RouteSegment(source, marker), StringComparison.Ordinal);
    }

    [Fact]
    public void Platform_subscription_routes_stay_ungated()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "SubscriptionEndpointExtensions.cs");
        var platformStart = source.IndexOf("MapPlatformSubscriptions", StringComparison.Ordinal);
        Assert.True(platformStart >= 0);
        Assert.DoesNotContain("RequireVerifiedEmail()",
            source[platformStart..], StringComparison.Ordinal);
    }

    [Fact]
    public void Employee_create_requires_a_verified_email()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "EmployeeEndpointExtensions.cs");
        var segment = RouteSegment(source, "group.MapPost(\"/\", CreateAsync)");
        Assert.Contains("RequireVerifiedEmail()", segment, StringComparison.Ordinal);
    }

    [Fact]
    public void Member_add_requires_a_verified_email()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "TenantEndpointExtensions.cs");
        var segment = RouteSegment(source, "members.MapPost(\"/\", async (");
        Assert.Contains("RequireVerifiedEmail()", segment, StringComparison.Ordinal);
    }

    [Fact]
    public void The_filter_itself_answers_403_email_not_confirmed_from_the_database()
    {
        var filter = ReadSource("Dastarkhwan.Integration", "Onboarding", "RequireVerifiedEmailExtensions.cs");
        Assert.Contains("GetCurrentUserAsync", filter, StringComparison.Ordinal);
        Assert.Contains("EmailNotConfirmed", filter, StringComparison.Ordinal);
        Assert.Contains("Status403Forbidden", filter, StringComparison.Ordinal);
    }
}
