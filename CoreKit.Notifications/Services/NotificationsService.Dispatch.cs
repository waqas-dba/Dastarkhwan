using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Push;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Notifications.Services;

/// <summary>
/// Delivery dispatch: leased batch claim, one-eligibility-rule
/// recheck at every attempt, bounded retry inside the TTL.
/// Retry: max 5 attempts, backoff 30s → 2m → 5m → 5m + jitter,
/// 429 honours Retry-After with a 1-minute floor, never past
/// ExpiresAtUtc. UNREGISTERED revokes the device binding.
/// </summary>
public sealed partial class NotificationsService
{
    internal const int DispatchBatch = 50;
    internal const int MaxAttempts = 5;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    /// <summary>One worker dispatch pass. Returns deliveries
    /// attempted. While the provider is not configured nothing is
    /// claimed — candidate rows wait (and expire honestly) instead
    /// of being burned as suppressed before the owner enables
    /// Firebase; flag/entitlement suppression applies once
    /// configured, which is when the audit matters.</summary>
    public async Task<int> DispatchPendingAsync(CancellationToken ct = default)
    {
        if (!_options.IsConfigured) return 0;
        using var _ = _rls?.EnterSystem();
        var now = UtcNow;

        await ExpireOverdueAsync(now, ct);

        var leaseOwner = Guid.NewGuid().ToString("N");
        var claimable = await _db.Deliveries.IgnoreQueryFilters()
            .Where(x => (x.Status == DeliveryStatuses.Pending
                    || x.Status == DeliveryStatuses.RetryScheduled
                    || (x.Status == DeliveryStatuses.Sending
                        && x.LeaseExpiresAtUtc != null && x.LeaseExpiresAtUtc < now))
                && x.NextAttemptAtUtc <= now
                && x.ExpiresAtUtc > now)
            .OrderBy(x => x.NextAttemptAtUtc).ThenBy(x => x.CreatedAtUtc)
            .Take(DispatchBatch)
            .ToListAsync(ct);

        var attempted = 0;
        foreach (var delivery in claimable)
        {
            // Atomic conditional claim: only the instance whose
            // UPDATE still sees a claimable row owns the lease, so
            // two instances can never send the same delivery.
            var claimNow = UtcNow;
            var leaseExpires = claimNow + LeaseDuration;
            var claimed = await _db.Deliveries.IgnoreQueryFilters()
                .Where(x => x.Id == delivery.Id
                    && (x.Status == DeliveryStatuses.Pending
                        || x.Status == DeliveryStatuses.RetryScheduled
                        || (x.Status == DeliveryStatuses.Sending
                            && x.LeaseExpiresAtUtc != null
                            && x.LeaseExpiresAtUtc < claimNow))
                    && x.NextAttemptAtUtc <= claimNow
                    && x.ExpiresAtUtc > claimNow)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, DeliveryStatuses.Sending)
                    .SetProperty(x => x.LeaseOwner, leaseOwner)
                    .SetProperty(x => x.LeaseExpiresAtUtc, leaseExpires)
                    .SetProperty(x => x.UpdatedAtUtc, claimNow), ct);
            if (claimed == 0)
            {
                _db.Entry(delivery).State = EntityState.Detached;
                continue;
            }
            delivery.Status = DeliveryStatuses.Sending;
            delivery.LeaseOwner = leaseOwner;
            delivery.LeaseExpiresAtUtc = leaseExpires;
            delivery.UpdatedAtUtc = claimNow;

            await DispatchOneAsync(delivery, ct);
            attempted++;
            await _db.SaveChangesAsync(ct);
        }
        return attempted;
    }

    private async Task DispatchOneAsync(PushDelivery delivery, CancellationToken ct)
    {
        var now = UtcNow;
        var evt = await _db.Events.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == delivery.EventId, ct);
        var device = await _db.Devices.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == delivery.DeviceRegistrationId, ct);
        if (evt is null || device is null)
        {
            MarkSuppressed(delivery, SuppressionReasons.DeviceRevoked, now);
            return;
        }
        if (!PushKindCatalog.TryGet(evt.Source, evt.Kind, out var definition)
            && !PushKindCatalog.TryGetRaised(evt.Kind, evt.Scope, out definition))
        {
            // Catalogue shrank under a queued row: dead-letter
            // honestly instead of inventing copy.
            delivery.Status = DeliveryStatuses.DeadLettered;
            delivery.LastErrorKind = "unmapped_kind";
            delivery.TerminalAtUtc = now;
            delivery.LeaseOwner = null;
            delivery.LeaseExpiresAtUtc = null;
            delivery.UpdatedAtUtc = now;
            return;
        }

        // Binding re-verified: a device rebound to another
        // user/tenant/scope never receives the old binding's alerts.
        if (device.RevokedAtUtc is not null
            || device.Scope != delivery.Scope
            || device.TenantId != delivery.TenantId
            || device.UserId != delivery.UserId)
        {
            MarkSuppressed(delivery, SuppressionReasons.DeviceRevoked, now);
            return;
        }

        if (now >= delivery.ExpiresAtUtc)
        {
            delivery.Status = DeliveryStatuses.Expired;
            delivery.TerminalAtUtc = now;
            delivery.LeaseOwner = null;
            delivery.LeaseExpiresAtUtc = null;
            delivery.UpdatedAtUtc = now;
            return;
        }

        // THE one eligibility rule, rechecked at every attempt:
        // permission (fresh) + preference + entitlement + flag +
        // config. Any leg failing suppresses with its reason —
        // including a flag kill thrown after fan-out, for every
        // category including security.
        if (!await _resolver.IsEligibleAsync(definition, evt.Scope, evt.TenantId,
                evt.BranchId, evt.SubjectUserId, delivery.UserId, ct))
        {
            MarkSuppressed(delivery, SuppressionReasons.PermissionRevoked, now);
            return;
        }
        // The test alert proves the device path: preference-off
        // never suppresses it, on the first attempt or a retry.
        // Every other leg (config/flag/entitlement) binds it exactly
        // like a real send.
        var reason = await _eligibility.SuppressionReasonAsync(
            evt.Scope, evt.TenantId, delivery.UserId, evt.Category,
            checkPreference: evt.Kind != PushKindCatalog.TestKind, ct: ct);
        if (reason is not null)
        {
            MarkSuppressed(delivery, reason, now);
            return;
        }

        await AttemptSendAsync(evt, definition, device, delivery, ct,
            deepLinkOverride: await DeepLinkOverrideAsync(evt, definition, delivery.UserId, ct));
    }

    /// <summary>One provider attempt + state transition. Shared by
    /// the dispatcher and the test alert (which pre-checks the same
    /// eligibility legs minus preference).</summary>
    /// <summary>Per-delivery deep-link corrections to the catalogue
    /// path: a platform-plane delivery never links into the tenant
    /// app (tenant security kinds raised for a platform account, and
    /// the platform test, land on the platform route); a kitchen-only
    /// NewOrder recipient lands on the kitchen queue instead of an
    /// order page they cannot open. Null = catalogue path.</summary>
    private async Task<string?> DeepLinkOverrideAsync(
        NotificationEvent evt, PushKindDefinition definition, Guid userId, CancellationToken ct)
    {
        if (evt.Scope == NotificationScopes.Platform)
            return definition.DeepLinkPath.StartsWith("/app", StringComparison.Ordinal)
                ? "/platform"
                : null;
        if (definition.Kind == "NewOrder"
            && await _resolver.IsKitchenOnlyRecipientAsync(evt.TenantId, evt.BranchId, userId, ct))
            return "/app/kitchen";
        return null;
    }

    internal async Task<PushSendOutcome> AttemptSendAsync(
        NotificationEvent evt, PushKindDefinition definition,
        DeviceRegistration device, PushDelivery delivery, CancellationToken ct,
        string? deepLinkOverride = null)
    {
        var now = UtcNow;
        delivery.AttemptCount++;
        var ttl = delivery.ExpiresAtUtc - now;
        if (ttl < TimeSpan.Zero) ttl = TimeSpan.Zero;

        var result = await _sender.SendAsync(new PushSendRequest(
            device.Identifier, device.IdentifierKind,
            definition.Title, PushKindCatalog.BodyFor(definition, evt),
            evt.Kind, evt.Category, evt.Id, evt.OrderId,
            deepLinkOverride ?? PushKindCatalog.DeepLinkFor(definition, evt),
            definition.Urgency, ttl), ct);

        delivery.LeaseOwner = null;
        delivery.LeaseExpiresAtUtc = null;
        delivery.UpdatedAtUtc = UtcNow;
        delivery.LastErrorKind = result.ErrorKind;

        switch (result.Outcome)
        {
            case PushSendOutcome.Accepted:
                delivery.Status = DeliveryStatuses.Accepted;
                delivery.ProviderMessageId = result.ProviderMessageId;
                delivery.TerminalAtUtc = UtcNow;
                break;
            case PushSendOutcome.InvalidDevice:
                delivery.Status = DeliveryStatuses.InvalidDevice;
                delivery.TerminalAtUtc = UtcNow;
                if (device.RevokedAtUtc is null)
                {
                    device.RevokedAtUtc = UtcNow;
                    device.RevokeReason = "unregistered";
                }
                break;
            case PushSendOutcome.NotConfigured:
                MarkSuppressed(delivery, SuppressionReasons.NotConfigured, UtcNow);
                break;
            case PushSendOutcome.Rejected:
                delivery.Status = DeliveryStatuses.DeadLettered;
                delivery.TerminalAtUtc = UtcNow;
                break;
            case PushSendOutcome.RetryLater:
                ScheduleRetry(delivery, result);
                break;
        }
        return result.Outcome;
    }

    private void ScheduleRetry(PushDelivery delivery, PushSendResult result)
    {
        var now = UtcNow;
        if (delivery.AttemptCount >= MaxAttempts)
        {
            delivery.Status = DeliveryStatuses.DeadLettered;
            delivery.TerminalAtUtc = now;
            return;
        }
        var backoff = delivery.AttemptCount switch
        {
            1 => TimeSpan.FromSeconds(30),
            2 => TimeSpan.FromMinutes(2),
            _ => TimeSpan.FromMinutes(5),
        } + _jitter();
        if (result.ErrorKind is "QUOTA_EXCEEDED" or "RESOURCE_EXHAUSTED")
        {
            // 429: honour Retry-After, never sooner than 1 minute.
            var floor = TimeSpan.FromMinutes(1);
            backoff = result.RetryAfter is { } retryAfter && retryAfter > floor
                ? retryAfter
                : floor;
        }
        else if (result.RetryAfter is { } retryAfter && retryAfter > backoff)
        {
            backoff = retryAfter;
        }

        var next = now + backoff;
        if (next >= delivery.ExpiresAtUtc)
        {
            // Never send past the TTL; expiring is the honest end.
            delivery.Status = DeliveryStatuses.Expired;
            delivery.TerminalAtUtc = now;
            return;
        }
        delivery.Status = DeliveryStatuses.RetryScheduled;
        delivery.NextAttemptAtUtc = next;
    }

    private async Task ExpireOverdueAsync(DateTime now, CancellationToken ct)
    {
        var overdue = await _db.Deliveries.IgnoreQueryFilters()
            .Where(x => (x.Status == DeliveryStatuses.Pending
                    || x.Status == DeliveryStatuses.RetryScheduled)
                && x.ExpiresAtUtc <= now)
            .Take(500)
            .ToListAsync(ct);
        foreach (var delivery in overdue)
        {
            delivery.Status = DeliveryStatuses.Expired;
            delivery.TerminalAtUtc = now;
            delivery.UpdatedAtUtc = now;
        }
        if (overdue.Count > 0)
            await _db.SaveChangesAsync(ct);
    }

    /// <summary>Retention (hourly from the worker): terminal
    /// deliveries 30 days, ledger events 90 days (reads/deliveries
    /// cascade), revoked devices 30 days (identifier is
    /// credential-like — do not keep forever), stale active devices
    /// (no-seen 60 days) revoked. Preferences die with tenant purge
    /// / membership removal, not here.</summary>
    public async Task RunRetentionAsync(CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var now = UtcNow;

        var stale = await _db.Devices.IgnoreQueryFilters()
            .Where(x => x.RevokedAtUtc == null && x.LastSeenAtUtc < now.AddDays(-60))
            .Take(500)
            .ToListAsync(ct);
        foreach (var device in stale)
        {
            device.RevokedAtUtc = now;
            device.RevokeReason = "stale";
        }
        if (stale.Count > 0)
            await _db.SaveChangesAsync(ct);

        await _db.Deliveries.IgnoreQueryFilters()
            .Where(x => x.TerminalAtUtc != null && x.TerminalAtUtc < now.AddDays(-30))
            .ExecuteDeleteAsync(ct);
        await _db.Events.IgnoreQueryFilters()
            .Where(x => x.CreatedAtUtc < now.AddDays(-90))
            .ExecuteDeleteAsync(ct);
        await _db.Devices.IgnoreQueryFilters()
            .Where(x => x.RevokedAtUtc != null && x.RevokedAtUtc < now.AddDays(-30))
            .ExecuteDeleteAsync(ct);
    }
}
