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
/// JavaScript, so a shared /s/{slug} link previewed as a bare URL. The fix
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
/// unknown, draft, suspended or non-public store — or an unknown branch
/// code — receives the generic brand preview in a 200 shell, indistinguish-
/// able from any other non-visible state; the SPA then renders its own
/// not-found state. Table links (/t/{token}) never resolve the token: the
/// preview is generic, so sharing one leaks nothing about the table.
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
        string pagePath)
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
        // Canonical URL always names the store's CURRENT slug (an alias link
        // still works, but search engines consolidate on the canonical page).
        var canonicalPath = branch is null
            ? $"/s/{Uri.EscapeDataString(profile.Slug)}"
            : $"/s/{Uri.EscapeDataString(profile.Slug)}/b/{Uri.EscapeDataString(branch.Code)}";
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

    /// <summary>Per-shop policy page preview (/s/{slug}/privacy |
    /// /ordering-terms): shop name + policy title ONLY, and only while
    /// that policy is currently published (profile flag = publication
    /// pointer). Policy/draft content is never read here; an unpublished
    /// policy answers the generic brand preview via the caller.</summary>
    public static SharePreviewTags ForPolicy(
        StorePublicProfileDto profile,
        CustomerPolicyKind kind,
        string baseUrl)
    {
        var policyTitle = kind == CustomerPolicyKind.PrivacyPolicy
            ? "Privacy Policy" : "Ordering Terms";
        var pagePath = kind == CustomerPolicyKind.PrivacyPolicy
            ? $"/s/{Uri.EscapeDataString(profile.Slug)}/privacy"
            : $"/s/{Uri.EscapeDataString(profile.Slug)}/ordering-terms";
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
/// Intercepts shareable page navigations and answers with preview-tagged
/// HTML. Everything else — every API call, every non-shareable path — flows
/// to the next middleware untouched.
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

        // D-146B: a browser/crawler NAVIGATION to the JSON branch-profile
        // path (/s/{slug}/branches/{code} — where branch QRs printed before
        // the fix land, and where a shared API link may point) redirects to
        // the canonical SPA branch route /s/{slug}/b/{code}. API clients
        // are untouched: the SPA fetch carries X-Requested-With and other
        // clients send no HTML Accept, so both keep receiving JSON.
        if (TryMatchBranchApiNavigation(http, out var redirectSlug, out var redirectCode))
        {
            http.Response.StatusCode = StatusCodes.Status302Found;
            http.Response.Headers.Location =
                $"/s/{Uri.EscapeDataString(redirectSlug!)}/b/{Uri.EscapeDataString(redirectCode!)}";
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.Vary = "Accept, User-Agent";
            return;
        }

        if (!TryMatchShareablePath(http, out var kind, out var slug, out var branchCode, out var policyKind))
        {
            await _next(http);
            return;
        }

        var baseUrl = ResolveBaseUrl(http);
        var pagePath = http.Request.Path.Value ?? "/";
        SharePreviewTags tags;
        if (kind == ShareableKind.Table)
        {
            tags = SharePreviewTagBuilder.Table(baseUrl, pagePath);
        }
        else if (kind == ShareableKind.Policy)
        {
            tags = await ResolvePolicyTagsAsync(http, slug!, policyKind!.Value, baseUrl, pagePath);
        }
        else
        {
            tags = await ResolveStoreTagsAsync(http, slug!, branchCode, baseUrl, pagePath);
        }

        var shell = ReadShell();
        var html = shell is null
            ? SharePreviewTagBuilder.MinimalDocument(tags)
            : SharePreviewTagBuilder.InjectIntoShell(shell, tags);

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "text/html; charset=utf-8";
        // Same no-store discipline as the public profile surface
        // (STR-NFR-004): a suspended store must stop previewing at once.
        // (WhatsApp/Facebook cache previews on their side regardless — see
        // D-144 for the owner-facing note.)
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Vary = "Accept, User-Agent";
        if (!HttpMethods.IsHead(http.Request.Method))
            await http.Response.WriteAsync(html, http.RequestAborted);
    }

    private enum ShareableKind { Store, Branch, Table, Policy }

    /// <summary>True for a GET/HEAD navigation (HTML Accept or a known
    /// link-preview crawler, never the SPA's X-Requested-With fetch) aimed
    /// at /s/{slug}/branches/{code} — the JSON API path a human should
    /// never land on (D-146B).</summary>
    private static bool TryMatchBranchApiNavigation(
        HttpContext http, out string? slug, out string? branchCode)
    {
        slug = null;
        branchCode = null;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return false;
        if (http.Request.Headers.ContainsKey("X-Requested-With"))
            return false;
        var accept = http.Request.Headers.Accept.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var isHtmlNavigation = accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var isCrawler = CrawlerAgents.Any(a =>
            userAgent.Contains(a, StringComparison.OrdinalIgnoreCase));
        if (!isHtmlNavigation && !isCrawler)
            return false;
        var segments = (http.Request.Path.Value ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 4 && segments[0] == "s" && segments[2] == "branches" &&
            IsPathToken(segments[1]) && IsPathToken(segments[3]))
        {
            slug = Uri.UnescapeDataString(segments[1]);
            branchCode = Uri.UnescapeDataString(segments[3]);
            return true;
        }
        return false;
    }

    private static bool TryMatchShareablePath(
        HttpContext http, out ShareableKind kind, out string? slug, out string? branchCode,
        out CustomerPolicyKind? policyKind)
    {
        kind = ShareableKind.Store;
        slug = null;
        branchCode = null;
        policyKind = null;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return false;
        // The SPA's own fetch always carries this header (CSRF guard); an API
        // call must never be answered with HTML.
        if (http.Request.Headers.ContainsKey("X-Requested-With"))
            return false;
        var accept = http.Request.Headers.Accept.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var isHtmlNavigation = accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var isCrawler = CrawlerAgents.Any(a =>
            userAgent.Contains(a, StringComparison.OrdinalIgnoreCase));
        if (!isHtmlNavigation && !isCrawler)
            return false;

        var segments = (http.Request.Path.Value ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && segments[0] == "t" && IsPathToken(segments[1]))
        {
            kind = ShareableKind.Table;
            return true;
        }
        if (segments.Length == 2 && segments[0] == "s" && IsPathToken(segments[1]))
        {
            kind = ShareableKind.Store;
            slug = Uri.UnescapeDataString(segments[1]);
            return true;
        }
        if (segments.Length == 4 && segments[0] == "s" && segments[2] == "b" &&
            IsPathToken(segments[1]) && IsPathToken(segments[3]))
        {
            kind = ShareableKind.Branch;
            slug = Uri.UnescapeDataString(segments[1]);
            branchCode = Uri.UnescapeDataString(segments[3]);
            return true;
        }
        if (segments.Length == 3 && segments[0] == "s" && IsPathToken(segments[1]) &&
            segments[2] is "privacy" or "ordering-terms")
        {
            kind = ShareableKind.Policy;
            slug = Uri.UnescapeDataString(segments[1]);
            policyKind = segments[2] == "privacy"
                ? CustomerPolicyKind.PrivacyPolicy
                : CustomerPolicyKind.OrderingTerms;
            return true;
        }
        return false;
    }

    /// <summary>Slugs/codes/tokens never contain a dot; a dotted segment is a
    /// static asset request, not a shareable page.</summary>
    private static bool IsPathToken(string segment) =>
        segment.Length is > 0 and <= 128 && !segment.Contains('.');

    private async Task<SharePreviewTags> ResolveStoreTagsAsync(
        HttpContext http, string slug, string? branchCode, string baseUrl, string pagePath)
    {
        try
        {
            // The preview path bypasses the store.public endpoint rate limit
            // (middleware, not an endpoint), so it carries its own coarse
            // per-IP throttle: previews are read by crawlers, not scrapers.
            if (!WithinThrottle(http))
                return SharePreviewTagBuilder.Brand(baseUrl, pagePath);

            var profileService = http.RequestServices.GetRequiredService<IStorePublicProfile>();
            var profile = await profileService.GetPublicProfileAsync(
                slug, DateTime.UtcNow, http.RequestAborted);
            if (profile is null)
                return SharePreviewTagBuilder.Brand(baseUrl, pagePath);

            StorePublicBranchDto? branch = null;
            if (branchCode is not null)
            {
                branch = profile.Branches.FirstOrDefault(b =>
                    string.Equals(b.Code, branchCode, StringComparison.OrdinalIgnoreCase));
                if (branch is null)
                    return SharePreviewTagBuilder.Brand(baseUrl, pagePath);
            }
            return SharePreviewTagBuilder.ForStore(profile, branch, baseUrl, pagePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A preview must never 500 a shared link: brand fallback, logged.
            _logger.LogWarning(ex, "Share preview resolution failed for slug {Slug}; serving brand tags.", slug);
            return SharePreviewTagBuilder.Brand(baseUrl, pagePath);
        }
    }

    /// <summary>Policy-page tags: shop name + policy title only while the
    /// policy is currently published (profile flag); unpublished, hidden
    /// or unknown shops get the generic brand preview — draft content is
    /// never reachable from here.</summary>
    private async Task<SharePreviewTags> ResolvePolicyTagsAsync(
        HttpContext http, string slug, CustomerPolicyKind policyKind, string baseUrl, string pagePath)
    {
        try
        {
            if (!WithinThrottle(http))
                return SharePreviewTagBuilder.Brand(baseUrl, pagePath);
            var profileService = http.RequestServices.GetRequiredService<IStorePublicProfile>();
            var profile = await profileService.GetPublicProfileAsync(
                slug, DateTime.UtcNow, http.RequestAborted);
            var published = profile is not null && (policyKind == CustomerPolicyKind.PrivacyPolicy
                ? profile.HasPublishedPrivacyPolicy
                : profile.HasPublishedOrderingTerms);
            return published
                ? SharePreviewTagBuilder.ForPolicy(profile!, policyKind, baseUrl)
                : SharePreviewTagBuilder.Brand(baseUrl, pagePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Share preview resolution failed for slug {Slug}; serving brand tags.", slug);
            return SharePreviewTagBuilder.Brand(baseUrl, pagePath);
        }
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

    private string ResolveBaseUrl(HttpContext http)
    {
        var options = http.RequestServices.GetService<PublicStorefrontOptions>();
        if (!string.IsNullOrWhiteSpace(options?.BaseUrl))
            return options.BaseUrl.TrimEnd('/');
        // E-04: without a configured PublicStorefront:BaseUrl the
        // presented host is only trustworthy in Development; in
        // production an unconfigured base must not let a spoofed Host
        // mint canonical/OG URLs for an attacker domain. Fall back to a
        // relative base (tags stay path-only) and log once per request
        // shape via the warning below.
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
