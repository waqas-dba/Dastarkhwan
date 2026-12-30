using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Outbox;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Notifications module bridges (append-only): the inbox scan seam
/// over Orders/Subscription trusted readers + Store branch names,
/// the tenant-open check, and lifecycle revocation handlers.
/// Notifications references none of those modules' contracts; every
/// fact crosses here.
/// </summary>
public sealed class NotificationsPushSourceBridge : IPushSourceReader
{
    private readonly IOrderNotificationScanReader? _orders;
    private readonly ITenantAlertScanReader? _subscription;
    private readonly IStoreBranchFactsReader? _branches;

    public NotificationsPushSourceBridge(
        IOrderNotificationScanReader? orders = null,
        ITenantAlertScanReader? subscription = null,
        IStoreBranchFactsReader? branches = null)
    {
        _orders = orders;
        _subscription = subscription;
        _branches = branches;
    }

    public async Task<IReadOnlyList<PushSourceEventDto>> ListSinceAsync(
        string source, DateTime afterCreatedAtUtc, Guid afterId, int batch,
        CancellationToken ct = default)
    {
        if (source == "orders" && _orders is not null)
        {
            var rows = await _orders.ListSinceAsync(afterCreatedAtUtc, afterId, batch, ct);
            // Branch name snapshot for the payload (order number +
            // branch only). Composed here, where Store facts live;
            // a missing branch name degrades to order-number-only
            // copy, never blocks fan-out.
            var names = new Dictionary<(Guid TenantId, Guid BranchId), string?>();
            if (_branches is not null)
            {
                foreach (var group in rows.GroupBy(r => r.TenantId))
                {
                    var branchIds = group.Select(r => r.BranchId).Distinct().ToArray();
                    foreach (var facts in await _branches.GetBranchFactsAsync(group.Key, branchIds, ct))
                        names[(group.Key, facts.BranchId)] = facts.Name;
                }
            }
            return rows.Select(r => new PushSourceEventDto(
                "orders", r.Id, r.TenantId, r.BranchId,
                names.GetValueOrDefault((r.TenantId, r.BranchId)),
                r.Kind.ToString(), r.OrderId, r.OrderNumber, r.CreatedAtUtc)).ToArray();
        }
        if (source == "subscription" && _subscription is not null)
        {
            var rows = await _subscription.ListSinceAsync(afterCreatedAtUtc, afterId, batch, ct);
            return rows.Select(r => new PushSourceEventDto(
                "subscription", r.Id, r.TenantId, null, null,
                r.Kind.ToString(), null, null, r.CreatedAtUtc)).ToArray();
        }
        return Array.Empty<PushSourceEventDto>();
    }

    public async Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        string source, CancellationToken ct = default)
        => source switch
        {
            "orders" when _orders is not null => await _orders.GetLatestCursorAsync(ct),
            "subscription" when _subscription is not null => await _subscription.GetLatestCursorAsync(ct),
            _ => null,
        };
}

/// <summary>Tenant status name for the Notifications path. Fail
/// closed (null) when Tenant is not composed or the tenant is
/// unknown.</summary>
public sealed class NotificationsTenantStatusBridge : INotificationsTenantStatusChecker
{
    private readonly ITenantInfoProvider? _tenants;
    public NotificationsTenantStatusBridge(ITenantInfoProvider? tenants = null) => _tenants = tenants;

    public async Task<string?> GetTenantStatusAsync(Guid tenantId, CancellationToken ct = default)
        => _tenants is null
            ? null
            : (await _tenants.GetByIdAsync(tenantId, ct))?.Status.ToString();
}

/// <summary>Member removed from a tenant: their device bindings in
/// that tenant revoke immediately (eligibility rechecks already
/// stop sends; this also stops the shared device buzzing).</summary>
public sealed class TenantMemberRemovedToNotificationsRevoke
    : ITenantIntegrationEventHandler<TenantMemberRemoved>
{
    private readonly INotificationsService? _notifications;
    public TenantMemberRemovedToNotificationsRevoke(INotificationsService? notifications = null)
        => _notifications = notifications;

    public async Task HandleAsync(TenantMemberRemoved integrationEvent, CancellationToken ct = default)
    {
        if (_notifications is not null)
            await _notifications.RevokeUserDevicesAsync(
                integrationEvent.UserId, integrationEvent.TenantId, ct);
    }
}

/// <summary>User deleted/deactivated in Identity: every binding
/// revokes, both planes.</summary>
public sealed class IdentityUserGoneToNotificationsRevoke
    : IIdentityEventHandler<IdentityUserDeleted>, IIdentityEventHandler<IdentityUserDeactivated>
{
    private readonly INotificationsService? _notifications;
    public IdentityUserGoneToNotificationsRevoke(INotificationsService? notifications = null)
        => _notifications = notifications;

    public async Task HandleAsync(IdentityUserDeleted integrationEvent, CancellationToken ct = default)
    {
        if (_notifications is not null)
            await _notifications.RevokeUserDevicesAsync(integrationEvent.UserId, null, ct);
    }

    public async Task HandleAsync(IdentityUserDeactivated integrationEvent, CancellationToken ct = default)
    {
        if (_notifications is not null)
            await _notifications.RevokeUserDevicesAsync(integrationEvent.UserId, null, ct);
    }
}

/// <summary>
/// Plan/billing Phase 4: Subscription's payment-submitted port over
/// the existing Notifications ledger raise. Raises ONLY the
/// catalogued ManualPaymentSubmitted platform_ops kind — no new
/// messaging service and no second send path. The dedupe key names
/// the platform sentinel (the raiser's scope contract) and the
/// payment id, so a replayed submission is one ledger event.
/// Delivery remains behind the born-dark
/// notifications.push_delivery flag and provider custody inside
/// Notifications; this bridge records the event and never claims a
/// phone was reached. Non-throwing: the payment is already
/// committed when Subscription calls.
/// </summary>
public sealed class PaymentSubmittedNotificationBridge
    : IPlatformPaymentSubmittedNotifier
{
    private readonly INotificationEventRaiser? _raiser;

    public PaymentSubmittedNotificationBridge(
        INotificationEventRaiser? raiser = null) => _raiser = raiser;

    public async Task NotifyPaymentSubmittedAsync(Guid tenantId, Guid paymentId,
        CancellationToken ct = default)
    {
        if (_raiser is null) return;
        await _raiser.RaiseAsync(
            NotificationScopes.Platform, null, "ManualPaymentSubmitted", null,
            $"manual-payment-submitted:{AccessScope.PlatformId:N}:{paymentId:N}",
            ct);
    }
}
