using System.Diagnostics;
using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Endpoints;
using Dastarkhwan.Web.ErrorHandling;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Media;

/// <summary>
/// The media surface (D-1xx, completion program A1), owned by the Web host
/// layer — file storage is host infrastructure, not a module concern, so no
/// module gains a dependency and no database table exists for it.
///
/// POST /media/upload — authenticated tenant user (any tenant permission is
/// deliberately NOT required: uploading a logo, a menu photo or a payment
/// proof is a precursor to the permission-gated writes that will reference
/// the URL, and those writes re-validate the URL's place; the upload itself
/// only ever writes into the caller's OWN tenant scope). Multipart form:
/// field "file", field "purpose" ∈ {store-logo, store-cover, menu-item,
/// payment-proof}. Answers 200 { url, fileName, contentType, sizeBytes }.
///
/// GET /media/files/{tenantScope}/{fileName} — serves a stored file. It is
/// anonymous BY DESIGN like every other public asset URL (store logos and
/// menu photos are public storefront content, and a payment-proof URL is
/// only ever disclosed to the tenant who uploaded it and the platform
/// reviewers of that tenant's payment): the anti-enumeration mechanism is
/// the unguessable 256-bit GUID file name — there is no listing, no
/// sequential name and no directory browsing, so a URL is a capability.
/// Responses carry the magic-byte-derived Content-Type and
/// X-Content-Type-Options: nosniff, and file names are strictly validated
/// (GUID + known extension) before any path is built, so traversal is
/// impossible by construction.
///
/// DELETE /media/files/{tenantScope}/{fileName} (D-146B) — removes an
/// uploaded file so abandoned/replaced uploads stop orphaning forever.
/// Tenant-scoped by construction: the scope in the path must be the
/// caller's OWN resolved tenant (anything else is the same plain 404 as a
/// missing file — no cross-tenant existence oracle), and permission-gated
/// on a fresh store.manage OR catalog.manage check (the two surfaces whose
/// writes reference uploaded images; payment proofs are deleted by the
/// same gate — a proof is tenant data its managers own). Idempotent:
/// deleting an already-gone file answers 204 like a successful delete.
/// There is deliberately NO automatic cleanup of replaced branding/product
/// images: the platform keeps no reference count, and one uploaded file
/// may legitimately be referenced from several places (logo and cover,
/// several products) — deleting on replace could break a live reference.
/// Explicit delete is the safe cleanup path.
/// </summary>
public static class MediaEndpoints
{
    /// <summary>Registers the media options + the local-disk storage implementation.</summary>
    public static IServiceCollection AddMediaStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MediaOptions>(configuration.GetSection(MediaOptions.SectionName));
        services.AddSingleton<IFileStorage, LocalFileStorage>();
        return services;
    }

    public static WebApplication MapMedia(this WebApplication app)
    {
        app.MapPost("/media/upload", async (HttpContext http, IFileStorage storage,
            ICurrentTenant tenant, IOptions<MediaOptions> options, CancellationToken ct) =>
        {
            var maxBytes = options.Value.MaxBytes;
            // Raise the host's global 1 MB JSON ceiling for this route only
            // (the catalog-import precedent): the file cap + multipart framing.
            var sizeFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
                sizeFeature.MaxRequestBodySize = maxBytes + 1024 * 1024;

            if (!http.Request.HasFormContentType)
                return Problem("media.invalid_request", "A multipart/form-data upload is required.", StatusCodes.Status400BadRequest);
            var form = await http.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null)
                return Problem("media.file_required", "A file must be provided in the 'file' form field.", StatusCodes.Status400BadRequest);
            var purpose = form["purpose"].ToString();

            // Bounded read: never buffer more than the cap + 1 byte, so an
            // oversize body is refused without being held in memory whole.
            await using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes + 1) break;
            }
            var content = buffer.ToArray();

            var validation = MediaFileValidator.Validate(purpose, file.ContentType, content, maxBytes);
            if (!validation.IsValid)
                return Problem(validation.ErrorCode!, validation.ErrorMessage!, validation.StatusCode);

            var kind = validation.Kind!.Value;
            var fileName = $"{Guid.NewGuid():N}{MediaFileValidator.ExtensionOf(kind)}";
            // Tenant scope: the caller's own resolved tenant (RequireTenant
            // below guarantees resolution). The scope is an opaque folder
            // name, never user input, so uploads cannot cross tenants.
            var tenantScope = tenant.RequiredId.ToString("N");
            var key = $"{tenantScope}/{fileName}";
            await storage.SaveAsync(key, content, ct);
            return Results.Ok(new
            {
                url = $"/media/files/{key}",
                fileName,
                contentType = MediaFileValidator.ContentTypeOf(kind),
                sizeBytes = (long)content.Length,
            });
        }).RequireAuthorization().RequireTenant().DisableAntiforgery();

        app.MapGet("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            HttpContext http, IFileStorage storage, CancellationToken ct) =>
        {
            // Strict shape: a 32-hex tenant scope and a GUID file name with a
            // known raster/PDF extension. Anything else is a plain 404 — the
            // route never confirms what exists.
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName))
                return Results.NotFound();
            var found = await storage.ReadAsync($"{tenantScope}/{fileName}", ct);
            if (found is null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.File(found.Value.Content, found.Value.ContentType);
        }).AllowAnonymous();

        app.MapDelete("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            IFileStorage storage, ICurrentTenant tenant, IPermissionChecker permissions, CancellationToken ct) =>
        {
            // Own-tenant scope only, strict file shape — every other answer
            // is the identical 404 (foreign scope ≡ missing file).
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName)
                || !string.Equals(tenantScope, tenant.RequiredId.ToString("N"), StringComparison.Ordinal))
                return Results.NotFound();
            var allowed = await permissions.HasFreshPermissionAsync("store.manage", ct)
                || await permissions.HasFreshPermissionAsync("catalog.manage", ct);
            if (!allowed) return Results.Forbid();
            await storage.DeleteAsync($"{tenantScope}/{fileName}", ct);
            return Results.NoContent();
        }).RequireAuthorization().RequireTenant();

        return app;
    }

    private static bool IsHexScope(string value)
        => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsGuidFileName(string value)
    {
        var dot = value.LastIndexOf('.');
        if (dot <= 0) return false;
        var ext = value[dot..];
        if (ext is not (".jpg" or ".png" or ".webp" or ".pdf")) return false;
        return Guid.TryParseExact(value[..dot], "N", out _);
    }

    private static IResult Problem(string code, string message, int status)
        => ProblemDetailsFactory.Create(code, message, status, Activity.Current?.Id);
}
