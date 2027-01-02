using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Web.SharePreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Clean-address serving (2027-01-02), middleware level with scripted
/// resolver/profile fakes: free canonical /{slug}, old /s/{slug}/… 301
/// to the same clean page keeping query, alias 301 to current slug,
/// branch links 301 to the tenant address, custom-domain host root
/// canonical with /{slug}/… 301 to /…, former main address 301 to the
/// current main address, proved-not-main/unentitled host does not
/// open, reserved names pass through as platform pages, /t/{token}
/// unchanged, API calls untouched.
/// </summary>
public sealed class StorefrontRouteTests
{
    private sealed class FakeProfile : IStorePublicProfile
    {
        public Dictionary<string, StorePublicProfileDto> BySlug { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<StorePublicProfileDto?> GetPublicProfileAsync(
            string? slug, DateTime utcInstant, CancellationToken ct = default)
            => Task.FromResult(slug is not null && BySlug.TryGetValue(slug, out var p) ? p : null);

        public Task<PublicCustomerPolicyDto?> GetPublishedCustomerPolicyAsync(
            string? slug, CustomerPolicyKind kind, DateTime utcInstant,
            CancellationToken ct = default)
            => Task.FromResult<PublicCustomerPolicyDto?>(null);

        public Task<IReadOnlyList<StorePublicBranchDto>?> GetPublicBranchesAsync(
            string? slug, DateTime utcInstant, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StorePublicBranchDto>?>(null);

        public Task<StorePublicBranchDto?> GetPublicBranchAsync(
            string? slug, string? branchCode, DateTime utcInstant,
            CancellationToken ct = default)
            => Task.FromResult<StorePublicBranchDto?>(null);
    }

    private sealed class FakeDomainResolver : IStoreDomainResolver
    {
        public Dictionary<string, string> SlugByHost { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, StoreHostRedirect> RedirectByHost { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<string?> ResolveSlugByHostAsync(string? host, CancellationToken ct = default)
            => Task.FromResult(host is not null && SlugByHost.TryGetValue(host, out var s) ? s : null);

        public Task<StoreHostRedirect?> ResolveHostRedirectAsync(
            string? host, CancellationToken ct = default)
            => Task.FromResult(host is not null && RedirectByHost.TryGetValue(host, out var r) ? r : null);
    }

    private sealed class TestEnv : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "tests";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static StorePublicProfileDto Profile(string slug, string name) => new(
        slug, name, null, "Hot and fresh.", null, null, null,
        null, null, null, true, []);

    private sealed record Outcome(int Status, string? Location, string Body, bool PassedThrough);

    private async Task<Outcome> GetAsync(
        string host, string pathAndQuery,
        FakeProfile? profile = null, FakeDomainResolver? domains = null,
        bool xhr = false)
    {
        profile ??= new FakeProfile();
        if (!profile.BySlug.ContainsKey("thori-foods"))
            profile.BySlug["thori-foods"] = Profile("thori-foods", "Thori Foods");
        var services = new ServiceCollection()
            .AddSingleton<IStorePublicProfile>(profile)
            .AddSingleton<IStoreDomainResolver>(domains ?? new FakeDomainResolver())
            .AddSingleton(new PublicStorefrontOptions("https://dastarkhwan.pk"))
            .BuildServiceProvider();
        var passed = false;
        var middleware = new SharePreviewMiddleware(
            _ => { passed = true; return Task.CompletedTask; },
            new TestEnv(), NullLogger<SharePreviewMiddleware>.Instance);
        var http = new DefaultHttpContext { RequestServices = services };
        var uri = new Uri($"https://{host}{pathAndQuery}");
        http.Request.Method = "GET";
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Path = uri.AbsolutePath;
        http.Request.QueryString = new QueryString(uri.Query);
        http.Request.Headers.Accept = "text/html,application/xhtml+xml";
        if (xhr) http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        http.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(http);
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
        return new Outcome(http.Response.StatusCode,
            http.Response.Headers.Location.ToString() is { Length: > 0 } loc ? loc : null,
            body, passed);
    }

    [Theory]
    [InlineData("/s/thori-foods", "/thori-foods")]
    [InlineData("/s/thori-foods/checkout?from=share", "/thori-foods/checkout?from=share")]
    [InlineData("/s/thori-foods/menu", "/thori-foods/menu")]
    [InlineData("/s/thori-foods/contact", "/thori-foods/contact")]
    [InlineData("/s/thori-foods/order/A-123?x=1", "/thori-foods/order/A-123?x=1")]
    [InlineData("/s/thori-foods/privacy", "/thori-foods/privacy")]
    [InlineData("/s/thori-foods/policies/terms", "/thori-foods/ordering-terms")]
    public async Task Old_s_page_links_301_to_the_same_clean_page(string from, string to)
    {
        var outcome = await GetAsync("dastarkhwan.pk", from);
        Assert.Equal(301, outcome.Status);
        Assert.Equal(to, outcome.Location);
    }

    [Theory]
    [InlineData("/s/thori-foods/b/city-centre?from=qr")]
    [InlineData("/s/thori-foods/branches/city-centre")]
    [InlineData("/thori-foods/b/city-centre")]
    [InlineData("/thori-foods/branches/city-centre?from=qr")]
    public async Task Branch_links_301_to_the_tenant_address(string from)
    {
        var outcome = await GetAsync("dastarkhwan.pk", from);
        Assert.Equal(301, outcome.Status);
        Assert.StartsWith("/thori-foods", outcome.Location);
        Assert.DoesNotContain("city-centre", outcome.Location);
        if (from.Contains('?')) Assert.EndsWith("?from=qr", outcome.Location);
    }

    [Fact]
    public async Task Clean_free_address_serves_with_clean_canonical()
    {
        var outcome = await GetAsync("dastarkhwan.pk", "/thori-foods/menu");
        Assert.Equal(200, outcome.Status);
        Assert.Contains("Thori Foods", outcome.Body);
        Assert.Contains("https://dastarkhwan.pk/thori-foods", outcome.Body);
        Assert.DoesNotContain("/s/thori-foods", outcome.Body);
    }

    [Fact]
    public async Task Old_slug_alias_301s_to_current_slug_clean_page()
    {
        var profile = new FakeProfile();
        profile.BySlug["old-name"] = Profile("thori-foods", "Thori Foods");
        var outcome = await GetAsync("dastarkhwan.pk", "/old-name/checkout?x=1", profile);
        Assert.Equal(301, outcome.Status);
        Assert.Equal("/thori-foods/checkout?x=1", outcome.Location);

        var oldS = await GetAsync("dastarkhwan.pk", "/s/old-name/menu", profile);
        Assert.Equal("/thori-foods/menu", oldS.Location);
    }

    [Fact]
    public async Task Custom_domain_root_is_canonical_and_slug_segment_301s_away()
    {
        var domains = new FakeDomainResolver();
        domains.SlugByHost["www.thori-foods.pk"] = "thori-foods";

        var root = await GetAsync("www.thori-foods.pk", "/", domains: domains);
        Assert.Equal(200, root.Status);
        Assert.Contains("Thori Foods", root.Body);
        // Canonical is the host root — business name not repeated.
        Assert.Contains("https://www.thori-foods.pk/\"", root.Body);
        Assert.DoesNotContain("www.thori-foods.pk/thori-foods", root.Body);

        var menu = await GetAsync("www.thori-foods.pk", "/menu", domains: domains);
        Assert.Equal(200, menu.Status);
        Assert.Contains("Thori Foods", menu.Body);

        var slugMenu = await GetAsync(
            "www.thori-foods.pk", "/thori-foods/menu?x=1", domains: domains);
        Assert.Equal(301, slugMenu.Status);
        Assert.Equal("/menu?x=1", slugMenu.Location);

        var oldS = await GetAsync(
            "www.thori-foods.pk", "/s/thori-foods/checkout", domains: domains);
        Assert.Equal("/checkout", oldS.Location);

        var branch = await GetAsync(
            "www.thori-foods.pk", "/thori-foods/b/city-centre", domains: domains);
        Assert.Equal("/", branch.Location);
    }

    [Fact]
    public async Task Custom_domain_never_resolves_another_tenant_slug()
    {
        var profile = new FakeProfile();
        profile.BySlug["other-shop"] = Profile("other-shop", "Other Shop");
        var domains = new FakeDomainResolver();
        domains.SlugByHost["www.thori-foods.pk"] = "thori-foods";

        var outcome = await GetAsync(
            "www.thori-foods.pk", "/other-shop/menu", profile, domains);
        Assert.Equal(200, outcome.Status);
        Assert.DoesNotContain("Other Shop", outcome.Body);
        Assert.DoesNotContain("Thori Foods — order online", outcome.Body);
    }

    [Fact]
    public async Task Former_main_address_301s_to_current_main_address()
    {
        var domains = new FakeDomainResolver();
        domains.RedirectByHost["old.thori-foods.pk"] =
            new StoreHostRedirect("thori-foods", "www.thori-foods.pk");

        var outcome = await GetAsync(
            "old.thori-foods.pk", "/thori-foods/menu?x=1", domains: domains);
        Assert.Equal(301, outcome.Status);
        Assert.Equal("https://www.thori-foods.pk/menu?x=1", outcome.Location);

        var root = await GetAsync("old.thori-foods.pk", "/", domains: domains);
        Assert.Equal("https://www.thori-foods.pk/", root.Location);
    }

    [Fact]
    public async Task Former_main_without_current_main_301s_to_free_address()
    {
        var domains = new FakeDomainResolver();
        domains.RedirectByHost["old.thori-foods.pk"] =
            new StoreHostRedirect("thori-foods", null);
        var outcome = await GetAsync(
            "old.thori-foods.pk", "/checkout", domains: domains);
        Assert.Equal("https://dastarkhwan.pk/thori-foods/checkout", outcome.Location);
    }

    [Fact]
    public async Task Proved_not_main_or_unentitled_host_does_not_open()
    {
        // Resolver answers null for both legs (pinned in StoreDomainTests):
        // the root passes through to the platform/FE, no shop shell.
        var outcome = await GetAsync("www.thori-foods.pk", "/");
        Assert.True(outcome.PassedThrough);
        Assert.DoesNotContain("Thori Foods", outcome.Body);
    }

    [Theory]
    [InlineData("/app")]
    [InlineData("/platform")]
    [InlineData("/login")]
    [InlineData("/pricing")]
    [InlineData("/features")]
    [InlineData("/contact")]
    [InlineData("/privacy")]
    [InlineData("/terms")]
    [InlineData("/s/pricing")]
    public async Task Reserved_names_are_platform_pages_never_shops(string path)
    {
        var outcome = await GetAsync("dastarkhwan.pk", path);
        Assert.True(outcome.PassedThrough, path);
    }

    [Fact]
    public async Task Table_link_unchanged_and_api_calls_untouched()
    {
        var table = await GetAsync("dastarkhwan.pk", "/t/some-token");
        Assert.Equal(200, table.Status);
        Assert.Contains("Order at your table", table.Body);
        Assert.DoesNotContain("some-token", table.Body);

        var api = await GetAsync("dastarkhwan.pk", "/s/thori-foods", xhr: true);
        Assert.True(api.PassedThrough);
    }
}
