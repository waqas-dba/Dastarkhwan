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
/// payment-proof}; optional descriptiveName / entityKind
/// (product|deal) / entityId shape the Phase A display name
/// ({tenant-slug}-{purpose}-{descriptive}-{suffix}.{ext}, stored in
/// the ".meta.json" sidecar; physical GUID name/URL unchanged).
/// Answers 200 { url, fileName, displayName, lockedPrefix,
/// descriptivePurpose, width, height, uploadedAtUtc, isPrivate,
/// contentType, sizeBytes, variants, usageBytes, quotaBytes } —
/// lockedPrefix ("{slug}-{descriptive}-") is server-supplied on
/// list items and upload/import/rename answers alike, so the
/// client never reconstructs it. POST /media/import-url takes
/// the same naming fields in JSON (public purposes only).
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
/// GET /media/list?scope=public|private (media lifecycle Phase D;
/// default public) — the caller's OWN tenant files, public
/// (logo/cover/menu-item ONLY) and private (payment-proof plus
/// legacy unknown-purpose files) strictly separated by purpose +
/// permission — the same private-by-default classification
/// serving applies, so a legacy file never appears in the public
/// list. Explicit per-item contract: purpose is the stored known
/// purpose or null for legacy (a legacy PDF included — it is
/// never relabelled payment-proof in the list), isLegacy marks
/// purpose-null files, pickable is true only for known purposes
/// in the listed scope (legacy is never pickable as a public
/// picture or a proof), isPrivate and lockedPrefix ride along.
/// Legacy cleanup: legacy images list/read/rename/delete under
/// store/catalog OR proof permission; a legacy PDF lists/reads/
/// deletes under proof permission only and its rename is locked;
/// a known payment proof is proof-permission only throughout.
/// Items carry purpose, size (variants folded in) and where used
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
/// proofs; legacy unknown-purpose files delete under store/catalog
/// or proof permission (private-scope cleanup).
/// A file still referenced as logo/cover, a food/deal photo
/// (including only inside the LIVE published menu snapshot), or a
/// payment receipt is refused 409 naming where it is used — remove
/// it there first; a failed reference scan keeps the file (503).
/// Scan + removal run under the per-tenant media assignment lock
/// (see IMediaReferenceVerifier), the same lock referencing writes
/// hold from check through save, so assign/delete cannot race.
/// There is deliberately NO automatic cleanup on replace: one file
/// may legitimately be referenced from several places, and explicit
/// delete of an unused file is the safe cleanup path. Orphans are
/// never auto-deleted.
///
/// POST /media/files/{tenantScope}/{fileName}/rename { displayName }
/// (Phase A) — renames ONLY the display name in ".meta.json"
/// (atomic); physical key/URL unchanged, tenant prefix + purpose +
/// extension locked server-side, purpose permission fresh, foreign
/// scope is the identical 404, name collision is 409. Payment
/// proofs refuse descriptive rename outright (400
/// media.proof_name_locked): their date-only generated name is
/// locked so no sender/amount/reference words can be encoded.
///
/// Quotas (Phase D): per-tenant quota always enforced; optional
/// Media:GlobalQuotaBytes (0/unset = not configured, dashboard
/// shows not configured) coordinated with it by one process-wide
/// reservation ledger over cached/reconciled usage (original +
/// variants reserved, committed on success, released on failure,
/// deletes subtracted, scans outside the ledger lock and only on
/// unknown/stale cache; single VPS, no Redis).
/// </summary>
public static class MediaEndpoints
{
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
            // Phase D global quota: 0/unset = not configured (no
            // global cap; tenant quota still enforced; dashboard
            // shows not configured). Negative, or a configured cap
            // smaller than one maximum upload, is misconfiguration.
            .Validate(o => o.GlobalQuotaBytes == 0
                    || (o.GlobalQuotaBytes >= o.MaxBytes
                        && o.GlobalQuotaBytes <= 10L * 1024 * 1024 * 1024 * 1024),
                "Media:GlobalQuotaBytes must be 0 (not configured) or between " +
                "Media:MaxBytes and 10 TB (env Media__GlobalQuotaBytes).")
            .ValidateOnStart();
        services.AddSingleton<IFileStorage, LocalFileStorage>();
        // Phase D: one process-wide reservation ledger coordinating
        // tenant + global quotas (single VPS, no Redis).
        services.AddSingleton<MediaQuotaCoordinator>();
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
            IOptions<MediaOptions> options, ILoggerFactory loggerFactory,
            IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
            ITenantService tenants, MediaQuotaCoordinator quotaGate, CancellationToken ct) =>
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

            // Phase A naming inputs (all optional): a draft
            // descriptive label and/or the saved product/deal this
            // picture belongs to. The tenant prefix is always
            // server-derived; these only shape the descriptive
            // words of the display name.
            var naming = new MediaNamingRequest(
                form["descriptiveName"].ToString(),
                form["entityKind"].ToString(),
                form["entityId"].ToString());
            return await StoreValidatedAsync(storage, tenant, options, loggerFactory,
                purpose, file.ContentType, content, naming,
                branding, catalog, tenants, quotaGate, ct);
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
            RemoteImageFetcher fetcher, IStoreBrandingMediaReferences branding,
            ICatalogMediaReferences catalog, ITenantService tenants,
            MediaQuotaCoordinator quotaGate, CancellationToken ct) =>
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
            // Cached/reconciled usage first (review M5); a scan
            // only when the cache is unknown/stale.
            var cached = quotaGate.CachedUsageSnapshot(
                tenant.RequiredId.ToString("N"));
            var usage = cached.TenantBytes
                ?? await storage.GetTenantUsageBytesAsync(tenant.RequiredId.ToString("N"), ct);
            if (usage is null)
                return Problem("media.usage_unknown",
                    "Photo space could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            if (usage.Value >= quota)
                return Problem("media.quota_exceeded",
                    $"Photo space is full: {usage.Value / (1024 * 1024)} MB of {quota / (1024 * 1024)} MB used. " +
                    "Delete pictures you no longer use, then try again.",
                    StatusCodes.Status413PayloadTooLarge);
            // Same hopeless-case precheck for the configured global
            // cap, so a full VPS never spends the outbound fetch.
            if (options.Value.ConfiguredGlobalQuotaBytes is { } globalQuota)
            {
                var rootBytes = cached.GlobalBytes
                    ?? (await storage.GetRootUsageAsync(ct))?.TotalBytes;
                if (rootBytes is null)
                    return Problem("media.usage_unknown",
                        "Photo space could not be checked just now. Please try again in a moment.",
                        StatusCodes.Status503ServiceUnavailable);
                if (rootBytes.Value >= globalQuota)
                    return Problem("media.global_quota_exceeded",
                        "Photo storage for the whole service is full right now. Please try again later or contact support.",
                        StatusCodes.Status413PayloadTooLarge);
            }
            var fetched = await fetcher.FetchAsync(body.Url, options.Value.MaxBytes, ct);
            if (!fetched.IsValid)
                return Problem(fetched.ErrorCode!, fetched.ErrorMessage!, fetched.StatusCode);
            return await StoreValidatedAsync(storage, tenant, options, loggerFactory,
                purpose, fetched.ContentType, fetched.Content!,
                new MediaNamingRequest(body.DescriptiveName, body.EntityKind, body.EntityId),
                branding, catalog, tenants, quotaGate, ct);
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
        // catalog/store-only staff; legacy unknown-purpose files
        // are private-by-default and list only in the private
        // cleanup scope for store/catalog or proof permission).
        app.MapGet("/media/list", async (int? skip, int? take, string? scope,
            IFileStorage storage, ICurrentTenant tenant,
            IBranchAccessGuard permissions, IOptions<MediaOptions> options,
            IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
            IPaymentProofReferenceReader proofReferences, ITenantService tenants,
            CancellationToken ct) =>
        {
            // Phase D public/private separation at the API, one
            // classification with serving (review H2):
            // ?scope=public (default, compat) lists ONLY the
            // known public purposes (logo/cover/menu-item);
            // ?scope=private lists payment proofs AND legacy
            // unknown-purpose files (purpose null, isPrivate true)
            // for cleanup. Enforced by the authoritative
            // ".purpose" sidecar AND the caller's purpose
            // permission — a public-scope response can never carry
            // a proof or a legacy private-by-default file, whatever
            // the client asks, and a legacy file is never pickable
            // as a proof/public picture (the reference/proof
            // verifiers require a known purpose).
            var listScope = string.IsNullOrWhiteSpace(scope)
                ? "public" : scope.Trim().ToLowerInvariant();
            if (listScope is not ("public" or "private"))
                return Problem("media.invalid_scope",
                    "Saved photos can be listed as public or private.",
                    StatusCodes.Status400BadRequest);
            var canStore = await permissions.HasTenantPermissionAsync("store.manage", fresh: false, ct);
            var canCatalog = await permissions.HasTenantPermissionAsync("catalog.manage", fresh: false, ct);
            var canProof = await permissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: false, ct)
                || await permissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct);
            if (listScope == "private"
                    ? !canProof && !canStore && !canCatalog
                    : !canStore && !canCatalog)
                return Results.Forbid();
            var tenantScope = tenant.RequiredId.ToString("N");
            var files = await storage.ListTenantFilesAsync(tenantScope, ct);
            var usage = await storage.GetTenantUsageBytesAsync(tenantScope, ct);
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
            // Scope/visibility judge the EFFECTIVE purpose (a
            // legacy PDF classifies as the proof it can only be,
            // so it lists under proof permission only); the item
            // contract below still reports its stored purpose as
            // null with isLegacy true / pickable false.
            bool Visible(string? purpose) => purpose switch
            {
                MediaFileValidator.PurposeStoreLogo or MediaFileValidator.PurposeStoreCover => canStore,
                MediaFileValidator.PurposeMenuItem => canCatalog,
                MediaFileValidator.PurposePaymentProof => canProof,
                // Legacy unknown-purpose image: private-scope
                // cleanup visibility for store/catalog or proof
                // permission — the same three legs read/rename/
                // delete apply to legacy images.
                _ => canStore || canCatalog || canProof,
            };
            bool InScope(string? purpose) => listScope == "private"
                ? purpose == MediaFileValidator.PurposePaymentProof
                    || purpose is null
                : MediaFileValidator.IsPublicPurpose(purpose);
            var visible = files
                .Select(f => (File: f,
                    StoredPurpose: f.Purpose,
                    Purpose: EffectivePurpose(f.Purpose, f.FileName),
                    IsLegacy: !MediaFileValidator.IsKnownPurpose(f.Purpose)))
                .Where(x => InScope(x.Purpose) && Visible(x.Purpose))
                .ToArray();
            // Locked display-name prefix for legacy fallback names.
            var tenantSlug = await ResolveTenantSlugAsync(
                tenant.RequiredId, branding, tenants, ct);
            // Bounded page (media review): one response never carries
            // an unbounded library; totalCount keeps the full visible
            // count honest so the client can page or say so.
            var pageSkip = Math.Max(0, skip ?? 0);
            var pageTake = Math.Clamp(take ?? 200, 1, 200);
            var items = visible.Skip(pageSkip).Take(pageTake).Select(x =>
            {
                var f = x.File;
                var url = $"/media/files/{tenantScope}/{f.FileName}";
                // Sidecar coherence (M4): a sidecar whose name
                // extension disagrees with the physical file
                // describes another file — none of its fields
                // (name/dimensions/upload time) are trusted.
                var meta = MediaFileNameGenerator.MetadataMatchesPhysical(
                    f.Metadata, f.FileName) ? f.Metadata : null;
                var descriptivePurpose = MediaFileNameGenerator
                    .TrustedDescriptivePurpose(meta, x.Purpose);
                return new
                {
                    url,
                    fileName = f.FileName,
                    // Phase A display fields: sidecar name only
                    // when safe-shaped, extension-coherent and
                    // carrying a slug prefix + purpose segment (a
                    // previous slug after a slug change is kept);
                    // computed tenant-prefixed fallback otherwise.
                    displayName = MediaFileNameGenerator.TrustedDisplayName(
                        meta, tenantSlug, x.Purpose, f.FileName),
                    lockedPrefix = MediaFileNameGenerator.LockedPrefix(
                        tenantSlug, descriptivePurpose),
                    // Explicit legacy contract: purpose is the
                    // stored known purpose or null (legacy PDF
                    // included, never relabelled payment-proof);
                    // isLegacy marks it, pickable is known-purpose
                    // only within the listed scope.
                    purpose = x.IsLegacy ? null : x.StoredPurpose,
                    isLegacy = x.IsLegacy,
                    pickable = !x.IsLegacy,
                    descriptivePurpose,
                    sizeBytes = f.SizeBytes,
                    contentType = f.ContentType,
                    width = meta?.Width,
                    height = meta?.Height,
                    // Missing sidecar/upload time is null, never
                    // the modification time dressed as an upload.
                    uploadedAtUtc = meta?.UploadedAtUtc,
                    isPrivate = !MediaFileValidator.IsPublicPurpose(x.Purpose),
                    usedWhere = usedWhere.GetValueOrDefault(url) ?? new List<string>(),
                };
            }).ToArray();
            return Results.Ok(new
            {
                items,
                scope = listScope,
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
            IStoreBrandingMediaReferences branding, ITenantService tenants,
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
            // Serving efficiency (Phase D): existence/stat/stream
            // only — the whole original is never read into memory
            // for a variant check, an ETag, or a 304.
            var servedVariantFallback = false;
            if (MediaImageVariants.TryParseVariant(fileName, out var variantStem, out _)
                && !await storage.ExistsAsync(key, ct))
            {
                foreach (var ext in new[] { ".jpg", ".png", ".webp" })
                {
                    var originalKey = $"{tenantScope}/{variantStem}{ext}";
                    if (await storage.ExistsAsync(originalKey, ct))
                    {
                        key = originalKey;
                        servedVariantFallback = true;
                        break;
                    }
                }
            }
            var servedFileName = key[(tenantScope.Length + 1)..];
            // One classification everywhere (review H2): unknown/
            // tampered sidecar values read as legacy unknown
            // (null), a legacy PDF as the proof it can only be.
            var purpose = EffectivePurpose(
                await storage.ReadPurposeAsync(key, ct), servedFileName);
            // C-A02/E-02 + review R3 (H-1): PRIVATE BY DEFAULT. Only a
            // file whose sidecar purpose is store-logo/store-cover/
            // menu-item is public. A payment proof — and any legacy file
            // with no/unknown sidecar (legacy image proofs are exactly
            // the sensitive case) — serves only to the owning tenant or a
            // platform reviewer, private + no-store; proofs also as
            // attachment. Everyone else gets the identical 404.
            if (!MediaFileValidator.IsPublicPurpose(purpose))
            {
                var isProof = purpose == MediaFileValidator.PurposePaymentProof;
                var ownTenant = tenant.IsResolved
                    && string.Equals(tenantScope, tenant.Id?.ToString("N"), StringComparison.Ordinal);
                // Purpose-scoped read: a known payment proof —
                // and a legacy PDF, which EffectivePurpose
                // classifies as one — is billing data: proof
                // permission only, catalog/store picture managers
                // do NOT read it. A legacy unknown-purpose IMAGE
                // keeps the wider own-tenant cleanup read
                // (store/catalog or proof permission, the same
                // legs as list/rename/delete) so it can be
                // identified before deletion.
                var allowed = ownTenant
                    ? await tenantPermissions.HasTenantPermissionAsync("subscription.view", fresh: false, ct)
                        || await tenantPermissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: false, ct)
                        || (purpose is null
                            && (await tenantPermissions.HasTenantPermissionAsync("store.manage", fresh: false, ct)
                                || await tenantPermissions.HasTenantPermissionAsync("catalog.manage", fresh: false, ct)))
                    : await permissions.HasPlatformPermissionAsync("platform.subscriptions.manage", ct);
                if (!allowed) return Results.NotFound();
                var proofStat = await storage.StatAsync(key, ct);
                if (proofStat is null) return Results.NotFound();
                var proofStream = await storage.OpenReadAsync(key, ct);
                if (proofStream is null) return Results.NotFound();
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers.CacheControl = "private, no-store";
                if (isProof)
                {
                    // Download under the display name only when the
                    // sidecar name is safe-shaped, extension-
                    // coherent and carries a slug prefix + proof
                    // segment (a previous slug after a slug change
                    // is preserved; review M4); otherwise the
                    // computed tenant-prefixed fallback. Either way
                    // the value is generator-shaped ASCII, safe in
                    // Content-Disposition — a tampered sidecar can
                    // never inject header content.
                    var meta = await storage.ReadMetadataAsync(key, ct);
                    var ownerId = Guid.TryParseExact(tenantScope, "N", out var parsed)
                        ? parsed : Guid.Empty;
                    var tenantSlug = await ResolveTenantSlugAsync(
                        ownerId, branding, tenants, ct,
                        useCurrentTenantName: ownTenant);
                    var downloadName = MediaFileNameGenerator.TrustedDisplayName(
                        meta, tenantSlug, purpose, servedFileName);
                    http.Response.Headers.ContentDisposition =
                        $"attachment; filename=\"{downloadName}\"";
                }
                return Results.File(proofStream, proofStat.ContentType);
            }
            var stat = await storage.StatAsync(key, ct);
            if (stat is null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // Weak ETag from stat (length + last-write), never a
            // full-content hash read. If-None-Match is compared
            // weakly per RFC 9110: W/ prefixes ignored, comma lists
            // and "*" honoured — a match answers 304 with no body
            // and no file read at all.
            if (IfNoneMatchMatches(http.Request.Headers.IfNoneMatch.ToString(), stat.ETag))
            {
                http.Response.Headers.ETag = stat.ETag;
                http.Response.Headers.CacheControl = servedVariantFallback
                    ? "public, max-age=3600"
                    : "public, max-age=31536000, immutable";
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            var stream = await storage.OpenReadAsync(key, ct);
            // Vanish race: deleted between stat and open is the
            // plain 404, with no immutable/ETag headers claiming a
            // cacheable representation that no longer exists.
            if (stream is null) return Results.NotFound();
            http.Response.Headers.ETag = stat.ETag;
            // A variant-fallback response serves the ORIGINAL under
            // a variant URL; if the real variant is generated
            // later this URL's bytes change, so it is cacheable
            // only briefly and NEVER immutable. The original and
            // real variants keep the immutable year.
            http.Response.Headers.CacheControl = servedVariantFallback
                ? "public, max-age=3600"
                : "public, max-age=31536000, immutable";
            return Results.File(stream, stat.ContentType);
        }).AllowAnonymous();

        // Phase A rename: changes ONLY the display name in the
        // ".meta.json" sidecar (atomic temp+rename). The physical
        // GUID key and URL never change, so every stored reference
        // keeps working. Own-tenant scope only (foreign scope is
        // the identical 404), purpose permission fresh (the same
        // permission that could upload/delete this kind), tenant
        // prefix + purpose word + extension locked server-side —
        // a client-supplied prefix is ignored, never honoured.
        // Collision with another file's display name refuses 409.
        // Payment proofs (incl. legacy PDFs) refuse descriptive
        // rename 400 media.proof_name_locked — the date-only
        // generated name stays, so no sender/amount/reference
        // words can be encoded into it (review M2).
        app.MapPost("/media/files/{tenantScope}/{fileName}/rename", async (
            string tenantScope, string fileName, HttpContext http,
            IFileStorage storage, ICurrentTenant tenant,
            IBranchAccessGuard permissions, IStoreBrandingMediaReferences branding,
            ITenantService tenants, CancellationToken ct) =>
        {
            if (!IsHexScope(tenantScope) || !IsGuidFileName(fileName)
                || MediaImageVariants.TryParseVariant(fileName, out _, out _)
                || !string.Equals(tenantScope, tenant.RequiredId.ToString("N"), StringComparison.Ordinal))
                return Results.NotFound();
            RenameRequest? body;
            try { body = await http.Request.ReadFromJsonAsync<RenameRequest>(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { body = null; }
            if (body is null || string.IsNullOrWhiteSpace(body.DisplayName))
                return Problem("media.invalid_name",
                    "Send the new name for this picture.",
                    StatusCodes.Status400BadRequest);
            var key = $"{tenantScope}/{fileName}";
            if (!await storage.ExistsAsync(key, ct)) return Results.NotFound();
            var purpose = EffectivePurpose(
                await storage.ReadPurposeAsync(key, ct), fileName);
            var renamePermission = purpose switch
            {
                MediaFileValidator.PurposeStoreLogo or MediaFileValidator.PurposeStoreCover => "store.manage",
                MediaFileValidator.PurposeMenuItem => "catalog.manage",
                // Known proof AND legacy PDF (effective proof):
                // proof permission only, then the locked refusal
                // below. A legacy image (purpose null) renames
                // under store/catalog OR proof permission — the
                // same cleanup legs as list/read/delete, so a
                // proof-only user can clean up legacy images too.
                MediaFileValidator.PurposePaymentProof => "subscription.payments.submit",
                _ => null,
            };
            var renameAllowed = renamePermission is not null
                ? await permissions.HasTenantPermissionAsync(renamePermission, fresh: true, ct)
                : await permissions.HasTenantPermissionAsync("store.manage", fresh: true, ct)
                    || await permissions.HasTenantPermissionAsync("catalog.manage", fresh: true, ct)
                    || await permissions.HasTenantPermissionAsync("subscription.payments.submit", fresh: true, ct);
            if (!renameAllowed) return Results.Forbid();
            if (purpose == MediaFileValidator.PurposePaymentProof)
                return Problem("media.proof_name_locked",
                    "Payment receipt names are kept as the date only and cannot be renamed.",
                    StatusCodes.Status400BadRequest);

            // Serialize against delete/assign for this tenant so the
            // collision check + sidecar write are one act.
            await using var mediaLock = await MediaTenantLocks.AcquireAsync(tenantScope, ct);
            var existing = await storage.ListTenantFilesAsync(tenantScope, ct);
            if (existing is null)
                return Problem("media.usage_unknown",
                    "Your saved photos could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            var current = existing.FirstOrDefault(f => f.FileName == fileName);
            if (current is null) return Results.NotFound();
            var tenantSlug = await ResolveTenantSlugAsync(
                tenant.RequiredId, branding, tenants, ct);
            // Extension-incoherent sidecar fields are untrusted
            // (M4), exactly as the list treats them.
            var currentMeta = MediaFileNameGenerator.MetadataMatchesPhysical(
                current.Metadata, fileName) ? current.Metadata : null;
            var descriptivePurpose = MediaFileNameGenerator
                .TrustedDescriptivePurpose(currentMeta, purpose);
            var currentDisplayName = MediaFileNameGenerator.TrustedDisplayName(
                currentMeta, tenantSlug, purpose, fileName);
            var dot = fileName.LastIndexOf('.');
            var physicalExtension = dot > 0 ? fileName[dot..] : ".jpg";
            var newDisplayName = MediaFileNameGenerator.BuildRenamedDisplayName(
                tenantSlug, descriptivePurpose, currentDisplayName,
                body.DisplayName, physicalExtension);
            if (newDisplayName is null)
                return Problem("media.invalid_name",
                    "That name cannot be used. Use plain words; the shop name at the start and the file type at the end stay the same.",
                    StatusCodes.Status400BadRequest);
            var collision = existing.Any(f => f.FileName != fileName
                && string.Equals(
                    MediaFileNameGenerator.TrustedDisplayName(f.Metadata,
                        tenantSlug, EffectivePurpose(f.Purpose, f.FileName),
                        f.FileName),
                    newDisplayName, StringComparison.OrdinalIgnoreCase));
            if (collision)
                return Problem("media.name_in_use",
                    "Another saved picture already has that name. Please choose a different name.",
                    StatusCodes.Status409Conflict);
            var metadata = new MediaFileMetadata(
                newDisplayName, descriptivePurpose,
                currentMeta?.Width, currentMeta?.Height,
                // Preserve a known upload time; a missing one
                // stays missing (null), never backfilled from
                // modification time or the rename moment.
                currentMeta?.UploadedAtUtc);
            try
            {
                await storage.WriteMetadataAsync(key, metadata, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Problem("media.save_failed",
                    "The name could not be saved just now. Nothing was changed — please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            return Results.Ok(new
            {
                url = $"/media/files/{key}",
                fileName,
                displayName = newDisplayName,
                lockedPrefix = MediaFileNameGenerator.LockedPrefix(
                    tenantSlug, descriptivePurpose),
                descriptivePurpose,
                width = metadata.Width,
                height = metadata.Height,
                uploadedAtUtc = metadata.UploadedAtUtc,
                isPrivate = !MediaFileValidator.IsPublicPurpose(purpose),
            });
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");

        app.MapDelete("/media/files/{tenantScope}/{fileName}", async (string tenantScope, string fileName,
            IFileStorage storage, ICurrentTenant tenant, IBranchAccessGuard permissions,
            IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
            IPaymentProofReferenceReader proofReferences,
            MediaQuotaCoordinator quotaGate, CancellationToken ct) =>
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
            // delete under store/catalog or proof permission
            // (private-scope cleanup, review H2); a legacy PDF is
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
                _ => canStore || canCatalog || canProof,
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
            // Bytes this act will free (original + variants folded
            // by the library listing), read before removal so the
            // quota ledger can be reconciled exactly; unknown size
            // invalidates the cached usage instead of guessing.
            var listed = await storage.ListTenantFilesAsync(tenantScope, ct);
            var freedBytes = listed?
                .FirstOrDefault(f => f.FileName == fileName)?.SizeBytes;
            // Content/variants FIRST, sidecars only after their
            // content is gone (review M3): variants go before the
            // original, and if any variant content cannot be
            // removed the original (with its sidecars and
            // classification) is kept untouched — the answer says
            // kept, and the picture still lists. Partial failure
            // is answered accurately, never a false 204. Orphans
            // are never auto-deleted anywhere — this explicit act
            // is the only removal path.
            var variantContentRemoved = true;
            var variantsFullyRemoved = true;
            foreach (var width in MediaImageVariants.Widths)
            {
                var variantResult = await storage.DeleteWithResultAsync(
                    $"{tenantScope}/{MediaImageVariants.VariantFileName(fileName, width)}", ct);
                variantContentRemoved &= variantResult.ContentRemoved;
                variantsFullyRemoved &= variantResult.FullyRemoved;
            }
            if (!variantContentRemoved)
            {
                // Some smaller copies may already be gone; the byte
                // delta is uncertain, so cached usage re-scans.
                // The wording discloses exactly that: the picture
                // is kept, but smaller copies may be missing
                // (those sizes then serve the full picture).
                quotaGate.Invalidate(tenantScope);
                return Problem("media.delete_failed",
                    "This picture could not be deleted just now and was kept. It still shows in your saved photos, but some smaller copies of it may already be removed. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            var deleteResult = await storage.DeleteWithResultAsync(
                $"{tenantScope}/{fileName}", ct);
            if (!deleteResult.ContentRemoved)
            {
                // Variants are already gone at this point — say
                // so instead of implying nothing changed.
                quotaGate.Invalidate(tenantScope);
                return Problem("media.delete_failed",
                    "This picture could not be deleted just now and was kept. It still shows in your saved photos, but its smaller copies may already be removed. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            // Content is gone: reconcile the quota ledger with the
            // exact freed bytes (or invalidate when unknown).
            if (freedBytes is { } freed) quotaGate.NotifyDeleted(tenantScope, freed);
            else quotaGate.Invalidate(tenantScope);
            if (!deleteResult.FullyRemoved || !variantsFullyRemoved)
                return Problem("media.delete_partial",
                    "The picture was deleted and no longer shows in your saved photos, but some of its saved details could not be removed. Please contact support if photo space looks wrong.",
                    StatusCodes.Status503ServiceUnavailable);
            return Results.NoContent();
        }).RequireAuthorization().RequireTenant().RequireRateLimiting("tenant.write");

        return app;
    }

    private sealed record ImportUrlRequest(string? Url, string? Purpose,
        string? DescriptiveName = null, string? EntityKind = null, string? EntityId = null);

    /// <summary>Phase A optional naming inputs shared by upload and
    /// import: draft descriptive label + saved entity reference.
    /// Never a tenant prefix — that is always server-derived.</summary>
    private sealed record MediaNamingRequest(
        string? DescriptiveName, string? EntityKind, string? EntityId);

    private sealed record RenameRequest(string? DisplayName);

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

    /// <summary>The locked tenant display-name prefix: store slug,
    /// else tenant name, else "shop". Naming facts are best-effort
    /// (a lookup failure falls back, never fails an upload/list);
    /// the prefix is always server-derived, never client input.</summary>
    private static async Task<string> ResolveTenantSlugAsync(
        Guid tenantId, IStoreBrandingMediaReferences branding,
        ITenantService tenants, CancellationToken ct,
        bool useCurrentTenantName = true)
    {
        string? storeSlug = null;
        try
        {
            storeSlug = (await branding.GetMediaNamingFactsAsync(tenantId, ct))?.Slug;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* fallback below */ }
        if (!string.IsNullOrWhiteSpace(storeSlug))
            return MediaFileNameGenerator.TenantSlug(storeSlug, null);
        // The tenant-name fallback reads the CURRENT tenant, so it
        // is only valid when tenantId IS the caller (a platform
        // reviewer downloading another tenant's proof must never
        // borrow their own tenant's name as the prefix).
        if (!useCurrentTenantName)
            return MediaFileNameGenerator.TenantSlug(null, null);
        string? tenantName = null;
        try
        {
            var current = await tenants.GetCurrentAsync(ct);
            tenantName = current.IsSuccess ? current.Value.Name : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* fallback below */ }
        return MediaFileNameGenerator.TenantSlug(null, tenantName);
    }

    /// <summary>RFC 9110 weak If-None-Match comparison: "*" matches
    /// any current representation; comma-separated entity tags
    /// compare by opaque value with "W/" prefixes ignored on both
    /// sides. Malformed entries simply do not match.</summary>
    public static bool IfNoneMatchMatches(string? header, string etag)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;
        static string Opaque(string tag)
        {
            var trimmed = tag.Trim();
            if (trimmed.StartsWith("W/", StringComparison.Ordinal))
                trimmed = trimmed[2..].Trim();
            return trimmed;
        }
        var current = Opaque(etag);
        foreach (var candidate in header.Split(','))
        {
            var tag = candidate.Trim();
            if (tag == "*") return true;
            if (tag.Length > 0 && string.Equals(Opaque(tag), current, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The shared store tail for uploads and link imports:
    /// magic-byte validation, metadata strip, variants, display
    /// naming + ".meta.json" sidecar, quota-reserved save. One path,
    /// so a fetched picture can never be stored under weaker rules
    /// than an uploaded one.</summary>
    private static async Task<IResult> StoreValidatedAsync(
        IFileStorage storage, ICurrentTenant tenant, IOptions<MediaOptions> options,
        ILoggerFactory loggerFactory, string purpose, string? claimedContentType,
        byte[] content, MediaNamingRequest naming,
        IStoreBrandingMediaReferences branding, ICatalogMediaReferences catalog,
        ITenantService tenants, MediaQuotaCoordinator quotaGate, CancellationToken ct)
    {
        var maxBytes = options.Value.MaxBytes;
        var validation = MediaFileValidator.Validate(purpose, claimedContentType, content, maxBytes);
        if (!validation.IsValid)
            return Problem(validation.ErrorCode!, validation.ErrorMessage!, validation.StatusCode);

        // Phase A naming inputs: entityKind/entityId, when supplied,
        // must be well-shaped (product|deal + GUID). A well-shaped
        // reference to a missing/foreign entity is NOT an error —
        // the descriptive label then counts as a draft label only.
        var entityKind = string.IsNullOrWhiteSpace(naming.EntityKind)
            ? null : naming.EntityKind.Trim().ToLowerInvariant();
        var entityIdText = string.IsNullOrWhiteSpace(naming.EntityId)
            ? null : naming.EntityId.Trim();
        if ((entityKind is null) != (entityIdText is null)
            || entityKind is not (null or "product" or "deal")
            || (entityIdText is not null
                && (!Guid.TryParse(entityIdText, out var parsedEntityId)
                    || parsedEntityId == Guid.Empty)))
            return Problem("media.invalid_entity",
                "The food this picture belongs to could not be understood. Please try again.",
                StatusCodes.Status400BadRequest);
        Guid? entityId = entityIdText is null ? null : Guid.Parse(entityIdText);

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
        // falls back to it. Widths stay 320/640/1200 for every
        // public purpose until frontend usage proves a narrower
        // per-purpose set safe (Phase D pruning gate).
        var generated = MediaFileValidator.IsPublicPurpose(purpose)
            ? MediaImageVariants.Generate(content)
            : Array.Empty<(int Width, byte[] Content)>();
        var newBytes = (long)content.Length + generated.Sum(v => (long)v.Content.Length);

        // Phase A display naming. Descriptive purpose: logo/cover/
        // payment-proof from the stored purpose; menu-item becomes
        // product/deal. A saved entity's name is resolved from the
        // database with tenant ownership verified (catalog seam);
        // otherwise the client's descriptiveName is a sanitized
        // draft label only. Payment proofs ignore both inputs — no
        // sensitive data in the name, date only.
        var uploadedAtUtc = DateTime.UtcNow;
        var descriptivePurpose = MediaFileNameGenerator.DescriptivePurposeOf(purpose, entityKind);
        string? descriptive = null;
        if (purpose == MediaFileValidator.PurposeMenuItem
            && entityKind is not null && entityId is not null)
        {
            try
            {
                descriptive = await catalog.ResolveMediaEntityNameAsync(
                    tenant.RequiredId, entityKind, entityId.Value, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                descriptive = null; // draft label below; never a guessed name
            }
        }
        if (descriptive is null
            && purpose != MediaFileValidator.PurposePaymentProof)
            descriptive = naming.DescriptiveName;
        var tenantSlug = await ResolveTenantSlugAsync(
            tenant.RequiredId, branding, tenants, ct);
        // Display-name uniqueness is checked and the file saved
        // under the per-tenant media lock (review Low): two
        // concurrent uploads of the same dish can no longer both
        // pass the collision check against the same listing, and
        // assign/delete/rename serialize against the save too.
        // (Entity/slug resolution above stays outside — it is
        // read-only naming input, not shared state.)
        await using var mediaLock = await MediaTenantLocks.AcquireAsync(tenantScope, ct);
        var existingFiles = await storage.ListTenantFilesAsync(tenantScope, ct);
        if (existingFiles is null)
            return Problem("media.usage_unknown",
                "Photo space could not be checked just now. Please try again in a moment.",
                StatusCodes.Status503ServiceUnavailable);
        var existingNames = existingFiles
            .Select(f => MediaFileNameGenerator.TrustedDisplayName(
                f.Metadata, tenantSlug,
                EffectivePurpose(f.Purpose, f.FileName), f.FileName))
            .ToArray();
        var displayName = MediaFileNameGenerator.BuildUniqueDisplayName(
            tenantSlug, descriptivePurpose, descriptive,
            MediaFileValidator.ExtensionOf(kind), uploadedAtUtc, existingNames);
        var dimensions = kind == MediaKind.Pdf
            ? null : MediaImageVariants.TryGetDimensions(content);
        var metadata = new MediaFileMetadata(displayName, descriptivePurpose,
            dimensions?.Width, dimensions?.Height, uploadedAtUtc);

        // Phase D quota: ONE process-wide reservation coordinating
        // tenant + configured global quotas, covering original +
        // variants before any byte is written, against cached/
        // reconciled usage (scans outside the ledger lock, only on
        // unknown/stale cache — review M5). Unknown usage refuses
        // (fail-safe); over-quota refuses plainly; existing files
        // keep serving untouched. The reservation commits on
        // success (bytes become cached usage) and releases on
        // failure/rollback (disposal either way).
        var quota = options.Value.TenantQuotaBytes;
        var (reservation, refusal, tenantUsage, globalUsage) =
            await quotaGate.TryReserveAsync(tenantScope, newBytes, quota,
                options.Value.ConfiguredGlobalQuotaBytes,
                () => storage.GetTenantUsageBytesAsync(tenantScope, ct),
                async () => (await storage.GetRootUsageAsync(ct))?.TotalBytes,
                ct);
        if (reservation is null)
        {
            return refusal switch
            {
                MediaQuotaRefusal.TenantQuotaExceeded => Problem("media.quota_exceeded",
                    $"Photo space is full: {tenantUsage / (1024 * 1024)} MB of {quota / (1024 * 1024)} MB used. " +
                    "Delete pictures you no longer use, then try again.",
                    StatusCodes.Status413PayloadTooLarge),
                MediaQuotaRefusal.GlobalQuotaExceeded => Problem("media.global_quota_exceeded",
                    "Photo storage for the whole service is full right now. Please try again later or contact support.",
                    StatusCodes.Status413PayloadTooLarge),
                _ => Problem("media.usage_unknown",
                    "Photo space could not be checked just now. Please try again in a moment.",
                    StatusCodes.Status503ServiceUnavailable),
            };
        }
        using var quotaReservation = reservation;
        var variants = new List<object>();
        // Keys are recorded BEFORE each save attempt: a save that
        // lands content and then throws (sidecar leg) must still
        // be rolled back, not stranded as an orphan the rollback
        // never knew about.
        var attemptedKeys = new List<string>();
        try
        {
            attemptedKeys.Add(key);
            await storage.SaveAsync(key, content, purpose, metadata, ct);
            foreach (var (width, bytes) in generated)
            {
                var variantName = MediaImageVariants.VariantFileName(fileName, width);
                attemptedKeys.Add($"{tenantScope}/{variantName}");
                await storage.SaveAsync($"{tenantScope}/{variantName}", bytes, purpose, ct);
                variants.Add(new { width, url = $"/media/files/{tenantScope}/{variantName}" });
            }
        }
        catch (Exception)
        {
            // Partial-save rollback: original/variants that landed
            // before the failure are removed, so a failed upload
            // leaves no orphan eating quota. Rollback ignores the
            // request token — a cancelled upload must not strand
            // its partial files either. Delete is idempotent, so
            // rolling back a key whose save never landed is safe.
            var contentRemains = false;
            var sidecarsRemain = false;
            foreach (var attempted in attemptedKeys)
            {
                try
                {
                    var rolled = await storage.DeleteWithResultAsync(
                        attempted, CancellationToken.None);
                    contentRemains |= !rolled.ContentRemoved;
                    sidecarsRemain |= !rolled.FullyRemoved;
                }
                catch { contentRemains = true; sidecarsRemain = true; }
            }
            // A content remainder the rollback could not remove
            // changes the byte total by an uncertain amount:
            // cached quota usage must re-scan rather than trust
            // its numbers (the library makes any remainder
            // discoverable/deletable in the private scope).
            if (contentRemains) quotaGate.Invalidate(tenantScope);
            if (ct.IsCancellationRequested) throw;
            return Problem("media.save_failed",
                contentRemains
                    ? "The picture could not be saved just now, and a partial copy may remain in your saved photos — you can delete it there. Please try again in a moment."
                    : sidecarsRemain
                        ? "The picture could not be saved just now. Please try again in a moment."
                        : "The picture could not be saved just now. Nothing was changed — please try again in a moment.",
                StatusCodes.Status503ServiceUnavailable);
        }
        // Saved: reserved bytes become cached usage in the quota
        // ledger (disposal after commit is a no-op).
        quotaReservation.Commit();
        var usedAfter = tenantUsage + newBytes;
        // MVP-03 alerting hook: crossing 90% of quota logs a
        // structured warning (ids/numbers only) for the
        // monitoring forwarder / log alerting; the platform ops
        // health surface carries the same totals for polling.
        if (usedAfter * 10 >= quota * 9)
            loggerFactory.CreateLogger("Dastarkhwan.MediaQuota").LogWarning(
                "Media quota alert: tenant {TenantId} at {UsedBytes} of {QuotaBytes} bytes (>=90%).",
                tenant.RequiredId, usedAfter, quota);
        if (options.Value.ConfiguredGlobalQuotaBytes is { } globalQuota
            && (globalUsage + newBytes) * 10 >= globalQuota * 9)
            loggerFactory.CreateLogger("Dastarkhwan.MediaQuota").LogWarning(
                "Media global quota alert: {UsedBytes} of {QuotaBytes} bytes (>=90%).",
                globalUsage + newBytes, globalQuota);
        return Results.Ok(new
        {
            url = $"/media/files/{key}",
            fileName,
            displayName,
            lockedPrefix = MediaFileNameGenerator.LockedPrefix(
                tenantSlug, descriptivePurpose),
            descriptivePurpose,
            width = metadata.Width,
            height = metadata.Height,
            uploadedAtUtc,
            isPrivate = !MediaFileValidator.IsPublicPurpose(purpose),
            contentType = MediaFileValidator.ContentTypeOf(kind),
            sizeBytes = (long)content.Length,
            variants,
            // MVP-03: usage visible to the uploader after every
            // upload, so "photo space" is never a surprise.
            usageBytes = usedAfter,
            quotaBytes = quota,
        });
    }

    /// <summary>Legacy purpose coherence (media review): ONE
    /// classification of a file with no/unknown purpose sidecar
    /// for scope/permission/serving decisions. A PDF could only
    /// ever be stored as a payment proof, so a legacy PDF
    /// classifies as a proof for visibility/read/delete (proof
    /// permission only, rename locked) — while the list contract
    /// still reports its stored purpose as null with isLegacy
    /// true / pickable false, never relabelled payment-proof.
    /// A legacy image stays unknown (null): private by default,
    /// cleanup list/read/rename/delete in the private scope
    /// (store/catalog or proof permission), never in the public
    /// list, and NOT assignable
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
            return await _storage.ExistsAsync(key, ct);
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
            return await _storage.ExistsAsync(key, ct);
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
