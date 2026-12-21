using CoreKit.Notifications.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Notifications.Services;

public sealed partial class NotificationsService : ITenantDataPurge
{
    /// <summary>Permanent tenant deletion: every tenant-scope row
    /// goes (devices carry identifiers, events/deliveries carry
    /// order facts). Platform rows and source cursors are
    /// unaffected. Idempotent; system scope so purge works post-RLS.</summary>
    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        await _db.Deliveries.IgnoreQueryFilters()
            .Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);
        await _db.EventReads.IgnoreQueryFilters()
            .Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);
        await _db.Events.IgnoreQueryFilters()
            .Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);
        await _db.Preferences.IgnoreQueryFilters()
            .Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);
        await _db.Devices.IgnoreQueryFilters()
            .Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);
    }
}
