using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Endpoints;
using Microsoft.Extensions.Caching.Memory;

namespace Dastarkhwan.Web.SharePreview;

/// <summary>
/// Link-preview (Open Graph / Twitter card) support for shared links (D-144).
///
/// The storefront is an SPA: WhatsApp/Facebook/X crawlers do not run
/// JavaScript, so a shared shop link previewed as a bare URL. The fix
/// follows the standard SPA prerender pattern, server-side: when a request
/// for a shareable page path is a browser navigation (Accept: text/html) or
/// a known link-preview crawler, the host answers with the SPA shell
/// (wwwroot/index.html, when the frontend build is deployed beside the API)
/// carrying per-store preview tags built from the SAME allow-listed public
/// profile the storefront itself renders (IStorePublicProfile — no other
/// store data is reachable from here). API calls are untouched: the SPA's
/// fetch always sends X-Requested-With, and non-crawler clients without an
/// HTML Accept keep receiving the JSON profile exactly as before.
///
/// Privacy/oracle discipline mirrors the public surface (STR-FR-027): an
/// unknown, draft, suspended or non-public store receives the generic
/// brand preview in a 200 shell, indistinguishable from any other
/// non-visible state; the SPA then renders its own not-found state.
/// Table links (/t/{token}) never resolve the token: the preview is
/// generic, so sharing one leaks nothing about the table.
///
/// Clean-address rule (2027-01-02) — this middleware is also the
/// serving/redirect layer for shop page navigations (API calls, which
/// carry X-Requested-With or no HTML Accept, are never touched; the
/// JSON API keeps its /s/{slug}/… routes):
///  - Free canonical: /{slug} and /{slug}/menu|checkout|contact|
///    branches|hours|about|privacy|ordering-terms|order/{number}.
///  - Old /s/{slug}/… page links 301 to the same clean page, query
///    kept; an old slug (alias) 301s to the current slug's clean page.
///  - Custom domain: the host resolves the tenant (Active primary +
///    plan store.custom_domain + proof in grace, exact host only);
///    canonical is / and /menu|checkout|… — the slug is never repeated
///    in the path, and /{slug}/… or /s/{slug}/… on that host 301s to
///    the same page without the slug segment. A proved-but-never-main
///    or unentitled host resolves to nothing and does not open.
///  - No branch links: /{slug}/b/{code}, /s/{slug}/b/{code} and
///    …/branches/{code} 301 to the tenant address (/{slug}, or / on
///    the custom domain) for branch choice inside, query kept.
///  - A former main address 301s to the current main address (same
///    clean page, query kept), or to the free /{slug} address when no
///    main address stands.
///  - Reserved names (StoreSlugRules: app, platform, login, pricing,
///    features, contact, privacy, terms, t, s, …) are platform pages,
///    never shops; /t/{token} is unchanged.
/// </summary>
public sealed record SharePreviewTags(
    string Title,
    string Description,
    string ImageUrl,
    string PageUrl,
    // Store pages only: schema.org Restaurant JSON-LD built from the same
    // public allow-list (never for brand/table previews, which must stay
    // generic so they leak nothing about a hidden store or table).
    string? JsonLd = null,
    // Per-shop favicon (Phase 1): the shop logo, absolute. Null keeps
    // the shell's platform favicon (brand/table/no-logo previews).
    string? FaviconUrl = null);

public static class SharePreviewTagBuilder
{
    public const string SiteName = "Dastarkhwan";
    public const string BrandTitle = "Dastarkhwan — online ordering for restaurants and cafés";
    public const string BrandDescription =
        "Simple online ordering and restaurant management for restaurants and cafés in Pakistan.";
    public const string DefaultImagePath = "/og-default.png";

    /// <summary>Generic brand preview (marketing, unknown/hidden store).</summary>
    public static SharePreviewTags Brand(string baseUrl, string pagePath) => new(
        BrandTitle,
        BrandDescription,
        Absolute(baseUrl, DefaultImagePath),
        Absolute(baseUrl, pagePath));

    /// <summary>Table-QR link preview: deliberately generic — the token is
    /// never resolved, so the preview cannot leak store/table state.
    /// The page URL is the bare /t/ path (2026-12-16 hardening): the
    /// raw token in pagePath must never be echoed into og:url, where
    /// link unfurlers and logs would keep a live credential.</summary>
    public static SharePreviewTags Table(string baseUrl, string pagePath) => new(
        "Order at your table — Dastarkhwan",
        "Scan, see the menu and order from your table.",
        Absolute(baseUrl, DefaultImagePath),
        Absolute(baseUrl, "/t/"));

    /// <summary>Per-store (and optionally per-branch) preview from the public
    /// profile allow-list only: name, short/full description, cover/logo.</summary>
    public static SharePreviewTags ForStore(
        StorePublicProfileDto profile,
        StorePublicBranchDto? branch,
        string baseUrl,
        string pagePath,
        string? canonicalPath = null)
    {
        var title = branch is null
            ? $"{profile.Name} — order online"
            : $"{profile.Name} ({branch.Name}) — order online";
        var description = FirstNonBlank(
            profile.DescriptionShort,
            profile.DescriptionFull,
            branch?.Address?.City is { Length: > 0 } city
                ? $"See the menu and order from {profile.Name} in {city}."
                : $"See the menu and order from {profile.Name}.");
        // A hidden cover (ShowCover false) must not leak into the
        // share card either — the owner's hide applies everywhere.
        var image = FirstNonBlank(
            profile.ShowCover ? profile.CoverUrl : null, profile.LogoUrl, DefaultImagePath)!;
        // Canonical URL is the clean tenant address (2027-01-02): the
        // CURRENT slug at the root on the free address — never a branch
        // link, branch is chosen inside — or the caller-supplied clean
        // path on the custom domain ("/", "/menu", …: the business
        // name/slug is not repeated in the path).
        canonicalPath ??= $"/{Uri.EscapeDataString(profile.Slug)}";
        var pageUrl = Absolute(baseUrl, canonicalPath);
        var imageUrl = Absolute(baseUrl, image);
        return new SharePreviewTags(
            Truncate(title, 90),
            Truncate(description!, 200),
            imageUrl,
            pageUrl,
            BuildRestaurantJsonLd(profile, branch, description!, pageUrl, imageUrl),
            FirstNonBlank(profile.LogoUrl) is { } logo ? Absolute(baseUrl, FaviconVariant(logo)) : null);
    }

    /// <summary>Per-shop policy page preview (/{slug}/privacy |
    /// /{slug}/ordering-terms, or /privacy | /ordering-terms on the
    /// custom domain): shop name + policy title ONLY, and only while
    /// that policy is currently published (profile flag = publication
    /// pointer). Policy/draft content is never read here; an unpublished
    /// policy answers the generic brand preview via the caller.</summary>
    public static SharePreviewTags ForPolicy(
        StorePublicProfileDto profile,
        CustomerPolicyKind kind,
        string baseUrl,
        string? canonicalPath = null)
    {
        var policyTitle = kind == CustomerPolicyKind.PrivacyPolicy
            ? "Privacy Policy" : "Ordering Terms";
        var pagePath = canonicalPath ?? (kind == CustomerPolicyKind.PrivacyPolicy
            ? $"/{Uri.EscapeDataString(profile.Slug)}/privacy"
            : $"/{Uri.EscapeDataString(profile.Slug)}/ordering-terms");
        var image = FirstNonBlank(profile.CoverUrl, profile.LogoUrl, DefaultImagePath)!;
        return new SharePreviewTags(
            Truncate($"{policyTitle} — {profile.Name}", 90),
            Truncate($"Read the {policyTitle} for {profile.Name}.", 200),
            Absolute(baseUrl, image),
            Absolute(baseUrl, pagePath));
    }

    /// <summary>Renders the meta block injected into the shell's head.</summary>
    public static string RenderMetaBlock(SharePreviewTags tags)
    {
        var sb = new StringBuilder();
        void Meta(string attr, string key, string value) =>
            sb.Append("    <meta ").Append(attr).Append("=\"").Append(key)
              .Append("\" content=\"").Append(WebUtility.HtmlEncode(value)).AppendLine("\" />");
        Meta("name", "description", tags.Description);
        Meta("property", "og:type", "website");
        Meta("property", "og:site_name", SiteName);
        Meta("property", "og:title", tags.Title);
        Meta("property", "og:description", tags.Description);
        Meta("property", "og:image", tags.ImageUrl);
        Meta("property", "og:url", tags.PageUrl);
        Meta("name", "twitter:card", "summary_large_image");
        Meta("name", "twitter:title", tags.Title);
        Meta("name", "twitter:description", tags.Description);
        Meta("name", "twitter:image", tags.ImageUrl);
        sb.Append("    <link rel=\"canonical\" href=\"")
          .Append(WebUtility.HtmlEncode(tags.PageUrl)).AppendLine("\" />");
        if (!string.IsNullOrWhiteSpace(tags.FaviconUrl))
            sb.Append("    <link rel=\"icon\" href=\"")
              .Append(WebUtility.HtmlEncode(tags.FaviconUrl)).AppendLine("\" />");
        if (!string.IsNullOrWhiteSpace(tags.JsonLd))
            sb.Append("    <script type=\"application/ld+json\">")
              .Append(tags.JsonLd).AppendLine("</script>");
        return sb.ToString();
    }

    /// <summary>
    /// Injects the tags into the SPA shell: replaces the document title,
    /// strips any static description/OG/Twitter meta the shell shipped with
    /// (so a crawler never sees two competing sets), and inserts the block
    /// before &lt;/head&gt;.
    /// </summary>
    public static string InjectIntoShell(string shellHtml, SharePreviewTags tags)
    {
        // E-04: literal replacement via MatchEvaluator — a store name
        // containing $& / $1 must never act as a regex substitution.
        var title = $"<title>{WebUtility.HtmlEncode(tags.Title)}</title>";
        var html = Regex.Replace(
            shellHtml,
            "<title>.*?</title>",
            _ => title,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        html = Regex.Replace(
            html,
            "[ \\t]*<meta\\s+(?:name|property)=\"(?:description|og:[^\"]+|twitter:[^\"]+)\"[^>]*>\\r?\\n?",
            string.Empty,
            RegexOptions.IgnoreCase);
        if (!string.IsNullOrWhiteSpace(tags.FaviconUrl))
            html = Regex.Replace(
                html,
                "[ \t]*<link\\s+[^>]*rel=\"(?:icon|shortcut icon|apple-touch-icon)\"[^>]*>\\r?\\n?",
                string.Empty,
                RegexOptions.IgnoreCase);
        var block = RenderMetaBlock(tags);
        var headClose = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return headClose < 0
            ? block + html
            : html.Insert(headClose, block);
    }

    /// <summary>Minimal document used when no SPA shell is deployed beside
    /// the API (development, where Vite serves the SPA on its own origin):
    /// crawlers still get the full tag set; a human landing here gets a
    /// plain link onward instead of a blank page.</summary>
    public static string MinimalDocument(SharePreviewTags tags) =>
        "<!doctype html>\n<html lang=\"en\">\n  <head>\n    <meta charset=\"UTF-8\" />\n" +
        $"    <title>{WebUtility.HtmlEncode(tags.Title)}</title>\n" +
        RenderMetaBlock(tags) +
        "  </head>\n  <body>\n" +
        $"    <h1>{WebUtility.HtmlEncode(tags.Title)}</h1>\n" +
        $"    <p>{WebUtility.HtmlEncode(tags.Description)}</p>\n" +
        $"    <p><a href=\"{WebUtility.HtmlEncode(tags.PageUrl)}\">Open</a></p>\n" +
        "  </body>\n</html>\n";

    /// <summary>schema.org Restaurant structured data from the public
    /// allow-list only — name, description, canonical URL, image, public
    /// phone, and the branch's public address/marker when present. No
    /// ratings, prices or opening-hours claims are invented here.</summary>
    private static string BuildRestaurantJsonLd(
        StorePublicProfileDto profile,
        StorePublicBranchDto? branch,
        string description,
        string pageUrl,
        string imageUrl)
    {
        var shown = branch
            ?? profile.Branches.FirstOrDefault(b => b.IsMain)
            ?? profile.Branches.FirstOrDefault();
        var data = new Dictionary<string, object?>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "Restaurant",
            ["name"] = branch is null ? profile.Name : $"{profile.Name} ({branch.Name})",
            ["description"] = Truncate(description, 200),
            ["url"] = pageUrl,
            ["image"] = imageUrl,
        };
        var phone = FirstNonBlank(shown?.Phone, profile.Phone);
        if (phone is not null) data["telephone"] = phone;
        var email = FirstNonBlank(shown?.Email, profile.Email);
        if (email is not null) data["email"] = email;
        var sameAs = new[] { profile.FacebookUrl, profile.InstagramUrl, profile.TiktokUrl, profile.YoutubeUrl }
            .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToArray();
        if (sameAs.Length > 0) data["sameAs"] = sameAs;
        if (shown?.Address is { } address)
        {
            var street = string.Join(", ", new[]
                { address.Building, address.Street, address.Locality, address.Landmark }
                .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()));
            var postal = new Dictionary<string, object?> { ["@type"] = "PostalAddress" };
            if (street.Length > 0) postal["streetAddress"] = street;
            if (!string.IsNullOrWhiteSpace(address.City)) postal["addressLocality"] = address.City.Trim();
            if (!string.IsNullOrWhiteSpace(address.Province)) postal["addressRegion"] = address.Province.Trim();
            if (!string.IsNullOrWhiteSpace(address.PostalCode)) postal["postalCode"] = address.PostalCode.Trim();
            if (!string.IsNullOrWhiteSpace(address.Country)) postal["addressCountry"] = address.Country.Trim();
            if (postal.Count > 1) data["address"] = postal;
        }
        if (shown?.Latitude is { } lat && shown.Longitude is { } lng)
            data["geo"] = new Dictionary<string, object?>
            {
                ["@type"] = "GeoCoordinates",
                ["latitude"] = lat,
                ["longitude"] = lng,
            };
        // Escape every "<" so owner text can never close or comment-escape
        // the script element (\u003c is the same character to JSON parsers).
        return JsonSerializer.Serialize(data,
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Replace("<", "\\u003c", StringComparison.Ordinal);
    }

    public static string Absolute(string baseUrl, string pathOrUrl)
    {
        if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
            return pathOrUrl;
        var path = pathOrUrl.StartsWith('/') ? pathOrUrl : "/" + pathOrUrl;
        return baseUrl.TrimEnd('/') + path;
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    /// <summary>Tab icon = the 320 WebP variant of an uploaded logo
    /// (/media/files/{scope}/{stem}-320.webp; the serving endpoint
    /// falls back to the original bytes for a legacy upload with no
    /// variant). Any other logo URL passes through unchanged.</summary>
    private static string FaviconVariant(string logo)
    {
        var match = Regex.Match(logo.Trim(),
            @"^/media/files/([0-9a-f]{32})/([0-9a-f]{32})\.(?:jpg|png|webp)$",
            RegexOptions.IgnoreCase);
        return match.Success
            ? $"/media/files/{match.Groups[1].Value}/{match.Groups[2].Value}-320.webp"
            : logo;
    }

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;
        var cut = value[..(max - 1)];
        // Never split a surrogate pair (emoji) at the cut.
        if (cut.Length > 0 && char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        return cut.TrimEnd() + "…";
    }
}

/// <summary>
/// Intercepts shop page navigations (clean-address rule, 2027-01-02 —
/// see the file header): serves the preview-tagged shell at the clean
/// canonical address, 301-redirects old/branch/slug-on-custom-domain
/// page links to it, and lets everything else — every API call, every
/// platform page — flow to the next middleware untouched.
/// </summary>
public sealed class SharePreviewMiddleware
{
    // Link-preview crawlers (they fetch with Accept: */*, so the HTML Accept
    // check alone would miss them). Matched case-insensitively as substrings.
    private static readonly string[] CrawlerAgents =
    [
        "facebookexternalhit", "Facebot", "WhatsApp", "Twitterbot",
        "LinkedInBot", "Slackbot", "Discordbot", "TelegramBot",
        "Pinterest", "SkypeUriPreview", "Googlebot", "bingbot",
    ];

    // Shop subpages under the tenant address (free /{slug}/… and custom
    // /…): the prototype link rule (menu|checkout|contact|order/{n})
    // plus the existing info pages (branches|hours|about|privacy|
    // ordering-terms). "terms" is the short alias of ordering-terms.
    private static readonly string[] ShopSubpages =
    [
        "menu", "checkout", "contact", "branches", "hours", "about",
        "privacy", "ordering-terms", "terms",
    ];

    private readonly RequestDelegate _next;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<SharePreviewMiddleware> _logger;
    private string? _shellCache;
    private DateTime _shellCacheStampUtc;

    public SharePreviewMiddleware(
        RequestDelegate next,
        IWebHostEnvironment environment,
        ILogger<SharePreviewMiddleware> logger)
    {
        _next = next;
        _environment = environment;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext http)
    {
        // The branded default preview image, embedded (see
        // DefaultPreviewImage): og:image must resolve on the API origin
        // even when no SPA build is deployed beside it.
        if ((HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) &&
            string.Equals(http.Request.Path.Value, SharePreviewTagBuilder.DefaultImagePath,
                StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "image/png";
            http.Response.ContentLength = DefaultPreviewImage.Png.Length;
            http.Response.Headers.CacheControl = "public, max-age=86400";
            if (!HttpMethods.IsHead(http.Request.Method))
                await http.Response.Body.WriteAsync(DefaultPreviewImage.Png, http.RequestAborted);
            return;
        }

        if (!IsNavigation(http))
        {
            await _next(http);
            return;
        }
        var segments = (http.Request.Path.Value ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        // A dotted last segment is a static asset, never a shop page
        // (slugs/codes/order numbers carry no dot).
        if (segments.Length > 0 && segments[^1].Contains('.'))
        {
            await _next(http);
            return;
        }
        var query = http.Request.QueryString.Value ?? string.Empty;

        // Table QR: unchanged, token never resolved.
        if (segments.Length == 2 && segments[0] == "t" && IsPathToken(segments[1]))
        {
            await WriteShellAsync(http, SharePreviewTagBuilder.Table(
                ResolveBaseUrl(http), http.Request.Path.Value ?? "/"));
            return;
        }

        if (!IsPotentialShopPath(segments))
        {
            await _next(http);
            return;
        }
        // The preview/redirect path bypasses the store.public endpoint
        // rate limit (middleware, not an endpoint), so it carries its
        // own coarse per-IP throttle: previews are read by crawlers,
        // not scrapers. Throttled: brand shell for a shop-shaped path,
        // pass-through for root/reserved-shaped paths.
        if (!WithinThrottle(http))
        {
            if (segments.Length == 0 || StoreSlugRules.IsReserved(segments[0].ToLowerInvariant()))
                await _next(http);
            else
                await WriteShellAsync(http, SharePreviewTagBuilder.Brand(
                    ResolveBaseUrl(http), http.Request.Path.Value ?? "/"));
            return;
        }

        // Host leg first: a custom domain resolves its tenant from the
        // presented host (exact match, Active primary + plan + proof
        // legs in the resolver); a former main address redirects. A
        // platform host skips the lookup entirely.
        string? customSlug = null;
        StoreHostRedirect? former = null;
        if (!IsPlatformHost(http))
        {
            var resolver = http.RequestServices.GetService<IStoreDomainResolver>();
            if (resolver is not null)
            {
                try
                {
                    customSlug = await resolver.ResolveSlugByHostAsync(
                        http.Request.Host.Host, http.RequestAborted);
                    if (customSlug is null)
                        former = await resolver.ResolveHostRedirectAsync(
                            http.Request.Host.Host, http.RequestAborted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Resolution failure must never 500 a page link:
                    // fall through to the free-address rules, logged.
                    _logger.LogWarning(ex,
                        "Custom-domain resolution failed for host {Host}.",
                        http.Request.Host.Host);
                }
            }
        }

        if (former is not null)
        {
            var suffix = await TenantSuffixAsync(http, segments, former.Slug);
            var target = former.PrimaryHost is { } primaryHost
                ? $"{http.Request.Scheme}://{primaryHost}{Rooted(suffix)}{query}"
                : PlatformBaseUrl(http) is { } platformBase
                    ? $"{platformBase}/{Uri.EscapeDataString(former.Slug)}{suffix}{query}"
                    : $"/{Uri.EscapeDataString(former.Slug)}{suffix}{query}";
            Redirect301(http, target);
            return;
        }

        if (customSlug is not null)
        {
            await ServeCustomHostAsync(http, segments, customSlug, query);
            return;
        }

        await ServeFreeHostAsync(http, segments, query);
    }

    /// <summary>Custom-domain serving: canonical /, /menu, … (slug never
    /// repeated); the tenant's own slug segment (or old /s/{slug}) 301s
    /// to the same page without it; a branch link 301s to /; another
    /// tenant's slug never resolves here (brand shell).</summary>
    private async Task ServeCustomHostAsync(
        HttpContext http, string[] segments, string slug, string query)
    {
        // The presented host matched the resolver's exact-host lookup,
        // so it is the canonical base (spoof-safe: an unmatched host
        // never reaches here).
        var baseUrl = $"{http.Request.Scheme}://{http.Request.Host.Value}";
        if (segments.Length == 0 || IsShopSubpagePath(segments))
        {
            var canonical = segments.Length == 0 ? "/" : "/" + JoinEscaped(segments);
            await ServeStorePageAsync(http, slug, baseUrl, canonical);
            return;
        }
        if (IsBranchPath(segments, 0))
        {
            Redirect301(http, "/" + query);
            return;
        }
        // /{own-slug}/… and /s/{own-slug}/… (alias spellings included).
        var slugIndex = segments[0] == "s" && segments.Length >= 2 ? 1 : 0;
        if (await SlugMatchesStoreAsync(http, segments[slugIndex], slug))
        {
            var rest = segments.Skip(slugIndex + 1).ToArray();
            Redirect301(http, Rooted(CleanSuffix(rest)) + query);
            return;
        }
        if (StoreSlugRules.IsReserved(segments[0].ToLowerInvariant()))
        {
            await _next(http); // platform page on this host too
            return;
        }
        await WriteShellAsync(http, SharePreviewTagBuilder.Brand(
            baseUrl, http.Request.Path.Value ?? "/"));
    }

    /// <summary>Free-address serving: canonical /{slug}/…; old
    /// /s/{slug}/… and old-slug (alias) page links 301 to the same
    /// clean page under the current slug; branch links 301 to
    /// /{slug}; reserved names are platform pages (pass through).</summary>
    private async Task ServeFreeHostAsync(HttpContext http, string[] segments, string query)
    {
        var baseUrl = ResolveBaseUrl(http);
        if (segments.Length == 0)
        {
            await _next(http); // platform home
            return;
        }
        if (segments[0] == "s")
        {
            if (segments.Length < 2 || !IsPathToken(segments[1])
                || StoreSlugRules.IsReserved(segments[1].ToLowerInvariant()))
            {
                await _next(http);
                return;
            }
            var canonical = await CanonicalSlugAsync(http, segments[1]);
            var rest = segments.Skip(2).ToArray();
            Redirect301(http,
                $"/{Uri.EscapeDataString(canonical)}{CleanSuffix(rest)}{query}");
            return;
        }
        if (StoreSlugRules.IsReserved(segments[0].ToLowerInvariant())
            || !IsPathToken(segments[0]))
        {
            await _next(http);
            return;
        }
        var slugSegment = segments[0];
        if (IsBranchPath(segments, 1))
        {
            var canonical = await CanonicalSlugAsync(http, slugSegment);
            Redirect301(http, $"/{Uri.EscapeDataString(canonical)}{query}");
            return;
        }
        if (segments.Length > 1 && !IsShopSubpagePath(segments.Skip(1).ToArray()))
        {
            await _next(http); // unknown subpath: API/FE decides
            return;
        }
        var profile = await ProfileAsync(http, slugSegment);
        if (profile is null)
        {
            await WriteShellAsync(http, SharePreviewTagBuilder.Brand(
                baseUrl, http.Request.Path.Value ?? "/"));
            return;
        }
        var subpath = segments.Length == 1 ? string.Empty : "/" + JoinEscaped(segments.Skip(1));
        if (!string.Equals(profile.Slug, slugSegment, StringComparison.Ordinal))
        {
            // Old slug (alias) or non-canonical spelling: permanent
            // redirect to the same clean page under the current slug.
            Redirect301(http,
                $"/{Uri.EscapeDataString(profile.Slug)}{CleanSuffix(segments.Skip(1).ToArray())}{query}");
            return;
        }
        await ServeStorePageAsync(http, profile.Slug, baseUrl,
            $"/{Uri.EscapeDataString(profile.Slug)}{subpath}", profile);
    }

    /// <summary>Serves the shell for a shop page: policy subpages carry
    /// policy tags only while published; everything else the store
    /// preview. Canonical path is the clean address being served.</summary>
    private async Task ServeStorePageAsync(
        HttpContext http, string slug, string baseUrl, string canonicalPath,
        StorePublicProfileDto? knownProfile = null)
    {
        var profile = knownProfile ?? await ProfileAsync(http, slug);
        if (profile is null)
        {
            await WriteShellAsync(http, SharePreviewTagBuilder.Brand(
                baseUrl, http.Request.Path.Value ?? "/"));
            return;
        }
        var last = canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
        if (last is "privacy" or "ordering-terms" or "terms")
        {
            var kind = last == "privacy"
                ? CustomerPolicyKind.PrivacyPolicy
                : CustomerPolicyKind.OrderingTerms;
            var published = kind == CustomerPolicyKind.PrivacyPolicy
                ? profile.HasPublishedPrivacyPolicy
                : profile.HasPublishedOrderingTerms;
            var policyCanonical = canonicalPath.EndsWith("/terms", StringComparison.Ordinal)
                ? canonicalPath[..^"/terms".Length] + "/ordering-terms"
                : canonicalPath;
            await WriteShellAsync(http, published
                ? SharePreviewTagBuilder.ForPolicy(profile, kind, baseUrl, policyCanonical)
                : SharePreviewTagBuilder.Brand(baseUrl, http.Request.Path.Value ?? "/"));
            return;
        }
        await WriteShellAsync(http, SharePreviewTagBuilder.ForStore(
            profile, null, baseUrl, http.Request.Path.Value ?? "/", canonicalPath));
    }

    /// <summary>The clean suffix ("" or "/menu" …) a tenant-address
    /// path carries, for former-main redirects: strips an own-slug or
    /// /s/{own-slug} prefix (alias spellings included), branch links
    /// collapse to the tenant root, everything else is preserved.</summary>
    private async Task<string> TenantSuffixAsync(
        HttpContext http, string[] segments, string slug)
    {
        if (segments.Length == 0) return string.Empty;
        if (IsBranchPath(segments, 0)) return string.Empty;
        var slugIndex = segments[0] == "s" && segments.Length >= 2 ? 1 : 0;
        if (await SlugMatchesStoreAsync(http, segments[slugIndex], slug))
            return CleanSuffix(segments.Skip(slugIndex + 1).ToArray());
        return CleanSuffix(segments);
    }

    /// <summary>Clean suffix for the page segments after the tenant
    /// address: branch links collapse to the tenant root, the legacy
    /// policies/{kind} API-shaped page maps to the clean policy page,
    /// "terms" maps to "ordering-terms", everything else preserved.</summary>
    private static string CleanSuffix(string[] rest)
    {
        if (rest.Length == 0) return string.Empty;
        if (IsBranchPath(rest, 0)) return string.Empty;
        if (rest.Length == 2 && rest[0] == "policies")
            return rest[1].ToLowerInvariant() switch
            {
                "privacy" => "/privacy",
                "terms" => "/ordering-terms",
                _ => "/" + JoinEscaped(rest),
            };
        if (rest.Length == 1 && rest[0] == "terms") return "/ordering-terms";
        return "/" + JoinEscaped(rest);
    }

    private static string Rooted(string suffix) => suffix.Length == 0 ? "/" : suffix;

    private static string JoinEscaped(IEnumerable<string> segments)
        => string.Join("/", segments.Select(Uri.EscapeDataString));

    /// <summary>Branch-link shape at an offset: b/{code} or
    /// branches/{code} (exactly those two segments).</summary>
    private static bool IsBranchPath(string[] segments, int offset)
        => segments.Length == offset + 2
           && segments[offset] is "b" or "branches"
           && IsPathToken(segments[offset + 1]);

    private static bool IsShopSubpagePath(string[] segments)
        => (segments.Length == 1 && ShopSubpages.Contains(segments[0]))
           || (segments.Length == 2 && segments[0] == "order" && IsPathToken(segments[1]));

    /// <summary>Paths that could be a shop page (and so earn the host
    /// lookup): root, old /s/…, a slug-shaped first segment, or a shop
    /// subpage name (custom-domain /menu, /contact, …). Reserved
    /// platform names other than the shop-subpage collisions
    /// (contact/privacy/terms) never qualify.</summary>
    private static bool IsPotentialShopPath(string[] segments)
    {
        if (segments.Length == 0) return true;
        var first = segments[0].ToLowerInvariant();
        if (first == "s") return segments.Length >= 2;
        if (ShopSubpages.Contains(first)) return true;
        if (StoreSlugRules.IsReserved(first)) return false;
        return IsPathToken(segments[0]);
    }

    private static bool IsNavigation(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return false;
        // The SPA's own fetch always carries this header (CSRF guard); an API
        // call must never be answered with HTML or a page redirect.
        if (http.Request.Headers.ContainsKey("X-Requested-With"))
            return false;
        var accept = http.Request.Headers.Accept.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            || CrawlerAgents.Any(a => userAgent.Contains(a, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Slugs/codes/tokens never contain a dot; a dotted segment is a
    /// static asset request, not a shareable page.</summary>
    private static bool IsPathToken(string segment) =>
        segment.Length is > 0 and <= 128 && !segment.Contains('.');

    private async Task<StorePublicProfileDto?> ProfileAsync(HttpContext http, string slug)
    {
        try
        {
            var profileService = http.RequestServices.GetService<IStorePublicProfile>();
            return profileService is null
                ? null
                : await profileService.GetPublicProfileAsync(
                    Uri.UnescapeDataString(slug), DateTime.UtcNow, http.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A preview must never 500 a shared link: brand fallback, logged.
            _logger.LogWarning(ex,
                "Share preview resolution failed for slug {Slug}; serving brand tags.", slug);
            return null;
        }
    }

    /// <summary>The store's current slug for a presented slug segment
    /// (alias → current), or the segment itself when it names no
    /// visible store — the redirect shape is identical either way, so
    /// it is no existence oracle.</summary>
    private async Task<string> CanonicalSlugAsync(HttpContext http, string slugSegment)
        => (await ProfileAsync(http, slugSegment))?.Slug
           ?? Uri.UnescapeDataString(slugSegment).ToLowerInvariant();

    private async Task<bool> SlugMatchesStoreAsync(
        HttpContext http, string slugSegment, string slug)
        => string.Equals(Uri.UnescapeDataString(slugSegment), slug,
               StringComparison.OrdinalIgnoreCase)
           || (await ProfileAsync(http, slugSegment))?.Slug == slug;

    private static void Redirect301(HttpContext http, string location)
    {
        http.Response.StatusCode = StatusCodes.Status301MovedPermanently;
        http.Response.Headers.Location = location;
        // The same URL answers JSON to API clients: caches must key on
        // the navigation shape, never serve the redirect to a fetch.
        http.Response.Headers.Vary = "Accept, User-Agent";
    }

    private async Task WriteShellAsync(HttpContext http, SharePreviewTags tags)
    {
        var shell = ReadShell();
        var html = shell is null
            ? SharePreviewTagBuilder.MinimalDocument(tags)
            : SharePreviewTagBuilder.InjectIntoShell(shell, tags);
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "text/html; charset=utf-8";
        // Same no-store discipline as the public profile surface
        // (STR-NFR-004): a suspended store must stop previewing at once.
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Vary = "Accept, User-Agent";
        if (!HttpMethods.IsHead(http.Request.Method))
            await http.Response.WriteAsync(html, http.RequestAborted);
    }

    private static bool WithinThrottle(HttpContext http)
    {
        var cache = http.RequestServices.GetService<IMemoryCache>();
        if (cache is null)
            return true;
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = $"share-preview:{ip}";
        var count = cache.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            return 0;
        });
        cache.Set(key, count + 1, TimeSpan.FromMinutes(1));
        return count < 120;
    }

    /// <summary>Hosts that are the platform itself (never a tenant
    /// custom domain): loopback, the platform domain tree, and the
    /// configured public base host. Skipping the resolver lookup there
    /// keeps platform page navigations off the database; any other
    /// host is resolved exact-match by the resolver (spoof-safe).</summary>
    private bool IsPlatformHost(HttpContext http)
    {
        var host = http.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1"
            or "dastarkhwan.pk" or "www.dastarkhwan.pk"
            || host.EndsWith(".dastarkhwan.pk", StringComparison.Ordinal))
            return true;
        var baseUrl = PlatformBaseUrl(http);
        return baseUrl is not null
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
    }

    private static string? PlatformBaseUrl(HttpContext http)
    {
        var options = http.RequestServices.GetService<PublicStorefrontOptions>();
        return string.IsNullOrWhiteSpace(options?.BaseUrl)
            ? null
            : options.BaseUrl.TrimEnd('/');
    }

    private string ResolveBaseUrl(HttpContext http)
    {
        if (PlatformBaseUrl(http) is { } configured)
            return configured;
        // E-04: without a configured PublicStorefront:BaseUrl the
        // presented host is only trustworthy in Development; in
        // production an unconfigured base must not let a spoofed Host
        // mint canonical/OG URLs for an attacker domain. Fall back to a
        // relative base (tags stay path-only) and log the warning.
        if (!_environment.IsDevelopment())
        {
            _logger.LogWarning(
                "PublicStorefront:BaseUrl is not configured; share-preview URLs are relative. Configure it for production.");
            return string.Empty;
        }
        return $"{http.Request.Scheme}://{http.Request.Host.Value}";
    }

    private string? ReadShell()
    {
        var webRoot = _environment.WebRootPath;
        if (string.IsNullOrEmpty(webRoot))
            return null;
        var shellPath = Path.Combine(webRoot, "index.html");
        try
        {
            var stamp = File.GetLastWriteTimeUtc(shellPath);
            if (_shellCache is not null && stamp == _shellCacheStampUtc)
                return _shellCache;
            if (!File.Exists(shellPath))
                return null;
            _shellCache = File.ReadAllText(shellPath);
            _shellCacheStampUtc = stamp;
            return _shellCache;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Share preview could not read the SPA shell at {Path}.", shellPath);
            return null;
        }
    }
}
