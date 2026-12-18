using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// OrderService — tenant data erasure (B-21(a), D-128). Erasure is
/// a PLATFORM operation: it runs under an explicit tenant (a platform actor
/// has no ambient tenant), it anonymises only customer-identifying fields,
/// and it writes its audit row in the same transaction. Financial records —
/// subtotals, discounts, tax, totals, payments, refunds — are never touched:
/// the tenant's books stay reconcilable after its customers are forgotten.
/// </summary>
public sealed partial class OrderService : IOrderDataErasureService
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
        // MVP-19: tenant must exist (a typo'd id must never write a
        // fake erasure log row); the mandatory reason is the
        // validator's rule above.
        var tenantKnown = await _stores.GetStoreByTenantAsync(request.TenantId, ct) is not null
            || await _db.Orders.IgnoreQueryFilters().AnyAsync(x => x.TenantId == request.TenantId, ct);
        if (!tenantKnown)
            return Fail<OrderDataErasureResultDto>("orders.not_found",
                "That tenant was not found. Nothing was erased.", 404);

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
                // Free-text audit fields can carry the customer's name,
                // phone or address verbatim (an amendment history row
                // literally records "phone X -> Y"); they are scrubbed
                // with the rest, in ScrubErasedOrderTracesAsync below.
                order.DiscountReason = null;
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
                // Free-text cancel reason: same scrub class as history
                // reasons, and repaired even on an already-erased row.
                session.CancelReason = null;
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
                // The saved pin is the customer's location: erased with
                // the address text (the single-customer erase already
                // did this; the tenant leg must not leave it behind),
                // repaired even on an already-erased row.
                var pinScrubbed = address.Latitude is not null || address.Longitude is not null;
                address.Latitude = null;
                address.Longitude = null;
                if (address.AddressText == ErasedAddressText && address.DeliveryInstructions is null)
                {
                    if (pinScrubbed)
                    {
                        address.UpdatedAtUtc = now;
                        address.ConcurrencyStamp = Guid.NewGuid();
                    }
                    continue;
                }
                address.AddressText = ErasedAddressText;
                address.DeliveryInstructions = null;
                address.UpdatedAtUtc = now;
                address.ConcurrencyStamp = Guid.NewGuid();
            }
            // History reasons, suspicious-check notes and staff
            // notifications for every order of the tenant — including
            // orders an earlier erasure already anonymised, so a re-run
            // repairs traces the older erasure left behind.
            await ScrubErasedOrderTracesAsync(
                orders.Select(x => x.Id).ToArray(), request.TenantId, ct);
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

    /// <summary>
    /// Scrubs the personal-data traces that live OFF the order row for
    /// the given orders, inside the caller's transaction/save:
    /// status-history reasons (free text — an amendment row records the
    /// old and new name/phone/address verbatim), line notes (the
    /// customer's own words), suspicious-check notes (staff free text
    /// about the customer) and staff notifications (deleted outright:
    /// an inbox row pointing at an erased order serves nothing, and
    /// its per-user read rows cascade with it). Money, statuses,
    /// timestamps and reason CODES stay — the books and the timeline
    /// shape remain reconcilable. Shared by the tenant erasure above
    /// and the single-customer erase (CustomersAdmin), so the two
    /// paths can never drift into different scrub sets. Queries name
    /// their tenant/order ids explicitly and ignore query filters:
    /// the tenant leg runs on the platform plane with no ambient
    /// tenant, and the customer leg's orders are already resolved.
    /// </summary>
    private async Task ScrubErasedOrderTracesAsync(
        IReadOnlyCollection<Guid> orderIds, Guid tenantId, CancellationToken ct)
    {
        if (orderIds.Count == 0) return;
        var ids = orderIds.ToArray();
        // Already-erased orders skip the anonymise loop above, so the
        // discount free-text is (re-)scrubbed here for every order.
        var discountReasons = await _db.Orders.IgnoreQueryFilters()
            .Where(x => ids.Contains(x.Id) && x.DiscountReason != null)
            .ToListAsync(ct);
        foreach (var order in discountReasons) order.DiscountReason = null;
        var history = await _db.OrderStatusHistory
            .Where(x => ids.Contains(x.OrderId) && x.Reason != null)
            .ToListAsync(ct);
        foreach (var entry in history) entry.Reason = null;
        var lineNotes = await _db.OrderItems
            .Where(x => ids.Contains(x.OrderId) && x.Notes != null)
            .ToListAsync(ct);
        foreach (var item in lineNotes) item.Notes = null;
        var suspiciousNotes = await _db.SuspiciousReviews.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.OrderId) && x.Note != null)
            .ToListAsync(ct);
        foreach (var review in suspiciousNotes) review.Note = null;
        var notifications = await _db.OrderNotifications.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.OrderId))
            .ToListAsync(ct);
        _db.OrderNotifications.RemoveRange(notifications);
    }

    public async Task<OrdersResult<IReadOnlyList<OrderDataErasureLogDto>>> ListDataErasureLogAsync(
        Guid? tenantId = null, CancellationToken ct = default)
    {
        if (!IsSystemCall)
        {
            if (ActorId is null
                || !await _permissions.HasPlatformPermissionAsync(
                    OrdersPermissionNames.PlatformDataErasure, ct))
                return Fail<IReadOnlyList<OrderDataErasureLogDto>>(ForbiddenCode, ForbiddenMessage, 403);
        }
        var q = _db.DataErasureLogs.IgnoreQueryFilters().AsNoTracking().AsQueryable();
        if (tenantId is { } tid) q = q.Where(x => x.TenantId == tid);
        var rows = await q.OrderByDescending(x => x.ErasedAtUtc).Take(200)
            .Select(x => new OrderDataErasureLogDto(x.Id, x.TenantId, x.ActorUserId,
                x.OrdersAnonymised, x.TableSessionsAnonymised, x.Reason, x.ErasedAtUtc))
            .ToListAsync(ct);
        return OrdersResult<IReadOnlyList<OrderDataErasureLogDto>>.Success(rows);
    }
}
