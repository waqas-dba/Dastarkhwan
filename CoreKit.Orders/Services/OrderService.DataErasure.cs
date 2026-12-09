using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// OrderService — tenant data erasure (B-21(a), D-128) and the placement
/// reference check behind Catalog's hard-delete guard (B-25(a)). Erasure is
/// a PLATFORM operation: it runs under an explicit tenant (a platform actor
/// has no ambient tenant), it anonymises only customer-identifying fields,
/// and it writes its audit row in the same transaction. Financial records —
/// subtotals, discounts, tax, totals, payments, refunds — are never touched:
/// the tenant's books stay reconcilable after its customers are forgotten.
/// </summary>
public sealed partial class OrderService : IOrderDataErasureService, IOrderPlacementReferenceChecker
{
    /// <summary>The replacement customer name on an anonymised order: a fixed
    /// marker, so a second erasure recognises already-erased rows and the
    /// staff surfaces read honestly ("this customer was erased") instead of
    /// showing a fabricated person.</summary>
    public const string ErasedCustomerName = "Erased customer";

    public async Task<OrdersResult<OrderDataErasureResultDto>> EraseTenantCustomerDataAsync(
        EraseTenantCustomerDataRequest request, CancellationToken ct = default)
    {
        // Platform-scope guard, fail closed (the D-030 pattern on the platform
        // leg): a trusted system call proceeds; otherwise the caller must be
        // an authenticated actor holding the platform erasure permission.
        if (!IsSystemCall)
        {
            if (ActorId is null
                || !await _permissions.HasPlatformPermissionAsync(
                    OrdersPermissionNames.PlatformDataErasure, ct))
                return Fail<OrderDataErasureResultDto>(ForbiddenCode, ForbiddenMessage, 403);
        }
        if (request is null || request.TenantId == Guid.Empty)
            return Fail<OrderDataErasureResultDto>("orders.validation",
                "A tenant must be named for the erasure.", 400);
        // Irreversible-with-confirmation semantics at the API level: without
        // the explicit confirmation flag nothing is touched.
        if (!request.ConfirmIrreversible)
            return Fail<OrderDataErasureResultDto>("orders.validation",
                "Data erasure is irreversible; the request must confirm that explicitly.", 400);

        var now = UtcNow;
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // The platform plane names its tenant explicitly and opts out of
            // the ambient-tenant filter (the public-plane discipline).
            var orders = await _db.Orders.IgnoreQueryFilters()
                .Where(x => x.TenantId == request.TenantId)
                .ToListAsync(ct);
            var anonymised = 0;
            foreach (var order in orders)
            {
                // Idempotent: an already-erased order (marker name + cleared
                // phone) is left exactly as it is and not counted twice.
                if (order.CustomerName == ErasedCustomerName && order.CustomerPhone.Length == 0)
                    continue;
                order.CustomerName = ErasedCustomerName;
                order.CustomerPhone = string.Empty;
                order.DeliveryAddress = null;
                order.DeliveryInstructions = null;
                order.Notes = null;
                // The geo snapshots are the customer's location: personal
                // data, erased with the address. The computed DISTANCE is an
                // operational aggregate (how far the rider travelled), not an
                // identifier, and stays with the financial/operational record.
                order.DeliveryLatitude = null;
                order.DeliveryLongitude = null;
                order.UpdatedAtUtc = now;
                order.ConcurrencyStamp = Guid.NewGuid();
                anonymised++;
            }
            var sessions = await _db.TableSessions.IgnoreQueryFilters()
                .Where(x => x.TenantId == request.TenantId)
                .ToListAsync(ct);
            var sessionsAnonymised = 0;
            foreach (var session in sessions)
            {
                if (session.CustomerName is null && session.CustomerPhone is null) continue;
                if (session.CustomerName == ErasedCustomerName && session.CustomerPhone is null) continue;
                session.CustomerName = ErasedCustomerName;
                session.CustomerPhone = null;
                sessionsAnonymised++;
            }
            // The audit row commits or rolls back WITH the anonymisation.
            _db.DataErasureLogs.Add(new OrderDataErasureLog
            {
                Id = Guid.NewGuid(), TenantId = request.TenantId,
                ActorUserId = ActorId, OrdersAnonymised = anonymised,
                TableSessionsAnonymised = sessionsAnonymised,
                Reason = string.IsNullOrWhiteSpace(request.Reason)
                    ? null
                    : request.Reason.Trim()[..Math.Min(500, request.Reason.Trim().Length)],
                ErasedAtUtc = now
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OrdersResult<OrderDataErasureResultDto>.Success(
                new OrderDataErasureResultDto(request.TenantId, anonymised, sessionsAnonymised, now));
        });
    }

    /// <summary>The placement-reference check (B-25(a)): true when any order
    /// of the named tenant carries a line naming one of the placements.
    /// OrderItem rows are children reached through their order (the grandchild
    /// discipline), so the tenant leg joins through ORD_Orders under an
    /// explicit tenant.</summary>
    public async Task<bool> AnyOrderReferencesPlacementsAsync(
        Guid tenantId, IReadOnlyList<Guid> menuItemIds, CancellationToken ct = default)
    {
        if (menuItemIds is null || menuItemIds.Count == 0) return false;
        var ids = menuItemIds.Distinct().ToArray();
        return await _db.OrderItems.IgnoreQueryFilters()
            .AnyAsync(x => ids.Contains(x.MenuItemId)
                && _db.Orders.IgnoreQueryFilters()
                    .Any(o => o.Id == x.OrderId && o.TenantId == tenantId), ct);
    }
}
