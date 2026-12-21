using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Notifications.Services;

/// <summary>
/// Fan-out: inbox scan → ledger event → candidate deliveries.
/// Fan-out proposes only; PushEligibility + permission recheck at
/// send time decide. Devices registered after the event was created
/// get no delivery for it (reinstall/login must not replay stale
/// buzzes inside the overlap window).
/// </summary>
public sealed partial class NotificationsService
{
    internal const int ScanBatch = 200;
    internal static readonly TimeSpan ScanOverlap = TimeSpan.FromMinutes(10);

    /// <summary>Cursor order is PostgreSQL uuid order (memcmp of the
    /// 16 bytes), which is canonical "N"-string ordinal order. Every
    /// cursor advance and overlap-skip comparison goes through here
    /// in explicit "N" ordinal terms — never Guid.CompareTo, whose
    /// ordering is a runtime implementation detail (signed field
    /// comparison in older runtimes disagrees inside a
    /// same-timestamp cluster). The scan readers' EF
    /// ordering/comparison evaluates in uuid order on PostgreSQL
    /// (and equivalent text order on SQLite).</summary>
    internal static bool IsAfterCursor(
        DateTime createdAtUtc, Guid id, DateTime cursorCreatedAtUtc, Guid cursorId)
        => createdAtUtc > cursorCreatedAtUtc
           || (createdAtUtc == cursorCreatedAtUtc
               && string.CompareOrdinal(id.ToString("N"), cursorId.ToString("N")) > 0);

    /// <summary>One worker pass of scan-derived fan-out for both
    /// inbox sources. Returns events fanned out. Skipped entirely
    /// while the provider is not configured: the cursor seeds at
    /// deploy-time max on the first configured scan, so history and
    /// the config-off period never buzz.</summary>
    public async Task<int> FanOutScanAsync(CancellationToken ct = default)
    {
        if (_sources is null || !_options.IsConfigured) return 0;
        using var _ = _rls?.EnterSystem();
        var total = 0;
        total += await ScanSourceAsync(PushKindCatalog.SourceOrders, ct);
        total += await ScanSourceAsync(PushKindCatalog.SourceSubscription, ct);
        return total;
    }

    private async Task<int> ScanSourceAsync(string source, CancellationToken ct)
    {
        var cursor = await _db.Cursors.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Source == source, ct);
        if (cursor is null)
        {
            // Deploy-time seed: start at the newest existing row.
            // Nothing historical fans out, ever.
            var latest = await _sources!.GetLatestCursorAsync(source, ct);
            cursor = new PushSourceCursor
            {
                Source = source,
                LastCreatedAtUtc = latest?.CreatedAtUtc ?? UtcNow,
                LastId = latest?.Id ?? Guid.Empty,
                UpdatedAtUtc = UtcNow,
            };
            _db.Cursors.Add(cursor);
            await _db.SaveChangesAsync(ct);
            return 0;
        }

        var fanned = 0;

        // Forward read from the exact cursor first: progress can
        // never starve behind a busy overlap window.
        var forward = await _sources!.ListSinceAsync(
            source, cursor.LastCreatedAtUtc, cursor.LastId, ScanBatch, ct);
        foreach (var row in forward)
        {
            if (await FanOutSourceEventAsync(row, ct))
                fanned++;
            if (IsAfterCursor(row.CreatedAtUtc, row.SourceEventId,
                    cursor.LastCreatedAtUtc, cursor.LastId))
            {
                cursor.LastCreatedAtUtc = row.CreatedAtUtc;
                cursor.LastId = row.SourceEventId;
            }
        }

        // Overlap re-read: a raising transaction can commit after a
        // later-stamped row was already scanned. The ledger unique
        // key absorbs repeats. Paged (bounded) so a late row deep in
        // a busy window is still reached; the cursor never moves
        // backwards.
        var since = cursor.LastCreatedAtUtc - ScanOverlap;
        var pageAfterCreated = since;
        var pageAfterId = Guid.Empty;
        for (var page = 0; page < 3; page++)
        {
            var rows = await _sources!.ListSinceAsync(
                source, pageAfterCreated, pageAfterId, ScanBatch, ct);
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                if (IsAfterCursor(row.CreatedAtUtc, row.SourceEventId,
                        cursor.LastCreatedAtUtc, cursor.LastId))
                    continue; // already covered by the forward read
                if (await FanOutSourceEventAsync(row, ct))
                    fanned++;
            }
            var last = rows[^1];
            pageAfterCreated = last.CreatedAtUtc;
            pageAfterId = last.SourceEventId;
            if (rows.Count < ScanBatch) break;
        }
        cursor.UpdatedAtUtc = UtcNow;
        await _db.SaveChangesAsync(ct);
        return fanned;
    }

    /// <summary>Ledger + candidate deliveries for one inbox row.
    /// False when the kind is unmapped (Phase-2 kinds) or the event
    /// already fanned out (overlap re-read / restart).</summary>
    internal async Task<bool> FanOutSourceEventAsync(PushSourceEventDto row, CancellationToken ct)
    {
        if (!PushKindCatalog.TryGet(row.Source, row.Kind, out var definition))
            return false;
        var exists = await _db.Events.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.Source == row.Source && x.SourceEventId == row.SourceEventId, ct);
        if (exists) return false;

        var evt = new NotificationEvent
        {
            Id = Guid.NewGuid(),
            Scope = NotificationScopes.Tenant,
            TenantId = row.TenantId,
            BranchId = row.BranchId,
            BranchNameSnapshot = row.BranchName,
            Source = row.Source,
            SourceEventId = row.SourceEventId,
            Kind = row.Kind,
            Category = definition.Category,
            OrderId = row.OrderId,
            OrderNumber = row.OrderNumber,
            CreatedAtUtc = row.CreatedAtUtc,
            ExpiresAtUtc = row.CreatedAtUtc + definition.Ttl,
        };
        _db.Events.Add(evt);
        await CreateDeliveriesAsync(evt, definition, ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Racing worker/restart inserted the same ledger event;
            // the unique key is the arbiter.
            _db.ChangeTracker.Clear();
            return false;
        }
        return true;
    }

    /// <summary>Ledger raise for security/platform kinds (Phase 2/3
    /// raise sites; the seam, schema and fan-out ship now). Never
    /// throws into the caller's path.</summary>
    public async Task RaiseAsync(string scope, Guid? tenantId, string kind,
        Guid? subjectUserId, string dedupeKey, CancellationToken ct = default)
    {
        try
        {
            if (!PushKindCatalog.TryGetRaised(kind, scope, out var definition))
            {
                _logger?.LogWarning("Notification raise ignored for unmapped kind {Kind}.", kind);
                return;
            }
            if (scope == NotificationScopes.Tenant && (tenantId is null || tenantId == Guid.Empty))
                return;
            var effectiveTenant = scope == NotificationScopes.Platform
                ? AccessScope.PlatformId
                : tenantId!.Value;
            // Dedupe-key contract: the key must name its tenant (the
            // platform sentinel on the platform plane) and, for
            // subject-only kinds, its subject — the unique key is
            // (Source, DedupeKey), so an unscoped key like "sec-1"
            // would let one tenant's raise silently swallow another
            // tenant's (or another user's) alert. A key that does
            // not carry both ids is refused, never stored.
            if (!DedupeKeyNamesScope(dedupeKey, effectiveTenant, subjectUserId))
            {
                _logger?.LogWarning(
                    "Notification raise ignored for kind {Kind}: dedupe key does not name its tenant/subject.",
                    kind);
                return;
            }

            using var _ = _rls?.EnterSystem();
            var exists = await _db.Events.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.Source == definition.Source && x.DedupeKey == dedupeKey, ct);
            if (exists) return;

            var now = UtcNow;
            var evt = new NotificationEvent
            {
                Id = Guid.NewGuid(),
                Scope = scope,
                TenantId = effectiveTenant,
                Source = definition.Source,
                DedupeKey = dedupeKey,
                Kind = definition.Kind,
                Category = definition.Category,
                SubjectUserId = subjectUserId,
                CreatedAtUtc = now,
                ExpiresAtUtc = now + definition.Ttl,
            };
            _db.Events.Add(evt);
            await CreateDeliveriesAsync(evt, definition, ct);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning("Notification raise failed for kind {Kind}.", kind);
            _db.ChangeTracker.Clear();
        }
    }

    internal static bool DedupeKeyNamesScope(
        string? dedupeKey, Guid effectiveTenantId, Guid? subjectUserId)
        => !string.IsNullOrWhiteSpace(dedupeKey)
           && dedupeKey.Contains(effectiveTenantId.ToString("N"),
               StringComparison.OrdinalIgnoreCase)
           && (subjectUserId is not { } subject
               || dedupeKey.Contains(subject.ToString("N"),
                   StringComparison.OrdinalIgnoreCase));

    /// <summary>Candidate deliveries for every recipient device that
    /// existed when the event was created. Recipients with no device
    /// get no row — the ledger event is their audit record, and the
    /// inbox remains visible in-app.</summary>
    private async Task CreateDeliveriesAsync(
        NotificationEvent evt, PushKindDefinition definition, CancellationToken ct)
    {
        var recipients = await _resolver.ResolveRecipientsAsync(
            definition, evt.Scope, evt.TenantId, evt.BranchId, evt.SubjectUserId, ct);
        if (recipients.Count == 0) return;

        var devices = await _db.Devices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Scope == evt.Scope && x.TenantId == evt.TenantId
                && recipients.Contains(x.UserId) && x.RevokedAtUtc == null
                && x.FirstRegisteredAtUtc <= evt.CreatedAtUtc)
            .ToListAsync(ct);
        foreach (var device in devices)
            _db.Deliveries.Add(NewDelivery(evt, device, UtcNow));
    }

    internal static PushDelivery NewDelivery(
        NotificationEvent evt, DeviceRegistration device, DateTime now)
        => new()
        {
            Id = Guid.NewGuid(),
            EventId = evt.Id,
            DeviceRegistrationId = device.Id,
            Scope = evt.Scope,
            TenantId = evt.TenantId,
            UserId = device.UserId,
            Status = DeliveryStatuses.Pending,
            AttemptCount = 0,
            NextAttemptAtUtc = now,
            ExpiresAtUtc = evt.ExpiresAtUtc,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

    internal static void MarkSuppressed(PushDelivery delivery, string reason, DateTime now)
    {
        delivery.Status = DeliveryStatuses.Suppressed;
        delivery.SuppressionReason = reason;
        delivery.LeaseOwner = null;
        delivery.LeaseExpiresAtUtc = null;
        delivery.TerminalAtUtc = now;
        delivery.UpdatedAtUtc = now;
    }
}
