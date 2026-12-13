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
        return Page(rows.Select(ToTenantAlertDto).ToList(), page, pageSize, total);
    }

    public async Task<SubscriptionResult<int>> GetUnreadAlertCountAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<int>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<int>("tenant.required", "A resolved tenant is required.", 400);
        var count = await _db.TenantAlerts.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ReadAtUtc == null, ct);
        return SubscriptionResult<int>.Success(count);
    }

    public async Task<SubscriptionResult<TenantAlertDto>> MarkAlertReadAsync(Guid alertId, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<TenantAlertDto>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<TenantAlertDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await _db.TenantAlerts.FirstOrDefaultAsync(x => x.Id == alertId && x.TenantId == tenantId, ct);
        if (row is null) return Fail<TenantAlertDto>("subscription.alert_not_found", "Alert was not found.", 404);
        if (row.ReadAtUtc is null)
        {
            // Idempotent: re-marking an already-read alert changes nothing.
            row.ReadAtUtc = UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return SubscriptionResult<TenantAlertDto>.Success(ToTenantAlertDto(row));
    }

    public async Task<SubscriptionResult<int>> MarkAllAlertsReadAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<int>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<int>("tenant.required", "A resolved tenant is required.", 400);
        // One set-based update over exactly this tenant's unread alerts;
        // already-read rows are untouched so first-read times stand, and a
        // repeat call updates nothing and returns 0 (idempotent). Same
        // shared tenant-wide semantics as MarkAlertReadAsync — the
        // shared-vs-per-user choice is the owner's, not made here.
        var now = UtcNow;
        var marked = await _db.TenantAlerts
            .Where(x => x.TenantId == tenantId && x.ReadAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAtUtc, now), ct);
        return SubscriptionResult<int>.Success(marked);
    }

    private static TenantAlertDto ToTenantAlertDto(TenantAlert row)
        => new(row.Id, row.Kind, row.PlanName, row.InvoiceNumber, row.AmountDue, row.Currency,
            row.PeriodStartUtc, row.PeriodEndUtc, row.GraceEndsAtUtc, row.DaysRemaining,
            row.CreatedAtUtc, row.ReadAtUtc is not null, row.ReadAtUtc);
}
