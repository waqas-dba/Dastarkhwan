using System.Net;
using CoreKit.Store.Contracts;
using Dastarkhwan.Web.SharePreview;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// D-144 link previews + clean-address serving (2027-01-02): shared
/// shop/table links carry Open Graph + Twitter tags for
/// WhatsApp/Facebook/X crawlers (which run no JS) at the clean
/// /{slug} address, old /s/{slug}/… and branch page links 301 to the
/// tenant address, while API calls keep receiving JSON untouched.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class SharePreviewTests
{
    private readonly WebHttpFixture _fx;

    public SharePreviewTests(WebHttpFixture fx) => _fx = fx;

    private async Task<(HttpStatusCode Status, string ContentType, string Body)> GetAsync(
        string path, string? userAgent = null, string? accept = null, bool xhr = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (userAgent is not null)
            request.Headers.UserAgent.ParseAdd(userAgent);
        if (accept is not null)
            request.Headers.Accept.ParseAdd(accept);
        if (xhr)
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        using var response = await _fx.Host.Client.SendAsync(request);
        return (response.StatusCode,
            response.Content.Headers.ContentType?.MediaType ?? string.Empty,
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WhatsApp_crawler_gets_store_preview_tags()
    {
        var (status, contentType, body) = await GetAsync(
            $"/{WebHttpSeed.PublicSlug}", userAgent: "WhatsApp/2.23.20.0 A");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("text/html", contentType);
        Assert.Contains($"<title>{WebHttpSeed.TenantABusinessName} — order online</title>", body);
        Assert.Contains($"property=\"og:title\" content=\"{WebHttpSeed.TenantABusinessName} — order online\"", body);
        Assert.Contains("property=\"og:description\"", body);
        // No cover/logo on the seeded store: branded default, absolute URL.
        Assert.Contains("property=\"og:image\" content=\"http://localhost:", body);
        Assert.Contains("/og-default.png\"", body);
        Assert.Contains($"property=\"og:url\" content=\"http://localhost:", body);
        Assert.Contains($"/{WebHttpSeed.PublicSlug}\"", body);
        Assert.DoesNotContain($"/s/{WebHttpSeed.PublicSlug}", body);
        Assert.Contains("property=\"og:type\" content=\"website\"", body);
        Assert.Contains("name=\"twitter:card\" content=\"summary_large_image\"", body);
        Assert.Contains("name=\"twitter:image\"", body);
    }

    [Fact]
    public async Task Browser_navigation_gets_preview_html_but_api_call_gets_json()
    {
        var (_, browserType, _) = await GetAsync(
            $"/{WebHttpSeed.PublicSlug}", accept: "text/html,application/xhtml+xml");
        Assert.Equal("text/html", browserType);

        // Old /s/{slug}/… page link: 301 to the same clean page, query kept.
        using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = _fx.Host.Client.BaseAddress
        };
        using var oldNav = new HttpRequestMessage(HttpMethod.Get,
            $"/s/{WebHttpSeed.PublicSlug}/checkout?from=share");
        oldNav.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        using var oldResponse = await noRedirect.SendAsync(oldNav);
        Assert.Equal(HttpStatusCode.MovedPermanently, oldResponse.StatusCode);
        Assert.Equal($"/{WebHttpSeed.PublicSlug}/checkout?from=share",
            oldResponse.Headers.Location?.OriginalString);

        // The SPA's fetch shape: X-Requested-With, no HTML Accept.
        var (apiStatus, apiType, apiBody) = await GetAsync(
            $"/s/{WebHttpSeed.PublicSlug}", xhr: true);
        Assert.Equal(HttpStatusCode.OK, apiStatus);
        Assert.Equal("application/json", apiType);
        Assert.Contains(WebHttpSeed.PublicSlug, apiBody);

        // A plain non-crawler client (curl default) also keeps JSON.
        var (_, plainType, _) = await GetAsync($"/s/{WebHttpSeed.PublicSlug}");
        Assert.Equal("application/json", plainType);
    }

    [Fact]
    public async Task Branch_link_navigation_redirects_to_the_tenant_address_and_api_is_gone()
    {
        // No branch links (2027-01-02): printed branch QRs (and shared
        // links) land on /s/{slug}/branches/{code} — a navigation 301s
        // to the ONE tenant address for branch choice inside.
        using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = _fx.Host.Client.BaseAddress
        };
        using var nav = new HttpRequestMessage(HttpMethod.Get,
            $"/s/{WebHttpSeed.PublicSlug}/branches/main");
        nav.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        using var navResponse = await noRedirect.SendAsync(nav);
        Assert.Equal(HttpStatusCode.MovedPermanently, navResponse.StatusCode);
        Assert.Equal($"/{WebHttpSeed.PublicSlug}",
            navResponse.Headers.Location?.OriginalString);

        // Q-17 (L12-09): the single-branch JSON endpoint was removed
        // (no FE consumer); an API client now gets a plain 404 while
        // the navigation redirect above keeps printed QRs landing.
        var (apiStatus, _, _) = await GetAsync(
            $"/s/{WebHttpSeed.PublicSlug}/branches/main", xhr: true);
        Assert.Equal(HttpStatusCode.NotFound, apiStatus);
    }

    [Fact]
    public async Task Unknown_and_draft_stores_get_indistinguishable_brand_preview()
    {
        foreach (var slug in new[] { WebHttpSeed.UnknownSlug, WebHttpSeed.DraftSlug })
        {
            var (status, contentType, body) = await GetAsync(
                $"/{slug}", userAgent: "facebookexternalhit/1.1");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("text/html", contentType);
            Assert.Contains("Dastarkhwan — online ordering for restaurants", body);
            Assert.DoesNotContain(WebHttpSeed.TenantBBusinessName, body);
        }
    }

    [Fact]
    public async Task Table_link_preview_is_generic_and_never_resolves_the_token()
    {
        var (status, _, body) = await GetAsync(
            "/t/some-table-token", userAgent: "Twitterbot/1.0");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Order at your table", body);
        Assert.DoesNotContain(WebHttpSeed.TenantABusinessName, body);
    }

    [Fact]
    public async Task Policy_page_preview_is_generic_when_unpublished()
    {
        // The seeded store has published no customer policies: policy
        // share links get the generic brand preview, never shop policy
        // titles or draft content.
        foreach (var page in new[] { "privacy", "ordering-terms" })
        {
            var (status, contentType, body) = await GetAsync(
                $"/{WebHttpSeed.PublicSlug}/{page}", userAgent: "WhatsApp/2.23.20.0 A");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("text/html", contentType);
            Assert.Contains("Dastarkhwan — online ordering for restaurants", body);
            Assert.DoesNotContain("Privacy Policy —", body);
            Assert.DoesNotContain("Ordering Terms —", body);
        }
    }

    [Fact]
    public void Builder_prefers_cover_then_logo_and_absolutizes_relative_media()
    {
        var profile = new StorePublicProfileDto(
            "pizza-hut", "Pizza Hut", null, "Hot and fresh.", null,
            "/media/files/logo.png", "/media/files/cover.jpg",
            null, null, null, true, []);
        var tags = SharePreviewTagBuilder.ForStore(
            profile, null, "https://dastarkhwan.example", "/pizza-hut");
        Assert.Equal("Pizza Hut — order online", tags.Title);
        Assert.Equal("Hot and fresh.", tags.Description);
        Assert.Equal("https://dastarkhwan.example/media/files/cover.jpg", tags.ImageUrl);
        Assert.Equal("https://dastarkhwan.example/pizza-hut", tags.PageUrl);

        var logoOnly = profile with { CoverUrl = null };
        Assert.Equal(
            "https://dastarkhwan.example/media/files/logo.png",
            SharePreviewTagBuilder.ForStore(logoOnly, null, "https://dastarkhwan.example", "/pizza-hut").ImageUrl);
    }

    [Fact]
    public void Builder_names_the_branch_and_falls_back_to_a_plain_description()
    {
        var branch = new StorePublicBranchDto(
            "City Branch", "city", false,
            new StoreBranchAddressDto("PK", null, null, "Muzaffarabad", null, null, null, null, null),
            null, null, null, null,
            new StorePublicAvailabilityDto(true, [], null, null),
            new StorePublicChannelsDto(false, true, false, true));
        var profile = new StorePublicProfileDto(
            "pizza-hut", "Pizza Hut", null, null, null, null, null,
            null, null, null, true, [branch]);
        var tags = SharePreviewTagBuilder.ForStore(
            profile, branch, "https://dastarkhwan.example", "/pizza-hut");
        Assert.Equal("Pizza Hut (City Branch) — order online", tags.Title);
        Assert.Equal("See the menu and order from Pizza Hut in Muzaffarabad.", tags.Description);
        Assert.Equal("https://dastarkhwan.example/og-default.png", tags.ImageUrl);
    }

    [Fact]
    public void Builder_canonicalizes_alias_and_emits_restaurant_json_ld()
    {
        var branch = new StorePublicBranchDto(
            "City Branch", "city", true,
            new StoreBranchAddressDto("PK", "AJK", "Muzaffarabad", "Muzaffarabad", null, "Main Road", null, null, "13100"),
            34.37m, 73.47m, "+923001234567", null,
            new StorePublicAvailabilityDto(true, [], null, null),
            new StorePublicChannelsDto(false, true, false, true));
        var profile = new StorePublicProfileDto(
            "pizza-hut", "Pizza </script>Hut", null, "Hot and fresh.", null, null, null,
            "+923009999999", null, null, true, [branch]);
        // Reached via an old alias slug: canonical + og:url name the current slug.
        var tags = SharePreviewTagBuilder.ForStore(
            profile, null, "https://dastarkhwan.example", "/old-pizza-name");
        Assert.Equal("https://dastarkhwan.example/pizza-hut", tags.PageUrl);
        Assert.NotNull(tags.JsonLd);
        Assert.Contains("\"@type\":\"Restaurant\"", tags.JsonLd);
        Assert.Contains("\"addressLocality\":\"Muzaffarabad\"", tags.JsonLd);
        Assert.Contains("\"telephone\":\"+923001234567\"", tags.JsonLd);
        Assert.DoesNotContain("</script>", tags.JsonLd);
        var block = SharePreviewTagBuilder.RenderMetaBlock(tags);
        Assert.Contains("<link rel=\"canonical\" href=\"https://dastarkhwan.example/pizza-hut\" />", block);
        Assert.Contains("application/ld+json", block);
        // Brand/table previews stay generic: no structured data.
        Assert.Null(SharePreviewTagBuilder.Brand("https://x.example", "/").JsonLd);
        Assert.Null(SharePreviewTagBuilder.Table("https://x.example", "/t/abc").JsonLd);
        // The raw table token is never echoed into og:url (2026-12-16).
        Assert.Equal("https://x.example/t/",
            SharePreviewTagBuilder.Table("https://x.example", "/t/abc").PageUrl);
    }

    [Fact]
    public void Builder_favicon_comes_from_logo_hidden_cover_stays_hidden_and_socials_join_json_ld()
    {
        var profile = new StorePublicProfileDto(
            "pizza-hut", "Pizza Hut", null, "Hot and fresh.", null,
            "/media/files/logo.png", "/media/files/cover.jpg",
            null, null, null, true, [],
            Email: "hello@pizza.example",
            FacebookUrl: "https://www.facebook.com/pizzahut",
            ShowCover: false);
        var tags = SharePreviewTagBuilder.ForStore(
            profile, null, "https://dastarkhwan.example", "/pizza-hut");
        // Favicon is the logo, absolute; the hidden cover is not the
        // share image either.
        Assert.Equal("https://dastarkhwan.example/media/files/logo.png", tags.FaviconUrl);
        Assert.Equal("https://dastarkhwan.example/media/files/logo.png", tags.ImageUrl);
        Assert.Contains("\"sameAs\":[\"https://www.facebook.com/pizzahut\"]", tags.JsonLd);
        Assert.Contains("\"email\":\"hello@pizza.example\"", tags.JsonLd);
        var block = SharePreviewTagBuilder.RenderMetaBlock(tags);
        Assert.Contains(
            "<link rel=\"icon\" href=\"https://dastarkhwan.example/media/files/logo.png\" />", block);

        // Shell injection replaces the platform favicon with the shop's.
        var shell = "<html><head><title>Dastarkhwan</title>" +
                    "<link rel=\"icon\" href=\"/favicon.ico\" /></head><body></body></html>";
        var html = SharePreviewTagBuilder.InjectIntoShell(shell, tags);
        Assert.DoesNotContain("/favicon.ico", html);
        Assert.Contains("rel=\"icon\" href=\"https://dastarkhwan.example/media/files/logo.png\"", html);

        // No logo: no shop favicon claim; brand/table stay generic.
        var noLogo = SharePreviewTagBuilder.ForStore(
            profile with { LogoUrl = null }, null, "https://dastarkhwan.example", "/pizza-hut");
        Assert.Null(noLogo.FaviconUrl);
        Assert.Null(SharePreviewTagBuilder.Brand("https://x.example", "/").FaviconUrl);
        Assert.Null(SharePreviewTagBuilder.Table("https://x.example", "/t/abc").FaviconUrl);
    }

    [Fact]
    public void Shell_injection_replaces_title_and_static_meta_without_duplicates()
    {
        var shell = "<html><head><title>Dastarkhwan</title>" +
                    "<meta name=\"description\" content=\"old\" />" +
                    "<meta property=\"og:title\" content=\"old\" />" +
                    "</head><body><div id=\"root\"></div></body></html>";
        var tags = new SharePreviewTags(
            "Pizza \"Hut\" <b>", "Desc & more", "https://x.example/i.png", "https://x.example/p");
        var html = SharePreviewTagBuilder.InjectIntoShell(shell, tags);

        Assert.Contains("<title>Pizza &quot;Hut&quot; &lt;b&gt;</title>", html);
        Assert.DoesNotContain("content=\"old\"", html);
        Assert.Equal(1, html.Split("og:title").Length - 1);
        Assert.Contains("Desc &amp; more", html);
        Assert.Contains("<div id=\"root\"></div>", html);
    }
}

/// <summary>Policy share-preview builder: fixture-free (no host), so it
/// runs even where the WebHttp host fixture cannot start.</summary>
public sealed class SharePreviewPolicyBuilderTests
{
    [Fact]
    public void Builder_policy_preview_names_shop_and_policy_only()
    {
        var profile = new StorePublicProfileDto(
            "pizza-hut", "Pizza Hut", null, "Hot and fresh.", null, null, null,
            null, null, null, true, [],
            HasPublishedPrivacyPolicy: true, HasPublishedOrderingTerms: true);
        var privacy = SharePreviewTagBuilder.ForPolicy(
            profile, CustomerPolicyKind.PrivacyPolicy, "https://dastarkhwan.example");
        Assert.Equal("Privacy Policy — Pizza Hut", privacy.Title);
        Assert.Equal("Read the Privacy Policy for Pizza Hut.", privacy.Description);
        Assert.Equal("https://dastarkhwan.example/pizza-hut/privacy", privacy.PageUrl);
        Assert.Null(privacy.JsonLd);

        var terms = SharePreviewTagBuilder.ForPolicy(
            profile, CustomerPolicyKind.OrderingTerms, "https://dastarkhwan.example");
        Assert.Equal("Ordering Terms — Pizza Hut", terms.Title);
        Assert.Equal("https://dastarkhwan.example/pizza-hut/ordering-terms", terms.PageUrl);
    }
}
