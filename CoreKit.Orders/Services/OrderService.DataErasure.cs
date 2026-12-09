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

    /// <summary>The replacement address text on an anonymised customer
    /// address (A-01, D-131): a fixed marker like the name above — the
    /// column is required, so the text is replaced, not nulled.</summary>
    public const string ErasedAddressText = "Erased address";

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
        if (request is null)
            return Fail<OrderDataErasureResultDto>("orders.validation",
                "A tenant must be named for the erasure.", 400);
        // Shape (FluentValidation Stage 4), via
        // EraseTenantCustomerDataRequestValidator at the former checks'
        // position: a tenant must be named, and the irreversible operation
        // must be explicitly confirmed — without the flag nothing is touched.
        if (await FirstValidationErrorAsync(_eraseDataValidator, request, ct) is { } erasureValidation)
            return Fail<OrderDataErasureResultDto>("orders.validation", erasureValidation, 400);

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
            // A-01 (D-131): the customer records this erasure originally
            // predated (B-21 landed before A-01 existed). Without this
            // leg the personal data would survive erasure concentrated
            // in ORD_Customers / ORD_CustomerAddresses — the two tables
            // the A-01 design obliged B-21's operation to cover. Same
            // discipline as the order rows: identifying fields are
            // anonymised; operational facts (order counts, first/last
            // order timestamps) stay, so the books remain reconcilable.
            // The phone is the record's unique identity within the
            // tenant, so it cannot be blanked like an order's phone
            // (the (TenantId, NormalizedPhone) unique index would
            // collide across erased rows): it is replaced by a per-row
            // non-identifying placeholder derived from the row's own
            // random Guid ("erased-" + 12 hex chars = 19, inside the
            // 20-char column), which also makes a second erasure
            // recognise the row as already erased.
            var customers = await _db.Customers.IgnoreQueryFilters()
                .Where(x => x.TenantId == request.TenantId)
                .ToListAsync(ct);
            foreach (var customer in customers)
            {
                if (customer.DisplayName == ErasedCustomerName
                    && customer.NormalizedPhone.StartsWith("erased-", StringComparison.Ordinal))
                    continue;
                customer.DisplayName = ErasedCustomerName;
                customer.NormalizedPhone = "erased-" + customer.Id.ToString("N")[..12];
                customer.Notes = null;
                customer.Preferences = null;
                customer.UpdatedAtUtc = now;
                customer.ConcurrencyStamp = Guid.NewGuid();
            }
            var customerIds = customers.Select(x => x.Id).ToArray();
            var customerAddresses = await _db.CustomerAddresses
                .Where(x => customerIds.Contains(x.CustomerId))
                .ToListAsync(ct);
            foreach (var address in customerAddresses)
            {
                if (address.AddressText == ErasedAddressText && address.DeliveryInstructions is null)
                    continue;
                address.AddressText = ErasedAddressText;
                address.DeliveryInstructions = null;
                address.UpdatedAtUtc = now;
                address.ConcurrencyStamp = Guid.NewGuid();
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
