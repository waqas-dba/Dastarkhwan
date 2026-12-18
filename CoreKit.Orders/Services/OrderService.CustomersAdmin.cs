using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// MVP-09 customer duplicate handling, branch visibility, erase/export
/// and honest counts. Merge/correct/delete/erase are tenant-wide writes
/// (orders.update fresh + the Customers gate tenant leg): a branch-only
/// job can READ its branch's customers but cannot rewrite the book.
/// Order snapshots are never rewritten by merge/delete; erase follows
/// the B-21 anonymisation discipline (money rows stay).
/// </summary>
public sealed partial class OrderService
{
    private sealed record GenuineStats(int Count, DateTime? FirstAtUtc,
        DateTime? LastAtUtc, string? LatestName);

    /// <summary>Genuine-order stats per customer: cancelled, rejected and
    /// staff-reviewed-as-fake (CancelledAsDuplicate) orders excluded.</summary>
    private async Task<Dictionary<Guid, GenuineStats>> GenuineStatsAsync(
        Guid[] customerIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, GenuineStats>();
        if (customerIds.Length == 0) return result;
        var fakeOrderIds = _db.SuspiciousReviews
            .Where(r => r.Outcome == SuspiciousReviewOutcome.CancelledAsDuplicate)
            .Select(r => r.OrderId);
        var rows = await _db.Orders.AsNoTracking()
            .Where(o => o.CustomerId != null && customerIds.Contains(o.CustomerId.Value)
                && o.OrderStatus != OrderStatus.Cancelled
                && o.OrderStatus != OrderStatus.Rejected
                && !fakeOrderIds.Contains(o.Id))
            .GroupBy(o => o.CustomerId!.Value)
            .Select(g => new
            {
                CustomerId = g.Key,
                Count = g.Count(),
                First = g.Min(o => o.CreatedAtUtc),
                Last = g.Max(o => o.CreatedAtUtc),
            })
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            var latestName = await _db.Orders.AsNoTracking()
                .Where(o => o.CustomerId == row.CustomerId
                    && o.OrderStatus != OrderStatus.Cancelled
                    && o.OrderStatus != OrderStatus.Rejected
                    && !fakeOrderIds.Contains(o.Id))
                .OrderByDescending(o => o.CreatedAtUtc).ThenByDescending(o => o.Id)
                .Select(o => o.CustomerName)
                .FirstOrDefaultAsync(ct);
            result[row.CustomerId] = new GenuineStats(row.Count, row.First, row.Last, latestName);
        }
        return result;
    }

    /// <summary>Branch visibility for one customer: tenant-wide callers
    /// see everyone; branch-scoped callers only customers who ordered at
    /// one of their branches. Missing/foreign reads as not-visible.</summary>
    private async Task<bool> CustomerVisibleAsync(Guid customerId, CancellationToken ct)
    {
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is not { } authorized)
            return true;
        return await _db.Orders.AsNoTracking().AnyAsync(
            o => o.CustomerId == customerId && authorized.Contains(o.BranchId), ct);
    }

    private async Task<OrdersResult<T>?> GuardCustomerAdminAsync<T>(CancellationToken ct)
    {
        if (await GuardAsync<T>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (!await TenantOnlyAsync(OrdersPermissionNames.Update, fresh: true, ct)
            || !await HasCustomersReportsAccessAsync(fresh: true, tenantOnly: true, ct))
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return null;
    }

    public async Task<OrdersResult<CustomerDetailDto>> MergeCustomersAsync(
        Guid survivorId, MergeCustomersRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardCustomerAdminAsync<CustomerDetailDto>(ct) is { } guard) return guard;
        if (request.SourceCustomerId == survivorId)
            return Fail<CustomerDetailDto>("orders.validation",
                "A customer cannot be merged into themselves.", 400);
        var survivor = await LoadCustomerTrackedAsync(survivorId, ct);
        var source = await LoadCustomerTrackedAsync(request.SourceCustomerId, ct);
        if (survivor is null || source is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(survivor.TenantId, ct) is { } suspended)
            return suspended;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        // Orders follow the survivor by reference; snapshots unchanged.
        // Tracked load, not ExecuteUpdate: a bulk update bypasses the
        // change tracker, leaving any already-tracked order instance
        // (e.g. from placement in the same scope) holding the stale
        // source link — later reads in this scope would resurrect it.
        foreach (var order in await _db.Orders
                     .Where(o => o.CustomerId == source.Id).ToListAsync(ct))
            order.CustomerId = survivor.Id;
        // Addresses move, skipping text the survivor already has.
        foreach (var address in source.Addresses.ToList())
        {
            if (survivor.Addresses.Any(a => string.Equals(
                    a.AddressText.Trim(), address.AddressText.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
            {
                _db.CustomerAddresses.Remove(address);
            }
            else
            {
                address.CustomerId = survivor.Id;
                if (address.IsDefault && survivor.Addresses.Any(a => a.IsDefault))
                    address.IsDefault = false;
            }
        }
        // Staff notes/preferences: keep the survivor's, fill gaps from source.
        survivor.Notes ??= source.Notes;
        survivor.Preferences ??= source.Preferences;
        survivor.OrderCount += source.OrderCount;
        if (source.FirstOrderAtUtc < survivor.FirstOrderAtUtc)
            survivor.FirstOrderAtUtc = source.FirstOrderAtUtc;
        if (source.LastOrderAtUtc > survivor.LastOrderAtUtc)
        {
            survivor.LastOrderAtUtc = source.LastOrderAtUtc;
            survivor.DisplayName = source.DisplayName;
        }
        survivor.UpdatedAtUtc = UtcNow;
        survivor.ConcurrencyStamp = Guid.NewGuid();
        _db.Customers.Remove(source);
        var merged = await SaveCustomerAsync(survivor.Id, ct);
        if (merged.IsSuccess) await tx.CommitAsync(ct);
        return merged;
    }

    public async Task<OrdersResult<CustomerDetailDto>> CorrectCustomerPhoneAsync(
        Guid customerId, CorrectCustomerPhoneRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardCustomerAdminAsync<CustomerDetailDto>(ct) is { } guard) return guard;
        var normalized = OrdersPhone.Normalize(request.Phone);
        if (normalized is null)
            return Fail<CustomerDetailDto>("orders.validation",
                "That phone number does not look like a Pakistani mobile number.", 400);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(customer.TenantId, ct) is { } suspended)
            return suspended;
        if (normalized != customer.NormalizedPhone
            && await _db.Customers.AsNoTracking().AnyAsync(
                x => x.Id != customerId && x.NormalizedPhone == normalized, ct))
            return Fail<CustomerDetailDto>("orders.customer_phone_taken",
                "Another customer already has that number. Merge the two customers instead.", 409);
        customer.NormalizedPhone = normalized;
        customer.UpdatedAtUtc = UtcNow;
        customer.ConcurrencyStamp = Guid.NewGuid();
        return await SaveCustomerAsync(customer.Id, ct);
    }

    public async Task<OrdersResult<bool>> DeleteCustomerAsync(
        Guid customerId, CancellationToken ct = default)
    {
        if (await GuardCustomerAdminAsync<bool>(ct) is { } guard) return guard;
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<bool>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<bool>(customer.TenantId, ct) is { } suspended)
            return suspended;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        // Orders keep their snapshots; only the link goes. Tracked
        // load for the same stale-tracker reason as merge above.
        foreach (var order in await _db.Orders
                     .Where(o => o.CustomerId == customerId).ToListAsync(ct))
            order.CustomerId = null;
        _db.Customers.Remove(customer); // addresses cascade
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return OrdersResult<bool>.Success(true);
    }

    public async Task<OrdersResult<bool>> EraseCustomerAsync(
        Guid customerId, EraseCustomerRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardCustomerAdminAsync<bool>(ct) is { } guard) return guard;
        if (!request.ConfirmIrreversible)
            return Fail<bool>("orders.validation",
                "Erasing cannot be undone — please confirm first.", 400);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<bool>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<bool>(customer.TenantId, ct) is { } suspended)
            return suspended;
        var now = UtcNow;
        // The same order set the history/export reads use: linked rows
        // plus unlinked rows whose phone matches (the defensive leg) —
        // erasing only the linked ones would leave this customer's
        // personal data on the unlinked ones. Resolved BEFORE the
        // phone placeholder replaces the match key below.
        var phone = customer.NormalizedPhone;
        var orders = await _db.Orders
            .Where(o => o.CustomerId == customerId
                || (o.CustomerId == null && o.CustomerPhone == phone))
            .ToListAsync(ct);
        foreach (var order in orders)
        {
            order.CustomerName = ErasedCustomerName;
            order.CustomerPhone = string.Empty;
            order.DeliveryAddress = null;
            order.DeliveryInstructions = null;
            order.Notes = null;
            order.DiscountReason = null;
            order.DeliveryLatitude = null;
            order.DeliveryLongitude = null;
            order.UpdatedAtUtc = now;
            order.ConcurrencyStamp = Guid.NewGuid();
        }
        // History reasons / line notes / suspicious notes /
        // notifications: the tenant erasure's scrub set, shared so
        // the two erase paths cannot drift.
        await ScrubErasedOrderTracesAsync(
            orders.Select(o => o.Id).ToArray(), customer.TenantId, ct);
        // Table sessions carrying this customer's phone as the sitting
        // party's contact are the same personal data off the order row.
        var sessions = await _db.TableSessions
            .Where(x => x.CustomerPhone == phone)
            .ToListAsync(ct);
        foreach (var session in sessions)
        {
            session.CustomerName = ErasedCustomerName;
            session.CustomerPhone = null;
            session.CancelReason = null;
        }
        customer.DisplayName = ErasedCustomerName;
        customer.NormalizedPhone = "erased-" + customer.Id.ToString("N")[..12];
        customer.Notes = null;
        customer.Preferences = null;
        customer.UpdatedAtUtc = now;
        customer.ConcurrencyStamp = Guid.NewGuid();
        foreach (var address in customer.Addresses)
        {
            address.AddressText = ErasedAddressText;
            address.DeliveryInstructions = null;
            address.Latitude = null;
            address.Longitude = null;
            address.UpdatedAtUtc = now;
            address.ConcurrencyStamp = Guid.NewGuid();
        }
        await _db.SaveChangesAsync(ct);
        return OrdersResult<bool>.Success(true);
    }

    public async Task<OrdersResult<CustomerExportDto>> ExportCustomerAsync(
        Guid customerId, CancellationToken ct = default)
    {
        if (await GuardAsync<CustomerExportDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<CustomerExportDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (!await CustomerVisibleAsync(customerId, ct))
            return Fail<CustomerExportDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        var detail = await LoadCustomerDetailAsync(customerId, ct);
        if (detail is null)
            return Fail<CustomerExportDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        // Export ALL of the customer's orders, paging through the
        // list read (100/page): a privacy export that silently stops
        // at the first page looks complete and is not. The loop ends
        // on the list's own total count, or on an empty page if rows
        // moved under the read — never on a silent cap.
        var all = new List<OrderSummaryDto>();
        for (var page = 1; ; page++)
        {
            var chunk = await ListCustomerOrdersAsync(customerId, page, 100, ct);
            all.AddRange(chunk.Items);
            if (chunk.Items.Count == 0 || all.Count >= chunk.TotalCount) break;
        }
        return OrdersResult<CustomerExportDto>.Success(
            new CustomerExportDto(detail, all));
    }
}
