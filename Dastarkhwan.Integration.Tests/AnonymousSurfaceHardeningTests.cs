using Dastarkhwan.Integration.Endpoints;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Theme D (anonymous-surface hardening) source pins — Deep Independent
/// Review 2026-12-05 findings API-1, SEC-7 and QA-6. These follow the
/// ST-08/ST-09 source-scan precedent (CoreKit.Store.Tests): the suites pin
/// the endpoint-mapping and composition SOURCE, because executed HTTP-level
/// coverage of the anonymous surface is a separate theme and must not be
/// faked here. Each pin fails if the hardening is removed or a second,
/// divergent mechanism grows beside the settled one.
/// </summary>
public sealed class AnonymousSurfaceHardeningTests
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

    private static string Region(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        var end = source.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start,
            $"Region markers not found in the expected shape: '{startMarker}' .. '{endMarker}'.");
        return source[start..end];
    }

    [Fact]
    public void Api1_the_anonymous_plans_route_carries_the_shared_public_rate_limit_policy()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "SubscriptionEndpointExtensions.cs");

        // The plans statement in MapSubscription (up to the next route): it is
        // anonymous AND rate-limited by the one shared public policy — the
        // StoreEndpointExtensions.StorePublicPolicy constant, never a literal
        // or a second policy name invented for this route.
        var plans = Region(source, "group.MapGet(\"/plans\"", "group.MapGet(\"/current\"");
        Assert.Contains(".AllowAnonymous()", plans, StringComparison.Ordinal);
        Assert.Contains(".RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy)",
            plans, StringComparison.Ordinal);

        // And it remains the ONLY anonymous route in the tenant subscription
        // surface: a future AllowAnonymous added here without the same
        // treatment trips this pin and forces the API-1 audit to be redone.
        var mapSubscription = Region(source,
            "public static IEndpointRouteBuilder MapSubscription", "MapPlatformSubscriptions");
        Assert.Equal(1, mapSubscription.Split(".AllowAnonymous()").Length - 1);
        Assert.Equal(1, mapSubscription.Split("RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy)").Length - 1);
    }

    [Fact]
    public void Api1_the_shared_public_policy_is_the_settled_store_public_registration()
    {
        // The policy the plans route names must resolve to the existing
        // registration: fixed window via the FQA-018 partition decision —
        // 300/min on the generous partition, keyed by store+IP where the
        // route names a store and IP-only where it does not (plans has
        // no store, and neither stricter partition applies to a
        // /subscription path). The credential (30/min/IP) and table-QR
        // (120/min/IP) limits are pinned at their unchanged values; the
        // partition behaviour itself is covered behaviourally by
        // StorePublicRateLimitPartitionTests.
        Assert.Equal("store.public", StoreEndpointExtensions.StorePublicPolicy);
        Assert.Equal(300, StoreEndpointExtensions.StorePublicGenerousPermitLimit);
        Assert.Equal(30, StoreEndpointExtensions.StorePublicOrderCredentialPermitLimit);
        Assert.Equal(120, StoreEndpointExtensions.StorePublicQrTablePermitLimit);
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        var registration = Region(source, "AddStorePublicRateLimiting", "private static IResult ToHttp");
        Assert.Contains("limiter.AddPolicy(StorePublicPolicy", registration, StringComparison.Ordinal);
        Assert.Contains("ResolveStorePublicPartition(", registration, StringComparison.Ordinal);
        Assert.Contains("PermitLimit = permitLimit", registration, StringComparison.Ordinal);
        Assert.Contains("Window = TimeSpan.FromMinutes(1)", registration, StringComparison.Ordinal);
        Assert.Contains("QueueLimit = 0", registration, StringComparison.Ordinal);
        Assert.Contains("httpContext.Connection.RemoteIpAddress", registration, StringComparison.Ordinal);
    }

    [Fact]
    public void Fqa020_null_trim_applies_to_public_menu_responses_only()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");

        // The trim is WhenWritingNull and only that: WhenWritingDefault
        // would also drop isAvailable=false / 0 prices, which are real
        // values that must ship.
        Assert.Contains("DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull",
            source, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonIgnoreCondition.WhenWritingDefault", source, StringComparison.Ordinal);

        // Exactly the two GET menu routes serialize through the trimmed
        // options via Revalidatable (so the ETag hashes the trimmed
        // body), and the table-token menu POST serializes trimmed
        // directly. Profile, policies, branches and the host-resolved
        // profile keep the untrimmed options — null-vs-absent carries
        // meaning there (e.g. deliveryZones) — hence four plain
        // Revalidatable(http, result) call sites remain.
        Assert.Equal(2, source.Split("Revalidatable(http, result, PublicMenuJsonOptions)").Length - 1);
        Assert.Equal(1, source.Split("JsonSerializer.Serialize(result, PublicMenuJsonOptions)").Length - 1);
        Assert.Equal(4, source.Split("Revalidatable(http, result)").Length - 1);
    }

    [Fact]
    public void Sec7_the_qr_validate_handler_sets_no_store_before_every_return_path()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");
        // MapStoreQrValidation now maps THREE table-token handlers —
        // /qr/table/validate, (2026-12-16) /qr/table/menu and
        // /qr/table/policy (table/QR terms consent) — each with
        // its own NoStore(http); at the top. Pin each handler's region
        // separately: the validate region ends where the menu route
        // begins, and the menu region ends at the full MapStorefront
        // signature (the bare name "MapStorefront" also appears in doc
        // comments before the method itself).
        var handler = Region(source, "MapStoreQrValidation",
            "app.MapPost(\"/qr/table/menu\"");

        // NoStore(http) is called exactly once, at the top of the handler:
        // its position precedes the first failure return AND the success
        // return, so the header rides both paths (and every early return
        // between them) — the /s handlers' discipline, mirrored.
        Assert.Equal(1, handler.Split("NoStore(http);").Length - 1);
        var noStoreAt = handler.IndexOf("NoStore(http);", StringComparison.Ordinal);
        Assert.True(noStoreAt < handler.IndexOf("QrInvalid()", StringComparison.Ordinal),
            "NoStore(http) must precede the first QrInvalid() return.");
        Assert.True(noStoreAt < handler.IndexOf("Results.Ok", StringComparison.Ordinal),
            "NoStore(http) must precede the success return.");

        // The menu handler carries the identical discipline: exactly one
        // NoStore(http);, before its first failure and success returns.
        // (FQA-020: the success return is Results.Content with the
        // null-trimmed menu serialization, no longer Results.Ok.)
        var menuHandler = Region(source, "app.MapPost(\"/qr/table/menu\"",
            "app.MapPost(\"/qr/table/policy\"");
        Assert.Equal(1, menuHandler.Split("NoStore(http);").Length - 1);
        var menuNoStoreAt = menuHandler.IndexOf("NoStore(http);", StringComparison.Ordinal);
        Assert.True(menuNoStoreAt < menuHandler.IndexOf("QrInvalid()", StringComparison.Ordinal),
            "Menu handler: NoStore(http) must precede the first QrInvalid() return.");
        Assert.True(menuNoStoreAt < menuHandler.IndexOf("Results.Content", StringComparison.Ordinal),
            "Menu handler: NoStore(http) must precede the success return.");

        // The policy handler carries the identical discipline, plus the
        // shared rate-limit policy on its registration chain.
        var policyHandler = Region(source, "app.MapPost(\"/qr/table/policy\"",
            "public static IEndpointRouteBuilder MapStorefront");
        Assert.Equal(1, policyHandler.Split("NoStore(http);").Length - 1);
        var policyNoStoreAt = policyHandler.IndexOf("NoStore(http);", StringComparison.Ordinal);
        Assert.True(policyNoStoreAt < policyHandler.IndexOf("QrInvalid()", StringComparison.Ordinal),
            "Policy handler: NoStore(http) must precede the first QrInvalid() return.");
        Assert.True(policyNoStoreAt < policyHandler.IndexOf("Results.Ok", StringComparison.Ordinal),
            "Policy handler: NoStore(http) must precede the success return.");
        Assert.Contains(".AllowAnonymous().RequireRateLimiting(StorePublicPolicy)",
            policyHandler, StringComparison.Ordinal);

        // The helper itself still pins the exact header value.
        Assert.Contains("http.Response.Headers.CacheControl = \"no-store\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Qa6_readiness_probes_every_context_startup_migrates()
    {
        var pipeline = ReadSource("Dastarkhwan.Web", "Composition", "PipelineComposition.cs");
        var health = Region(pipeline, "MapHealthEndpoints", "UseCoreKitPipeline");

        // The six contexts startup migrates (StartupComposition) are the
        // six readiness probes — same cached, concurrent, fail-closed
        // shape; adding a seventh migrated context without a probe (or
        // dropping one) trips this pin. (Catalog joined as the sixth in
        // D-076; the pin's assertions are Contains-only, so the context
        // lists here must be extended in the same change that adds a
        // context — as this one was.)
        foreach (var probe in new[]
                 {
                     "identity.Database.CanConnectAsync",
                     "tenant.Database.CanConnectAsync",
                     "access.Database.CanConnectAsync",
                     "subscription.Database.CanConnectAsync",
                     "store.Database.CanConnectAsync",
                     "catalog.Database.CanConnectAsync"
                 })
            Assert.Contains(probe, health, StringComparison.Ordinal);
        Assert.Contains("StoreDbContext store", health, StringComparison.Ordinal);
        Assert.Contains("CatalogDbContext catalog", health, StringComparison.Ordinal);

        var startup = ReadSource("Dastarkhwan.Web", "Composition", "StartupComposition.cs");
        foreach (var context in new[]
                 {
                     "IdentityDbContext", "TenantDbContext", "AccessDbContext",
                     "SubscriptionDbContext", "StoreDbContext", "CatalogDbContext"
                 })
            Assert.Contains($"GetRequiredService<{context}>()", startup, StringComparison.Ordinal);
    }
}
