using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    // The tenant's portal alert inbox (D-044): the in-portal channel for the
    // D-043 payment alerts, decided by the Project Owner over email/WhatsApp
    // automation. Every operation stays inside the tenant query filter and
    // names the resolved tenant explicitly, so the caller only ever sees its
    // own alerts — and an alert id belonging to another tenant resolves to
    // nothing, the module's not-found behaviour for cross-tenant ids (the same
    // shape as GetTenantInvoiceAsync). The platform never reads this inbox; it
    // acts through the dues list and its manual WhatsApp share instead.

    public async Task<SubscriptionPage<TenantAlertDto>> ListTenantAlertsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct)) return Page(Array.Empty<TenantAlertDto>(), 1, 20, 0);
        if (CurrentTenantId is not { } tenantId) return Page(Array.Empty<TenantAlertDto>(), 1, 20, 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.TenantAlerts.AsNoTracking().Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var reads = await CallerAlertReadsAsync(rows.Select(r => r.Id).ToArray(), ct);
        return Page(rows.Select(r => ToTenantAlertDto(r,
            reads.TryGetValue(r.Id, out var at) ? at : null)).ToList(), page, pageSize, total);
    }

    public async Task<SubscriptionResult<int>> GetUnreadAlertCountAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<int>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<int>("tenant.required", "A resolved tenant is required.", 400);
        var count = ActorId is { } uid
            ? await _db.TenantAlerts.AsNoTracking().CountAsync(x => x.TenantId == tenantId
                && x.ReadAtUtc == null
                && !_db.TenantAlertReads.Any(r => r.AlertId == x.Id && r.UserId == uid), ct)
            : await _db.TenantAlerts.AsNoTracking()
                .CountAsync(x => x.TenantId == tenantId && x.ReadAtUtc == null, ct);
        return SubscriptionResult<int>.Success(count);
    }

    public async Task<SubscriptionResult<TenantAlertDto>> MarkAlertReadAsync(Guid alertId, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<TenantAlertDto>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<TenantAlertDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await _db.TenantAlerts.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == alertId && x.TenantId == tenantId, ct);
        if (row is null) return Fail<TenantAlertDto>("subscription.alert_not_found", "Alert was not found.", 404);
        // MVP-15 per-user read: only the caller's badge clears.
        var now = UtcNow;
        if (ActorId is { } uid)
        {
            var existing = await _db.TenantAlertReads.AsNoTracking()
                .FirstOrDefaultAsync(r => r.AlertId == alertId && r.UserId == uid, ct);
            if (existing is not null) now = existing.ReadAtUtc;
            else
            {
                _db.TenantAlertReads.Add(new TenantAlertRead
                    { AlertId = alertId, TenantId = tenantId, UserId = uid, ReadAtUtc = now });
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateException ex) when (IsUniqueViolation(ex))
                {
                    // Only the duplicate-insert race is swallowed (a
                    // concurrent mark by the same user won); any other
                    // database failure surfaces instead of reporting a
                    // read that never persisted (must-fix 7).
                    _db.ChangeTracker.Clear();
                    var raced = await _db.TenantAlertReads.AsNoTracking()
                        .FirstOrDefaultAsync(r => r.AlertId == alertId && r.UserId == uid, ct);
                    if (raced is not null) now = raced.ReadAtUtc;
                }
            }
        }
        return SubscriptionResult<TenantAlertDto>.Success(ToTenantAlertDto(row, now));
    }

    public async Task<SubscriptionResult<int>> MarkAllAlertsReadAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<int>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<int>("tenant.required", "A resolved tenant is required.", 400);
        if (ActorId is not { } uid) return SubscriptionResult<int>.Success(0);
        // Must-fix 7: loop in batches until NOTHING unread remains —
        // the former single Take(1000) reported success while alerts
        // past the cap stayed unread, and its catch swallowed every
        // DbUpdateException as if the marks had persisted. Now only a
        // duplicate-insert race (concurrent mark by the same user) is
        // retried, re-selecting what is still unread; any other
        // database failure surfaces. The returned count is exactly the
        // rows THIS call inserted, and remaining unread is 0 on success
        // (GetUnreadAlertCountAsync reports it independently).
        var marked = 0;
        var raceRetries = 0;
        for (;;)
        {
            var unreadIds = await _db.TenantAlerts.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ReadAtUtc == null
                    && !_db.TenantAlertReads.Any(r => r.AlertId == x.Id && r.UserId == uid))
                .Select(x => x.Id).Take(1000).ToListAsync(ct);
            if (unreadIds.Count == 0)
                return SubscriptionResult<int>.Success(marked);
            var now = UtcNow;
            foreach (var id in unreadIds)
                _db.TenantAlertReads.Add(new TenantAlertRead
                    { AlertId = id, TenantId = tenantId, UserId = uid, ReadAtUtc = now });
            try
            {
                await _db.SaveChangesAsync(ct);
                marked += unreadIds.Count;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex) && raceRetries < 10)
            {
                // Lost some rows to a concurrent mark: the batch rolled
                // back, so re-select only what is still unread and
                // continue. Bounded: persistent contention surfaces.
                _db.ChangeTracker.Clear();
                raceRetries++;
            }
        }
    }

    private async Task<IReadOnlyDictionary<Guid, DateTime>> CallerAlertReadsAsync(
        Guid[] alertIds, CancellationToken ct)
    {
        if (ActorId is not { } uid || alertIds.Length == 0)
            return new Dictionary<Guid, DateTime>();
        var rows = await _db.TenantAlertReads.AsNoTracking()
            .Where(r => r.UserId == uid && alertIds.Contains(r.AlertId)).ToListAsync(ct);
        return rows.ToDictionary(r => r.AlertId, r => r.ReadAtUtc);
    }

    /// <summary>MVP-15: stage one inbox alert with a dedupe identity.
    /// Caller saves (rides the caller's transaction). Returns false when
    /// the same episode already alerted.</summary>
    internal async Task<bool> StageInboxAlertAsync(Guid tenantId, SubscriptionAlertKind kind,
        string planName, Guid? invoiceId, string? invoiceNumber, decimal amountDue,
        string currency, DateTime periodStartUtc, DateTime periodEndUtc,
        string dedupeKey, CancellationToken ct, int? daysRemaining = null)
    {
        if (await _db.TenantAlerts.IgnoreQueryFilters()
                .AnyAsync(x => x.DedupeKey == dedupeKey, ct)) return false;
        if (_db.ChangeTracker.Entries<TenantAlert>()
                .Any(e => e.Entity.DedupeKey == dedupeKey)) return false;
        _db.TenantAlerts.Add(new TenantAlert
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Kind = kind, PlanName = planName,
            InvoiceId = invoiceId, InvoiceNumber = invoiceNumber, AmountDue = amountDue,
            Currency = currency, PeriodStartUtc = periodStartUtc, PeriodEndUtc = periodEndUtc,
            DaysRemaining = daysRemaining, CreatedAtUtc = UtcNow, DedupeKey = dedupeKey
        });
        return true;
    }

    private static TenantAlertDto ToTenantAlertDto(TenantAlert row, DateTime? callerReadAtUtc = null)
        => new(row.Id, row.Kind, row.PlanName, row.InvoiceNumber, row.AmountDue, row.Currency,
            row.PeriodStartUtc, row.PeriodEndUtc, row.GraceEndsAtUtc, row.DaysRemaining,
            row.CreatedAtUtc, callerReadAtUtc is not null || row.ReadAtUtc is not null,
            callerReadAtUtc ?? row.ReadAtUtc);
}
