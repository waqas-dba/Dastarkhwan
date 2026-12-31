using System.Diagnostics;
using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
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
/// GET /media/list (media lifecycle) — the caller's OWN tenant files
/// with purpose, size (variants folded in) and where each is used
/// (branding / catalog product+deal+live published snapshot /
/// payment-proof reference scan), purpose-scoped by the caller's
/// manage permissions, so unused uploads are discoverable instead
/// of orphaning against quota. Paged (?skip=&take=, take capped at
/// 200, totalCount always answers the full visible count) and
/// rate-limited by tenant.write — the reference scan is the
/// expensive read on this surface. Unknown storage/reference state
/// answers 503, never a guessed list.
///
/// DELETE /media/files/{tenantScope}/{fileName} (D-146B, media
/// lifecycle) — removes an UNUSED uploaded file. Tenant-scoped by
/// construction: the scope in the path must be the caller's OWN
/// resolved tenant (anything else is the same plain 404 as a missing
/// file — no cross-tenant existence oracle). Permission is
/// purpose-scoped and fresh: store.manage deletes logo/cover,
/// catalog.manage menu pictures, subscription.payments.submit
/// proofs; legacy unknown-purpose files delete under store/catalog.
/// A file still referenced as logo/cover, a food/deal photo
/// (including only inside the LIVE published menu snapshot), or a
/// payment receipt is refused 409 naming where it is used — remove
/// it there first; a failed reference scan keeps the file (503).
/// Scan + removal run under the per-tenant media assignment lock
/// (see IMediaReferenceVerifier), the same lock referencing writes
/// hold from check through save, so assign/delete cannot race.
/// There is deliberately NO automatic cleanup on replace: one file
/// may legitimately be referenced from several places, and explicit
/// delete of an unused file is the safe cleanup path.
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
        services.AddSingleton<IMediaReferenceVerifier, MediaReferenceVerifier>();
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

        // Media lifecycle: the shop's photo library — every stored
        // file of the caller's OWN tenant with purpose, size and
        // where it is used (reference scan: branding, catalog
        // products/deals, payment proofs), so orphans are
        // discoverable and deletable instead of eating quota
        // invisibly. Purpose-scoped visibility: a caller sees only
        // the kinds they may manage (proofs never list for
        // catalog/store-only staff; legacy unknown-purpose files list
        // for store/catalog managers for cleanup).
        app.MapGet("/media/list", async (int? skip, int? take,
            IFileStorage storage, ICurrentTenant tenant,
            IBranchAccessGuard permissions, IOptions<MediaOptions> options,
            IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
            IPaymentProofReferenceReader proofReferences, CancellationToken ct) =>
        {
            var canStore = await permissions.HasTenantPermissionAsync("store.manage", fresh: false, ct);
            var canCatalog = await permissions.HasTenantPermissionAsync("catalog.manage", fresh: false, ct);
            var canProof = await permissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: false, ct)
                || await permissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct);
            if (!canStore && !canCatalog && !canProof) return Results.Forbid();
            var scope = tenant.RequiredId.ToString("N");
            var files = await storage.ListTenantFilesAsync(scope, ct);
            var usage = await storage.GetTenantUsageBytesAsync(scope, ct);
            if (files is null || usage is null)
                return Problem("media.usage_unknown",
                    "Your saved photos could not be loaded just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            Dictionary<string, List<string>> usedWhere;
            try
            {
                usedWhere = await ScanReferencesAsync(tenant.RequiredId, branding, catalog, proofReferences, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Problem("media.usage_unknown",
                    "Your saved photos could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            bool Visible(string? purpose) => purpose switch
            {
                MediaFileValidator.PurposeStoreLogo or MediaFileValidator.PurposeStoreCover => canStore,
                MediaFileValidator.PurposeMenuItem => canCatalog,
                MediaFileValidator.PurposePaymentProof => canProof,
                // Legacy unknown-purpose IMAGE: cleanup visibility for
                // store/catalog managers. A legacy PDF never reaches
                // here as unknown — EffectivePurpose reads it as the
                // payment proof it can only be, so it lists (and
                // deletes) under proof permission only, exactly like
                // the private read treats it.
                _ => canStore || canCatalog,
            };
            var visible = files
                .Select(f => (File: f, Purpose: EffectivePurpose(f.Purpose, f.FileName)))
                .Where(x => Visible(x.Purpose))
                .ToArray();
            // Bounded page (media review): one response never carries
            // an unbounded library; totalCount keeps the full visible
            // count honest so the client can page or say so.
            var pageSkip = Math.Max(0, skip ?? 0);
            var pageTake = Math.Clamp(take ?? 200, 1, 200);
            var items = visible.Skip(pageSkip).Take(pageTake).Select(x =>
            {
                var f = x.File;
                var url = $"/media/files/{scope}/{f.FileName}";
                return new
                {
                    url,
                    fileName = f.FileName,
                    purpose = x.Purpose,
                    sizeBytes = f.SizeBytes,
                    contentType = f.ContentType,
                    uploadedAtUtc = f.ModifiedAtUtc,
                    usedWhere = usedWhere.GetValueOrDefault(url) ?? new List<string>(),
                };
            }).ToArray();
            return Results.Ok(new
            {
                items,
                totalCount = visible.Length,
                skip = pageSkip,
                take = pageTake,
                usageBytes = usage.Value,
                quotaBytes = options.Value.TenantQuotaBytes,
            });
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");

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
                // Purpose-scoped read: a payment proof is billing
                // data — catalog/store picture managers do NOT read
                // it. Legacy unknown-purpose files keep the wider
                // own-tenant read (they may be old branding), minus
                // catalog.manage.
                var allowed = ownTenant
                    ? await tenantPermissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct)
                        || await tenantPermissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: false, ct)
                        || (!isProof && purpose is null
                            && await tenantPermissions.HasTenantPermissionAsync("store.manage", fresh: false, ct))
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
            // Content-addressed by GUID name, but revalidation still
            // saves the body on repeat views: strong ETag over the
            // exact bytes served (variant fallback included).
            var etag = "\"" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(found.Value.Content)) + "\"";
            http.Response.Headers.ETag = etag;
            if (http.Request.Headers.IfNoneMatch.ToString() == etag)
                return Results.StatusCode(StatusCodes.Status304NotModified);
            return Results.File(found.Value.Content, found.Value.ContentType);
        }).AllowAnonymous();

        app.MapDelete("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            IFileStorage storage, ICurrentTenant tenant, IBranchAccessGuard permissions,
            IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
            IPaymentProofReferenceReader proofReferences, CancellationToken ct) =>
        {
            // Own-tenant scope only, strict file shape — every other answer
            // is the identical 404 (foreign scope \u2261 missing file).
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName)
                || !string.Equals(tenantScope, tenant.RequiredId.ToString("N"), StringComparison.Ordinal))
                return Results.NotFound();
            var canStore = await permissions.HasTenantPermissionAsync("store.manage", fresh: true, ct);
            var canCatalog = await permissions.HasTenantPermissionAsync("catalog.manage", fresh: true, ct);
            var canProof = await permissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: true, ct);
            if (!canStore && !canCatalog && !canProof) return Results.Forbid();
            // Assign/delete race lock: purpose read, reference scan
            // and removal are one act against referencing writes
            // (product/branding/proof/publish hold the same lock from
            // their stored-file check through their save).
            await using var mediaLock = await MediaTenantLocks.AcquireAsync(tenantScope, ct);
            // Purpose-scoped delete: the permission that could upload
            // this kind is the one that may delete it — catalog.manage
            // never deletes a payment proof, store.manage never
            // deletes a menu photo. Legacy unknown-purpose IMAGES
            // delete under store/catalog (cleanup); a legacy PDF is
            // a payment proof by construction (EffectivePurpose) and
            // deletes under proof permission only — the same reading
            // the private GET and the library list apply.
            var purpose = EffectivePurpose(
                await storage.ReadPurposeAsync($"{tenantScope}/{fileName}", ct), fileName);
            var purposeAllowed = purpose switch
            {
                MediaFileValidator.PurposeStoreLogo or MediaFileValidator.PurposeStoreCover => canStore,
                MediaFileValidator.PurposeMenuItem => canCatalog,
                MediaFileValidator.PurposePaymentProof => canProof,
                _ => canStore || canCatalog,
            };
            if (!purposeAllowed) return Results.Forbid();
            // Reference guard (media lifecycle): a file still used as
            // logo/cover, a food/deal photo, or a payment receipt is
            // NEVER deleted out from under its reference — the refusal
            // names where it is used so the owner removes it there
            // first. Scan failure keeps the file (503), never guesses.
            var mediaUrl = $"/media/files/{tenantScope}/{fileName}";
            try
            {
                var usedWhere = await ScanReferencesAsync(
                    tenant.RequiredId, branding, catalog, proofReferences, ct);
                if (usedWhere.TryGetValue(mediaUrl, out var where) && where.Count > 0)
                    return Problem("media.in_use",
                        $"This picture is still used: {string.Join(", ", where)}. Remove it there first, then delete it.",
                        StatusCodes.Status409Conflict);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Problem("media.in_use",
                    "This file could not be checked just now and was not deleted. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            await storage.DeleteAsync($"{tenantScope}/{fileName}", ct);
            // Q-15a: variants die with their original.
            foreach (var width in MediaImageVariants.Widths)
                await storage.DeleteAsync(
                    $"{tenantScope}/{MediaImageVariants.VariantFileName(fileName, width)}", ct);
            return Results.NoContent();
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");

        return app;
    }

    private sealed record ImportUrlRequest(string? Url, string? Purpose);

    /// <summary>Reference scan over the three referencing modules:
    /// media URL -> plain where-used labels. One definition for the
    /// library list and the delete guard, so they can never disagree
    /// about whether a file is used.</summary>
    private static async Task<Dictionary<string, List<string>>> ScanReferencesAsync(
        Guid tenantId, IStoreBrandingMediaReferences branding,
        ICatalogMediaReferences catalog, IPaymentProofReferenceReader proofReferences,
        CancellationToken ct)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string url, string where)
        {
            if (!map.TryGetValue(url, out var list)) map[url] = list = new List<string>();
            if (!list.Contains(where)) list.Add(where);
        }
        foreach (var r in await branding.ListBrandingMediaReferencesAsync(tenantId, ct))
            Add(r.MediaUrl, r.UsedWhere);
        foreach (var r in await catalog.ListCatalogMediaReferencesAsync(tenantId, ct))
            Add(r.MediaUrl, r.UsedWhere);
        foreach (var r in await proofReferences.ListProofMediaReferencesAsync(tenantId, ct))
            Add(r.MediaUrl, r.UsedWhere);
        return map;
    }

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
        // Decode/dimension cap on the ORIGINAL (all image purposes,
        // proofs included): magic bytes alone store truncated or
        // decompression-bomb images that then serve forever.
        if (kind != MediaKind.Pdf && !MediaImageVariants.IsDecodableWithinCaps(content))
            return Problem("media.image_unreadable",
                "This picture could not be read safely. It may be damaged or too large in size (width/height). Please try a different JPG, PNG or WebP picture.",
                StatusCodes.Status400BadRequest);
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
            var variants = new List<object>();
            var savedKeys = new List<string>();
            try
            {
                await storage.SaveAsync(key, content, purpose, ct);
                savedKeys.Add(key);
                foreach (var (width, bytes) in generated)
                {
                    var variantName = MediaImageVariants.VariantFileName(fileName, width);
                    await storage.SaveAsync($"{tenantScope}/{variantName}", bytes, purpose, ct);
                    savedKeys.Add($"{tenantScope}/{variantName}");
                    variants.Add(new { width, url = $"/media/files/{tenantScope}/{variantName}" });
                }
            }
            catch (Exception)
            {
                // Partial-save rollback: original/variants that landed
                // before the failure are removed, so a failed upload
                // leaves no orphan eating quota. Rollback ignores the
                // request token — a cancelled upload must not strand
                // its partial files either.
                foreach (var saved in savedKeys)
                {
                    try { await storage.DeleteAsync(saved, CancellationToken.None); }
                    catch { /* best effort; library makes any remainder discoverable */ }
                }
                if (ct.IsCancellationRequested) throw;
                return Problem("media.save_failed",
                    "The picture could not be saved just now. Nothing was changed — please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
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

    /// <summary>Legacy purpose coherence (media review): ONE reading
    /// of a file with no/unknown purpose sidecar, applied by list,
    /// delete and (via its pdf leg) the private read. A PDF could
    /// only ever be stored as a payment proof, so a legacy PDF IS a
    /// proof everywhere — never listable/deletable by picture
    /// managers. A legacy image stays unknown (null): private by
    /// default, cleanup-visible to store/catalog, and NOT assignable
    /// as a new public picture (the reference verifier requires a
    /// known public purpose) — the library says upload it again to
    /// use it, instead of offering a pick the save then refuses.
    /// An unchanged already-referenced legacy value stays
    /// grandfathered on its referencing write.</summary>
    internal static string? EffectivePurpose(string? purpose, string fileName)
        => MediaFileValidator.IsKnownPurpose(purpose) ? purpose
            : fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                ? MediaFileValidator.PurposePaymentProof
                : null;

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

    public Task<IAsyncDisposable> AcquireMediaAssignmentLockAsync(Guid tenantId,
        CancellationToken ct = default)
        => MediaTenantLocks.AcquireAsync(tenantId.ToString("N"), ct);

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

/// <summary>
/// Media lifecycle <see cref="IMediaReferenceVerifier"/> over the host
/// media storage: the URL must name a stored file in the tenant's own
/// scope whose purpose sidecar is one of the allowed purposes. Any
/// storage failure answers false (fail closed), never a guess.
/// </summary>
public sealed class MediaReferenceVerifier : IMediaReferenceVerifier
{
    private readonly IFileStorage _storage;

    public MediaReferenceVerifier(IFileStorage storage) => _storage = storage;

    public Task<IAsyncDisposable> AcquireMediaAssignmentLockAsync(Guid tenantId,
        CancellationToken ct = default)
        => MediaTenantLocks.AcquireAsync(tenantId.ToString("N"), ct);

    public async Task<bool> IsStoredMediaAsync(Guid tenantId, string mediaUrl,
        IReadOnlyCollection<string> allowedPurposes, CancellationToken ct = default)
    {
        try
        {
            var parts = mediaUrl.Trim().Split('/');
            if (parts.Length != 5 || parts[0].Length != 0
                || parts[1] != "media" || parts[2] != "files") return false;
            if (!string.Equals(parts[3], tenantId.ToString("N"),
                    StringComparison.Ordinal)) return false;
            var key = $"{parts[3]}/{parts[4]}";
            var purpose = await _storage.ReadPurposeAsync(key, ct);
            if (purpose is null || !allowedPurposes.Contains(purpose)) return false;
            return await _storage.ReadAsync(key, ct) is not null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>
/// The per-tenant media assignment lock (media review fix): ONE
/// semaphore per tenant scope shared by the delete path (scan +
/// removal) and every referencing write (product/branding/proof
/// check + save, menu publish snapshot). In-process only — the
/// single-VPS deployment, the same boundary the upload quota lock
/// already documents. Scopes are bounded by tenant count.
/// </summary>
internal static class MediaTenantLocks
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>
        Locks = new();

    public static async Task<IAsyncDisposable> AcquireAsync(string tenantScope, CancellationToken ct)
    {
        var gate = Locks.GetOrAdd(tenantScope, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _released;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
