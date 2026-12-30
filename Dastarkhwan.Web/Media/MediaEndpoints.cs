using System.Diagnostics;
using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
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
/// POST /media/upload — authenticated tenant user holding the fresh
/// permission for the upload's purpose (audit C-A01/E-01: store.manage for
/// logo/cover, catalog.manage for menu-item, subscription.payments.submit
/// for payment-proof — the same permissions as the writes that reference
/// the URL), rate-limited by tenant.write, writing only into the caller's
/// OWN tenant scope. Multipart form:
/// field "file", field "purpose" ∈ {store-logo, store-cover, menu-item,
/// payment-proof}. Answers 200 { url, fileName, contentType, sizeBytes }.
///
/// GET /media/files/{tenantScope}/{fileName} — serves a stored file.
/// PRIVATE BY DEFAULT (review R3 H-1): only files whose purpose sidecar
/// says store-logo/store-cover/menu-item are anonymous public assets.
/// Payment proofs and legacy files with no/unknown sidecar serve only
/// to the owning tenant or a platform reviewer (private, no-store;
/// proofs as attachment); everyone else gets the identical 404. The
/// anti-enumeration mechanism remains the unguessable 256-bit GUID file
/// name — no listing, no sequential name, no directory browsing.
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
/// Explicit delete is the safe cleanup path. Phase 0 (2026-12-21):
/// deleting the file that is the shop's live logo/cover clears that
/// reference in the same act (store.manage required for that leg), so
/// the storefront never dangles a deleted picture; if the reference
/// cannot be cleared the file is kept and the refusal is plain.
/// </summary>
public static class MediaEndpoints
{
    // MVP-03: quota check + save must be atomic per tenant within this
    // process (single-VPS deployment), or parallel uploads could each
    // pass the check and jointly overshoot. One semaphore per tenant
    // scope; scopes are bounded by tenant count.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>
        UploadLocks = new();

    /// <summary>Registers the media options + the local-disk storage implementation.</summary>
    public static IServiceCollection AddMediaStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MediaOptions>()
            .Bind(configuration.GetSection(MediaOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.StoragePath),
                "Media:StoragePath must be configured (env Media__StoragePath).")
            // Ceiling aligned with the edge (review R1-07e): Caddy caps
            // request bodies at 7MB (deploy/caddy/Caddyfile request_body),
            // so a larger Media:MaxBytes would only earn silent edge
            // rejections. Raising uploads means raising BOTH together.
            .Validate(o => o.MaxBytes is >= 1024 and <= 6L * 1024 * 1024,
                "Media:MaxBytes must be between 1 KB and 6 MB (env Media__MaxBytes); " +
                "the Caddy edge body cap is 7MB — raise both together.")
            // MVP-03: no unlimited setting exists. A zero/negative quota
            // is a misconfiguration and fails startup plainly instead of
            // failing open unbounded on the shared VPS disk.
            .Validate(o => o.TenantQuotaBytes >= o.MaxBytes && o.TenantQuotaBytes <= 100L * 1024 * 1024 * 1024,
                "Media:TenantQuotaBytes must be at least Media:MaxBytes and at most 100 GB " +
                "(env Media__TenantQuotaBytes); there is no unlimited value.")
            .ValidateOnStart();
        services.AddSingleton<IFileStorage, LocalFileStorage>();
        services.AddSingleton<RemoteImageFetcher>();
        // Plan/billing Phase 4: proof-beyond-shape verifier for
        // Subscription's submit path (stored file + payment-proof
        // purpose sidecar, own tenant scope).
        services.AddSingleton<IPaymentProofVerifier, MediaPaymentProofVerifier>();
        // Phase 2 Lane C: prove the media root is writable at startup.
        // A volume mounted with the wrong ownership otherwise fails only
        // on the first customer upload, long after the deploy looked green.
        services.AddHostedService<MediaStorageStartupCheck>();
        return services;
    }

    public static WebApplication MapMedia(this WebApplication app)
    {
        app.MapPost("/media/upload", async (HttpContext http, IFileStorage storage,
            ICurrentTenant tenant, IBranchAccessGuard permissions,
            IOptions<MediaOptions> options, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var maxBytes = options.Value.MaxBytes;
            // Raise the host's global 1 MB JSON ceiling for this route only:
            // the file cap + multipart framing.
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

            // Purpose permission gate (C-A01/E-01), checked fresh before
            // anything is stored. Note the multipart body has already been
            // parsed by ReadFormAsync above (bounded by the form/body size
            // limits) — the gate prevents storage, not buffering. An
            // unknown purpose falls through to the validator's
            // media.invalid_purpose refusal below.
            // D-153 R-01: media is a tenant-wide surface — tenant-scope
            // permission only; a branch catalog.manage grant (ambient union
            // via X-Branch-Id) must never unlock upload/read/delete.
            if (MediaFileValidator.RequiredPermissionForPurpose(purpose) is { } required
                && !await permissions.HasTenantPermissionAsync(required, fresh: true, ct))
                return Problem("media.forbidden",
                    "You do not have permission to upload this kind of file.",
                    StatusCodes.Status403Forbidden);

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

            return await StoreValidatedAsync(storage, tenant, options, loggerFactory,
                purpose, file.ContentType, content, ct);
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write").DisableAntiforgery();

        // Food-editor Concept A (2026-12-30): paste an image LINK and the
        // server copies the picture into the shop's own media storage —
        // never a hotlink the customer page depends on. The fetch is the
        // SSRF boundary (RemoteImageFetcher: https/443 only, every DNS
        // answer public, connection pinned to a validated address,
        // redirects re-validated, type/size/timeout capped); the bytes
        // then go through the exact upload tail (magic bytes, metadata
        // strip, variants, quota). Public purposes only: a payment
        // proof must be the tenant's own upload, never a fetched URL.
        app.MapPost("/media/import-url", async (HttpContext http, IFileStorage storage,
            ICurrentTenant tenant, IBranchAccessGuard permissions,
            IOptions<MediaOptions> options, ILoggerFactory loggerFactory,
            RemoteImageFetcher fetcher, CancellationToken ct) =>
        {
            ImportUrlRequest? body;
            try { body = await http.Request.ReadFromJsonAsync<ImportUrlRequest>(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { body = null; }
            if (body is null)
                return Problem("media.invalid_request", "Send the picture link and what it is for.", StatusCodes.Status400BadRequest);
            var purpose = body.Purpose ?? "";
            if (!MediaFileValidator.IsPublicPurpose(purpose))
                return Problem("media.invalid_purpose",
                    "A picture link can only be used for a shop logo, cover or menu picture.",
                    StatusCodes.Status400BadRequest);
            if (MediaFileValidator.RequiredPermissionForPurpose(purpose) is { } required
                && !await permissions.HasTenantPermissionAsync(required, fresh: true, ct))
                return Problem("media.forbidden",
                    "You do not have permission to add this kind of picture.",
                    StatusCodes.Status403Forbidden);
            // Quota precheck BEFORE the outbound fetch: a full photo
            // space must not spend a remote request (or be usable as a
            // fetch oracle) for a picture that cannot be stored. The
            // exact check still runs under the upload lock in
            // StoreValidatedAsync — this only refuses the hopeless case.
            var quota = options.Value.TenantQuotaBytes;
            var usage = await storage.GetTenantUsageBytesAsync(tenant.RequiredId.ToString("N"), ct);
            if (usage is null)
                return Problem("media.usage_unknown",
                    "Photo space could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            if (usage.Value >= quota)
                return Problem("media.quota_exceeded",
                    $"Photo space is full: {usage.Value / (1024 * 1024)} MB of {quota / (1024 * 1024)} MB used. " +
                    "Delete pictures you no longer use, then try again.",
                    StatusCodes.Status413PayloadTooLarge);
            var fetched = await fetcher.FetchAsync(body.Url, options.Value.MaxBytes, ct);
            if (!fetched.IsValid)
                return Problem(fetched.ErrorCode!, fetched.ErrorMessage!, fetched.StatusCode);
            return await StoreValidatedAsync(storage, tenant, options, loggerFactory,
                purpose, fetched.ContentType, fetched.Content!, ct);
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write").DisableAntiforgery();

        // MVP-03: the tenant's own photo-space usage, visible before an
        // upload hits the quota. Own tenant only (scope is resolved,
        // never supplied); any of the media-referencing permissions.
        app.MapGet("/media/usage", async (IFileStorage storage, ICurrentTenant tenant,
            IBranchAccessGuard permissions, IOptions<MediaOptions> options, CancellationToken ct) =>
        {
            var allowed = await permissions.HasTenantPermissionAsync("store.view", fresh: false, ct)
                || await permissions.HasTenantPermissionAsync("store.manage", fresh: false, ct)
                || await permissions.HasTenantPermissionAsync("catalog.manage", fresh: false, ct)
                || await permissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct);
            if (!allowed) return Results.Forbid();
            var usage = await storage.GetTenantUsageBytesAsync(tenant.RequiredId.ToString("N"), ct);
            if (usage is null)
                return Problem("media.usage_unknown",
                    "Photo space could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(new { usageBytes = usage.Value, quotaBytes = options.Value.TenantQuotaBytes });
        }).RequireAuthorization().RequireTenant();

        app.MapGet("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            HttpContext http, IFileStorage storage, ICurrentTenant tenant,
            IPermissionChecker permissions, IBranchAccessGuard tenantPermissions,
            CancellationToken ct) =>
        {
            // Strict shape: a 32-hex tenant scope and a GUID file name with a
            // known raster/PDF extension. Anything else is a plain 404 — the
            // route never confirms what exists.
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName))
                return Results.NotFound();
            var key = $"{tenantScope}/{fileName}";
            // Q-15a (L10-05): a variant that was never generated (legacy
            // upload, or an original narrower than the width) serves the
            // ORIGINAL bytes instead of 404ing, so a storefront srcSet
            // candidate is always safe. Purpose/privacy then follow the
            // original file exactly.
            if (MediaImageVariants.TryParseVariant(fileName, out var variantStem, out _)
                && await storage.ReadAsync(key, ct) is null)
            {
                foreach (var ext in new[] { ".jpg", ".png", ".webp" })
                {
                    var originalKey = $"{tenantScope}/{variantStem}{ext}";
                    if (await storage.ReadAsync(originalKey, ct) is not null)
                    {
                        key = originalKey;
                        break;
                    }
                }
            }
            var purpose = await storage.ReadPurposeAsync(key, ct);
            // C-A02/E-02 + review R3 (H-1): PRIVATE BY DEFAULT. Only a
            // file whose sidecar purpose is store-logo/store-cover/
            // menu-item is public. A payment proof — and any legacy file
            // with no/unknown sidecar (legacy image proofs are exactly
            // the sensitive case) — serves only to the owning tenant or a
            // platform reviewer, private + no-store; proofs also as
            // attachment. Everyone else gets the identical 404.
            if (!MediaFileValidator.IsPublicPurpose(purpose))
            {
                var isProof = purpose == MediaFileValidator.PurposePaymentProof
                    || fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                var ownTenant = tenant.IsResolved
                    && string.Equals(tenantScope, tenant.Id?.ToString("N"), StringComparison.Ordinal);
                var allowed = ownTenant
                    ? await tenantPermissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct)
                        || await tenantPermissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: false, ct)
                        || await tenantPermissions.HasTenantPermissionAsync("store.manage", fresh: false, ct)
                        || await tenantPermissions.HasTenantPermissionAsync("catalog.manage", fresh: false, ct)
                    : await permissions.HasPlatformPermissionAsync("platform.subscriptions.manage", ct);
                if (!allowed) return Results.NotFound();
                var proof = await storage.ReadAsync(key, ct);
                if (proof is null) return Results.NotFound();
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers.CacheControl = "private, no-store";
                if (isProof)
                    http.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
                return Results.File(proof.Value.Content, proof.Value.ContentType);
            }
            var found = await storage.ReadAsync(key, ct);
            if (found is null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.File(found.Value.Content, found.Value.ContentType);
        }).AllowAnonymous();

        app.MapDelete("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            IFileStorage storage, ICurrentTenant tenant, IBranchAccessGuard permissions,
            IStoreBrandingMediaReferences branding,
            IPaymentProofReferenceReader proofReferences, CancellationToken ct) =>
        {
            // Own-tenant scope only, strict file shape — every other answer
            // is the identical 404 (foreign scope ≡ missing file).
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName)
                || !string.Equals(tenantScope, tenant.RequiredId.ToString("N"), StringComparison.Ordinal))
                return Results.NotFound();
            var canManageStore = await permissions.HasTenantPermissionAsync("store.manage", fresh: true, ct);
            var allowed = canManageStore
                || await permissions.HasTenantPermissionAsync("catalog.manage", fresh: true, ct)
                || await permissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: true, ct);
            if (!allowed) return Results.Forbid();
            // Plan/billing Phase 4 deletion guard: a proof attached
            // to a payment still awaiting review cannot be deleted
            // out from under the operator verifying it. Decided
            // payments' proofs and never-submitted uploads delete
            // normally. Fail-safe: if the reference check itself
            // fails, the file is kept and the refusal is plain.
            var mediaUrlForProof = $"/media/files/{tenantScope}/{fileName}";
            try
            {
                if (await storage.ReadPurposeAsync($"{tenantScope}/{fileName}", ct)
                        == MediaFileValidator.PurposePaymentProof
                    && await proofReferences.IsProofAwaitingReviewAsync(
                        tenant.RequiredId, mediaUrlForProof, ct))
                    return Problem("media.in_use",
                        "This receipt is attached to a payment that is still being checked. It can be deleted after that payment is decided.",
                        StatusCodes.Status409Conflict);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Problem("media.in_use",
                    "This file could not be checked just now and was not deleted. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            // Phase 0 dangling-reference guard: a live logo/cover file
            // is cleared from the shop in the same act (store.manage
            // leg); without it, or if clearing fails, the file stays.
            var mediaUrl = $"/media/files/{tenantScope}/{fileName}";
            try
            {
                if (await branding.IsBrandingMediaReferencedAsync(tenant.RequiredId, mediaUrl, ct))
                {
                    if (!canManageStore)
                        return Problem("media.in_use",
                            "This picture is your shop logo or cover. Ask someone who can manage the shop to remove it there first.",
                            StatusCodes.Status409Conflict);
                    await branding.ClearBrandingMediaReferenceAsync(tenant.RequiredId, mediaUrl, ct);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Problem("media.in_use",
                    "This picture is used by your shop and could not be removed just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            await storage.DeleteAsync($"{tenantScope}/{fileName}", ct);
            // Q-15a: variants die with their original.
            foreach (var width in MediaImageVariants.Widths)
                await storage.DeleteAsync(
                    $"{tenantScope}/{MediaImageVariants.VariantFileName(fileName, width)}", ct);
            return Results.NoContent();
        }).RequireAuthorization().RequireTenant();

        return app;
    }

    private sealed record ImportUrlRequest(string? Url, string? Purpose);

    /// <summary>The shared store tail for uploads and link imports:
    /// magic-byte validation, metadata strip, variants, quota-locked
    /// save. One path, so a fetched picture can never be stored under
    /// weaker rules than an uploaded one.</summary>
    private static async Task<IResult> StoreValidatedAsync(
        IFileStorage storage, ICurrentTenant tenant, IOptions<MediaOptions> options,
        ILoggerFactory loggerFactory, string purpose, string? claimedContentType,
        byte[] content, CancellationToken ct)
    {
        var maxBytes = options.Value.MaxBytes;
        var validation = MediaFileValidator.Validate(purpose, claimedContentType, content, maxBytes);
        if (!validation.IsValid)
            return Problem(validation.ErrorCode!, validation.ErrorMessage!, validation.StatusCode);

        var kind = validation.Kind!.Value;
        // MVP-02: public originals are cleaned of EXIF/GPS and other
        // camera metadata before anything is stored. Private payment
        // proofs are NEVER touched — their bytes stay as submitted.
        // An image that cannot be cleaned with certainty is refused
        // plainly instead of being published with its metadata.
        if (MediaFileValidator.IsPublicPurpose(purpose))
        {
            var cleaned = MediaMetadataStripper.Strip(content, kind);
            if (cleaned is null)
                return Problem("media.image_unreadable",
                    "This picture could not be read safely. Please try a different JPG, PNG or WebP picture.",
                    StatusCodes.Status400BadRequest);
            content = cleaned;
        }
        var fileName = $"{Guid.NewGuid():N}{MediaFileValidator.ExtensionOf(kind)}";
        // Tenant scope: the caller's own resolved tenant (RequireTenant
        // below guarantees resolution). The scope is an opaque folder
        // name, never user input, so uploads cannot cross tenants.
        var tenantScope = tenant.RequiredId.ToString("N");
        var key = $"{tenantScope}/{fileName}";
        // Q-15a (L10-05): responsive WebP variants for PUBLIC images
        // only (never payment proofs), generated from the CLEANED
        // original and stored beside it under "{stem}-{width}.webp"
        // with the same purpose sidecar. Best-effort: generation
        // failure leaves the original serving and the variant route
        // falls back to it.
        var generated = MediaFileValidator.IsPublicPurpose(purpose)
            ? MediaImageVariants.Generate(content)
            : Array.Empty<(int Width, byte[] Content)>();
        var newBytes = (long)content.Length + generated.Sum(v => (long)v.Content.Length);

        // MVP-03 per-tenant quota: check + save under the tenant's
        // upload lock. Unknown usage refuses (fail-safe) — an upload
        // is never admitted on a guess. Over-quota refuses plainly
        // with the numbers; existing files keep serving untouched.
        var quota = options.Value.TenantQuotaBytes;
        var gate = UploadLocks.GetOrAdd(tenantScope, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var usage = await storage.GetTenantUsageBytesAsync(tenantScope, ct);
            if (usage is null)
                return Problem("media.usage_unknown",
                    "Photo space could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            if (usage.Value + newBytes > quota)
                return Problem("media.quota_exceeded",
                    $"Photo space is full: {usage.Value / (1024 * 1024)} MB of {quota / (1024 * 1024)} MB used. " +
                    "Delete pictures you no longer use, then try again.",
                    StatusCodes.Status413PayloadTooLarge);
            await storage.SaveAsync(key, content, purpose, ct);
            var variants = new List<object>();
            foreach (var (width, bytes) in generated)
            {
                var variantName = MediaImageVariants.VariantFileName(fileName, width);
                await storage.SaveAsync($"{tenantScope}/{variantName}", bytes, purpose, ct);
                variants.Add(new { width, url = $"/media/files/{tenantScope}/{variantName}" });
            }
            var usedAfter = usage.Value + newBytes;
            // MVP-03 alerting hook: crossing 90% of quota logs a
            // structured warning (ids/numbers only) for the
            // monitoring forwarder / log alerting; the platform ops
            // health surface carries the same totals for polling.
            if (usedAfter * 10 >= quota * 9)
                loggerFactory.CreateLogger("Dastarkhwan.MediaQuota").LogWarning(
                    "Media quota alert: tenant {TenantId} at {UsedBytes} of {QuotaBytes} bytes (>=90%).",
                    tenant.RequiredId, usedAfter, quota);
            return Results.Ok(new
            {
                url = $"/media/files/{key}",
                fileName,
                contentType = MediaFileValidator.ContentTypeOf(kind),
                sizeBytes = (long)content.Length,
                variants,
                // MVP-03: usage visible to the uploader after every
                // upload, so "photo space" is never a surprise.
                usageBytes = usedAfter,
                quotaBytes = quota,
            });
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool IsHexScope(string value)
        => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsGuidFileName(string value)
    {
        // Q-15a: variant names ("{guid}-320.webp") are servable shapes.
        if (MediaImageVariants.TryParseVariant(value, out _, out _)) return true;
        var dot = value.LastIndexOf('.');
        if (dot <= 0) return false;
        var ext = value[dot..];
        if (ext is not (".jpg" or ".png" or ".webp" or ".pdf")) return false;
        return Guid.TryParseExact(value[..dot], "N", out _);
    }

    private static IResult Problem(string code, string message, int status)
        => ProblemDetailsFactory.Create(code, message, status, Activity.Current?.Id);
}

/// <summary>
/// Plan/billing Phase 4 <see cref="IPaymentProofVerifier"/> over the
/// host media storage: the URL must name a stored file in the
/// caller's own tenant scope whose purpose sidecar says
/// payment-proof. Shape alone (Subscription's validator) cannot
/// prove either fact. Legacy files with no sidecar answer false —
/// a proof submitted today was uploaded through the purpose-gated
/// upload and always carries one. Any storage failure answers
/// false (fail closed), never a guess.
/// </summary>
public sealed class MediaPaymentProofVerifier : IPaymentProofVerifier
{
    private readonly IFileStorage _storage;

    public MediaPaymentProofVerifier(IFileStorage storage) => _storage = storage;

    public async Task<bool> IsStoredPaymentProofAsync(Guid tenantId, string proofUrl,
        CancellationToken ct = default)
    {
        try
        {
            var parts = proofUrl.Trim().Split('/');
            if (parts.Length != 5 || parts[0].Length != 0
                || parts[1] != "media" || parts[2] != "files") return false;
            if (!string.Equals(parts[3], tenantId.ToString("N"),
                    StringComparison.Ordinal)) return false;
            var key = $"{parts[3]}/{parts[4]}";
            if (await _storage.ReadPurposeAsync(key, ct)
                    != MediaFileValidator.PurposePaymentProof) return false;
            return await _storage.ReadAsync(key, ct) is not null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
