using CoreKit.Tenant.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Audit F-04: permanent tenant deletion purges every module's tenant
/// data (Store/Catalog/Orders/Delivery/Subscription/Payments/Printing/FeatureFlags), releasing
/// slug/host names and removing customer PII. Each module's purge is
/// idempotent; audit/financial retention bases live in the modules.
/// Resolved optionally so partial compositions (tests) still work.
///
/// Review R3 (M-5) resumability: the purges are sequential across
/// module DbContexts, so no single transaction can span them. Instead
/// every module is ATTEMPTED even if an earlier one fails, failures are
/// aggregated and rethrown at the end, and the whole handler is safe to
/// re-fire: each module purge is idempotent (deleting already-deleted
/// rows is a no-op) and runs under RLS system scope, so a retry after
/// fixing the cause converges to fully purged. A half-purged tenant
/// therefore never silently strands slug/host or PII — the failure is
/// loud (exception + per-module log) and the retry path is the same
/// event.
/// </summary>
public sealed class TenantDeletedToModulePurge : ITenantIntegrationEventHandler<TenantDeleted>
{
    private readonly IServiceProvider _services;
    private readonly ILogger<TenantDeletedToModulePurge>? _logger;

    public TenantDeletedToModulePurge(IServiceProvider services,
        ILogger<TenantDeletedToModulePurge>? logger = null)
    {
        _services = services;
        _logger = logger;
    }

    public async Task HandleAsync(TenantDeleted integrationEvent, CancellationToken ct = default)
    {
        var tenantId = integrationEvent.TenantId;
        // Orders/Delivery/Payments first (they reference branch/store ids),
        // then Catalog, Store, Subscription.
        var steps = new (string Module, Func<Task>? Purge)[]
        {
            ("Orders", Step(_services.GetService<CoreKit.Orders.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Delivery", Step(_services.GetService<CoreKit.Delivery.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Payments", Step(_services.GetService<CoreKit.Payments.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Printing", Step(_services.GetService<CoreKit.Printing.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("FeatureFlags", Step(_services.GetService<CoreKit.FeatureFlags.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Notifications", Step(_services.GetService<CoreKit.Notifications.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Catalog", Step(_services.GetService<CoreKit.Catalog.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Store", Step(_services.GetService<CoreKit.Store.Contracts.ITenantDataPurge>(), tenantId, ct)),
            ("Subscription", Step(_services.GetService<CoreKit.Subscription.Contracts.ITenantDataPurge>(), tenantId, ct)),
        };
        var failures = new List<Exception>();
        foreach (var (module, purge) in steps)
        {
            if (purge is null) continue;
            try
            {
                await purge();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger?.LogError(ex,
                    "Tenant purge step {Module} failed for tenant {TenantId}; remaining modules still attempted, re-fire the event to resume.",
                    module, tenantId);
                failures.Add(ex);
            }
        }
        if (failures.Count > 0)
            throw new AggregateException(
                $"Tenant purge for {tenantId} failed in {failures.Count} module(s); " +
                "completed modules are idempotent, re-fire TenantDeleted to resume.",
                failures);
    }

    // Each module's ITenantDataPurge is a distinct contract interface with
    // the same shape (module-boundary rule); one overload per module.
    private static Func<Task>? Step(CoreKit.Orders.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Delivery.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Payments.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Printing.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.FeatureFlags.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Notifications.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Catalog.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Store.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
    private static Func<Task>? Step(CoreKit.Subscription.Contracts.ITenantDataPurge? p, Guid t, CancellationToken ct)
        => p is null ? null : () => p.PurgeTenantDataAsync(t, ct);
}
