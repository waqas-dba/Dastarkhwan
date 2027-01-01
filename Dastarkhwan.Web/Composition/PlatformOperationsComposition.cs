using CoreKit.Access.Endpoints;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Persistence;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Web.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Platform operations visibility (D-127, B-20): one read endpoint that
/// answers "are background deliveries stuck, and is the subscription
/// lifecycle keeping up?" — the two questions the health probes cannot
/// answer (they prove reachability only). Lives in the Web composition for
/// the same reason /health/ready does: it aggregates across module
/// contexts, which only the host may do; each module's own surface stays
/// inside its boundary. Outbox/lifecycle sections are COUNTS AND
/// TIMESTAMPS ONLY — no payload, no error text, no row identity: a
/// stuck row is a number here, its contents stay in the owning
/// module. The Phase D media section additionally names each tenant
/// (tenant id + store name + byte counts, for the platform usage
/// table) — never raw paths or private file names.
/// Mapped inside the host-restricted PlatformBearer group and gated on
/// platform.support.read like the rest of the D-127 support surface.
/// </summary>
public static class PlatformOperationsComposition
{
    public static RouteGroupBuilder MapPlatformOperations(this RouteGroupBuilder platform)
    {
        platform.MapGet("/operations/health", async (
            IdentityDbContext identity, TenantDbContext tenant,
            SubscriptionLifecycleStatus lifecycle, IFileStorage media,
            IOptions<MediaOptions> mediaOptions,
            IStoreBrandingMediaReferences storeNames, CancellationToken ct) =>
        {
            // Pending = not yet delivered (includes leased/retrying rows);
            // Failed = dead-lettered (delivery stopped). Both outboxes use
            // the same status vocabulary (Pending/Delivered/DeadLettered).
            var identityPending = await identity.OutboxMessages.AsNoTracking()
                .CountAsync(x => x.Status == IdentityOutboxStatus.Pending, ct);
            var identityFailed = await identity.OutboxMessages.AsNoTracking()
                .CountAsync(x => x.Status == IdentityOutboxStatus.DeadLettered, ct);
            // IgnoreQueryFilters: TENANT_OutboxMessages carries the ambient
            // tenant filter, and this surface is cross-tenant BY DESIGN (the
            // operator aggregate over every tenant's outbox) — without the
            // bypass the counts would silently read zero on a platform
            // request, which carries no ambient tenant.
            var tenantPending = await tenant.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(x => x.Status == TenantOutboxStatus.Pending, ct);
            var tenantFailed = await tenant.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(x => x.Status == TenantOutboxStatus.DeadLettered, ct);
            // CTO-06: durable identity email queue — pending includes
            // retrying rows; failed = dead-lettered mail that needs the
            // holder to request a fresh link. Counts only, as above.
            var emailPending = await identity.EmailOutboxMessages.AsNoTracking()
                .CountAsync(x => x.Status == IdentityEmailStatus.Pending, ct);
            var emailFailed = await identity.EmailOutboxMessages.AsNoTracking()
                .CountAsync(x => x.Status == IdentityEmailStatus.DeadLettered, ct);

            return Results.Ok(new PlatformOperationsHealthDto(
                new[]
                {
                    new OutboxHealthDto("identity", identityPending, identityFailed),
                    new OutboxHealthDto("tenant", tenantPending, tenantFailed),
                    new OutboxHealthDto("identity-email", emailPending, emailFailed),
                },
                new LifecycleHealthDto(
                    lifecycle.LastSweepAtUtc, lifecycle.LastProcessedCount,
                    lifecycle.LastSweepSucceeded, lifecycle.LastFailureKind),
                // MVP-01: release identity beside health, so the platform
                // overview can name the running backend build.
                BuildInfo.Current,
                // MVP-03 disk-alerting hook: media totals + free disk for
                // the external monitor to poll/alert on (REL-1 wiring is
                // the owner's; the numbers live here). Tenant id/store
                // name/bytes only — no paths or file names.
                await MediaHealthAsync(media, mediaOptions.Value, storeNames, ct)));
        })
        .WithTags("Platform.Operations")
        .RequirePlatformScopePermission("platform.support.read");

        return platform;
    }

    private static async Task<MediaHealthDto> MediaHealthAsync(
        IFileStorage media, MediaOptions options,
        IStoreBrandingMediaReferences storeNames, CancellationToken ct)
    {
        MediaRootUsage? usage = null;
        try { usage = await media.GetRootUsageAsync(ct); }
        catch (Exception) { /* unknown stays null below */ }
        long? free = null, total = null;
        try
        {
            var root = (media as LocalFileStorage)?.RootPath ?? options.StoragePath;
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            free = drive.AvailableFreeSpace;
            total = drive.TotalSize;
        }
        catch (Exception) { /* unknown stays null */ }

        // Phase D: global quota semantics — 0/unset is NOT
        // CONFIGURED (null quota/remaining/percent/warning on the
        // dashboard; tenant quotas still enforced). A configured
        // quota with unknown usage keeps the quota non-null while
        // remaining/percent/warning are null: that combination is
        // the dashboard's "could not check" signal, distinct from
        // not-configured and never a warning level of 0. Warning
        // levels 80/90/95/100 are percents of the CONFIGURED
        // capacity, never of disk size.
        var globalQuota = options.ConfiguredGlobalQuotaBytes;
        var (remainingBytes, percentUsed, warningLevel) =
            MediaQuotaCoordinator.GlobalQuotaHealth(
                usage?.TotalBytes, globalQuota);

        // Per-tenant table: usage from storage scopes joined to
        // store names. Tenant id + store name + bytes only — never
        // raw paths or private file names. Null (not an empty
        // list) when root usage is unknown, so "could not be
        // read" never masquerades as "no tenants"; an empty list
        // means the root was read and holds no tenant scopes.
        List<MediaTenantHealthDto>? tenants = null;
        if (usage?.Tenants is { } scopes)
        {
            tenants = new List<MediaTenantHealthDto>();
            IReadOnlyList<MediaTenantStore> stores = Array.Empty<MediaTenantStore>();
            try { stores = await storeNames.ListMediaTenantStoresAsync(ct); }
            catch (Exception) { /* names unknown; usage still reported */ }
            var nameByTenant = stores
                .GroupBy(x => x.TenantId)
                .ToDictionary(g => g.Key, g => g.First().StoreName);
            foreach (var scope in scopes.OrderByDescending(x => x.UsedBytes))
            {
                if (!Guid.TryParseExact(scope.TenantScope, "N", out var tenantId))
                    continue;
                var tenantPercent = MediaQuotaCoordinator.PercentUsed(
                    scope.UsedBytes, options.TenantQuotaBytes);
                tenants.Add(new MediaTenantHealthDto(
                    tenantId,
                    nameByTenant.GetValueOrDefault(tenantId),
                    scope.UsedBytes,
                    options.TenantQuotaBytes,
                    Math.Max(0, options.TenantQuotaBytes - scope.UsedBytes),
                    tenantPercent,
                    tenantPercent >= 100 ? "full"
                        : tenantPercent >= 90 ? "warning"
                        : "ok"));
            }
        }

        return new MediaHealthDto(
            usage?.TotalBytes,
            // TenantCount counts exactly the tenant rows reported
            // below (parseable tenant scopes), so the headline and
            // the table can never disagree; null when unknown.
            tenants?.Count,
            usage?.LargestTenantBytes, options.TenantQuotaBytes, free, total,
            Provider: "Local VPS Storage",
            GlobalQuotaBytes: globalQuota,
            RemainingBytes: remainingBytes,
            PercentUsed: percentUsed,
            WarningLevel: warningLevel,
            FileCount: usage?.FileCount,
            PublicBytes: usage?.PublicBytes,
            PrivateBytes: usage?.PrivateBytes,
            MaxUploadBytes: options.MaxBytes,
            SupportedFormats: new[] { "jpg", "png", "webp", "pdf (payment proof only)" },
            Tenants: tenants);
    }
}

/// <summary>One module's outbox depth: pending (undelivered) and failed
/// (dead-lettered) row counts. Nothing else about the rows is exposed.</summary>
public sealed record OutboxHealthDto(string Module, int PendingCount, int FailedCount);

/// <summary>The subscription lifecycle worker's last sweep: when it
/// finished, how many due records it processed, and whether it succeeded
/// (with the failure KIND — an exception type name — when it did not).
/// Nulls mean no sweep has completed in this process yet.</summary>
public sealed record LifecycleHealthDto(DateTime? LastSweepAtUtc, int? LastProcessedCount,
    bool? LastSweepSucceeded, string? LastFailureKind);

/// <summary>The operations health aggregate (D-127, B-20). Build is the
/// MVP-01 release stamp (commit sha + build date, no secrets); null only
/// on payloads from older builds.</summary>
public sealed record PlatformOperationsHealthDto(
    IReadOnlyList<OutboxHealthDto> Outboxes, LifecycleHealthDto SubscriptionLifecycle,
    BuildInfoDto? Build = null, MediaHealthDto? Media = null);

/// <summary>MVP-03 + media lifecycle Phase D media snapshot:
/// whole-root bytes, tenant count, largest tenant against the
/// per-tenant quota, free/total bytes on the media volume, and the
/// Phase D global-quota view (provider, configured global quota,
/// remaining, percent used, warning level 80/90/95/100 of the
/// configured capacity, file count, public/private split, upload
/// ceiling, supported formats, per-tenant usage). Null fields mean
/// "could not be read" — unknown is never reported as healthy zero
/// (Tenants null = unknown, empty = read and none; TenantCount
/// always equals the Tenants row count when known). Global quota
/// has three distinguishable states: GlobalQuotaBytes null =
/// NOT CONFIGURED (remaining/percent/warning null too, tenant
/// quotas still apply); GlobalQuotaBytes non-null with
/// RemainingBytes/PercentUsed/WarningLevel null = configured but
/// usage COULD NOT BE CHECKED; all present = known usage with
/// its 80/90/95/100 warning level. No raw paths or private file
/// names ever appear here.</summary>
public sealed record MediaHealthDto(long? TotalBytes, int? TenantCount,
    long? LargestTenantBytes, long QuotaBytesPerTenant,
    long? DiskFreeBytes, long? DiskTotalBytes,
    string Provider = "Local VPS Storage",
    long? GlobalQuotaBytes = null,
    long? RemainingBytes = null,
    double? PercentUsed = null,
    int? WarningLevel = null,
    int? FileCount = null,
    long? PublicBytes = null,
    long? PrivateBytes = null,
    long? MaxUploadBytes = null,
    IReadOnlyList<string>? SupportedFormats = null,
    IReadOnlyList<MediaTenantHealthDto>? Tenants = null);

/// <summary>One tenant's media usage for the platform table.
/// Status: ok / warning (&gt;=90% of tenant quota) / full.</summary>
public sealed record MediaTenantHealthDto(
    Guid TenantId, string? StoreName, long UsedBytes, long QuotaBytes,
    long RemainingBytes, double? PercentUsed, string Status);
