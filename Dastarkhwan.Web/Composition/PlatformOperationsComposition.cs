using CoreKit.Access.Endpoints;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Platform operations visibility (D-127, B-20): one read endpoint that
/// answers "are background deliveries stuck, and is the subscription
/// lifecycle keeping up?" — the two questions the health probes cannot
/// answer (they prove reachability only). Lives in the Web composition for
/// the same reason /health/ready does: it aggregates across module
/// contexts, which only the host may do; each module's own surface stays
/// inside its boundary. COUNTS AND TIMESTAMPS ONLY — no payload, no error
/// text, no row identity ever leaves this endpoint (PII discipline): a
/// stuck row is a number here, its contents stay in the owning module.
/// Mapped inside the host-restricted PlatformBearer group and gated on
/// platform.support.read like the rest of the D-127 support surface.
/// </summary>
public static class PlatformOperationsComposition
{
    public static RouteGroupBuilder MapPlatformOperations(this RouteGroupBuilder platform)
    {
        platform.MapGet("/operations/health", async (
            IdentityDbContext identity, TenantDbContext tenant,
            SubscriptionLifecycleStatus lifecycle, CancellationToken ct) =>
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
                    lifecycle.LastSweepSucceeded, lifecycle.LastFailureKind)));
        })
        .WithTags("Platform.Operations")
        .RequirePlatformScopePermission("platform.support.read");

        return platform;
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

/// <summary>The operations health aggregate (D-127, B-20).</summary>
public sealed record PlatformOperationsHealthDto(
    IReadOnlyList<OutboxHealthDto> Outboxes, LifecycleHealthDto SubscriptionLifecycle);
