using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// OrderService — customer management (A-01, D-131; PRD §7). The
/// customer record is a materialized, Orders-owned entity keyed by
/// (TenantId, normalized phone), upserted inside the placement
/// transaction on every channel. It is an operational record for
/// staff, NOT a customer account: no credentials, no customer login,
/// no public surface; guest checkout is unchanged. A derived
/// query-time projection was rejected because staff-editable
/// notes/preferences and a curated saved-address book require real
/// rows (D-131).
///
/// Authorization: reads under orders.view, staff edits under
/// orders.update (fresh), re-checked in-layer like every operation
/// (D-030); writes also follow the module's suspended-tenant guard.
/// No new permission keys. A foreign tenant's customer is
/// orders.not_found via the fail-closed query filter.
/// </summary>
public sealed partial class OrderService : IOrderCustomerService
{
    private const string CustomerNotFoundMessage = "The customer was not found.";
    private const string AddressNotFoundMessage = "The address was not found.";

    /// <summary>The placement auto-capture cap (D-131): at most this
    /// many addresses are captured automatically per customer — the
    /// cap exists to stop typo-driven book pollution from one-off
    /// addresses. Staff adds through the address endpoints are NOT
    /// capped (staff curation is deliberate).</summary>
    private const int MaxAutoCapturedAddresses = 10;

    /// <summary>The pinned name of the (TenantId, NormalizedPhone)
    /// unique index (see OrdersDbContext): the placement catch
    /// identifies a customer-upsert race by this constraint name where
    /// the provider exposes it.</summary>
    internal const string CustomerPhoneUniqueIndexName = "IX_ORD_Customers_TenantId_NormalizedPhone";

    // -------------------------------------------------------------------
    // Placement upsert (called from the funnel's insert transaction)
    // -------------------------------------------------------------------

    /// <summary>
    /// Load-or-create the customer for (order.TenantId,
    /// order.CustomerPhone) and link the order to it — called inside
    /// the placement transaction beside StageNotification, AFTER
    /// idempotency replay has already returned, so a replay never
    /// double-counts (the exact discipline the notification staging
    /// relies on). Runs under IgnoreQueryFilters + an explicit tenant
    /// because the funnel serves planes with no ambient tenant (the
    /// public-plane discipline). Address capture is Delivery-only,
    /// mirroring the order row's own rule that address fields exist
    /// only for Delivery.
    /// </summary>
    internal async Task UpsertCustomerForOrderAsync(Order order, CancellationToken ct)
    {
        // E-02: an anonymous table guest (no mobile given) creates NO
        // customer record — otherwise every anonymous guest would
        // collapse into one shared ""-phone customer. The order
        // simply carries no CustomerId.
        if (string.IsNullOrWhiteSpace(order.CustomerPhone)) return;
        var customer = await _db.Customers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == order.TenantId
                && x.NormalizedPhone == order.CustomerPhone, ct);
        if (customer is null)
        {
            customer = new Customer
            {
                Id = Guid.NewGuid(),
                TenantId = order.TenantId,
                NormalizedPhone = order.CustomerPhone,
                DisplayName = order.CustomerName,
                OrderCount = 1,
                FirstOrderAtUtc = order.CreatedAtUtc,
                LastOrderAtUtc = order.CreatedAtUtc,
                ConcurrencyStamp = Guid.NewGuid(),
                CreatedAtUtc = UtcNow,
            };
            _db.Customers.Add(customer);
        }
        else
        {
            // Name is a derived fact: the latest order wins — unless
            // this order gave no name (E-02 phone-only guest), which
            // must not overwrite a real name with "Table guest".
            if (!string.IsNullOrWhiteSpace(order.CustomerName)
                && order.CustomerName is not ("Table guest" or "Counter guest"))
                customer.DisplayName = order.CustomerName;
            customer.OrderCount += 1;
            customer.LastOrderAtUtc = order.CreatedAtUtc;
            customer.UpdatedAtUtc = UtcNow;
            customer.ConcurrencyStamp = Guid.NewGuid();
        }
        order.CustomerId = customer.Id;

        if (order.OrderType != OrderType.Delivery || string.IsNullOrWhiteSpace(order.DeliveryAddress))
            return;
        var addresses = await _db.CustomerAddresses
            .Where(x => x.CustomerId == customer.Id)
            .ToListAsync(ct);
        var trimmed = order.DeliveryAddress.Trim();
        var match = addresses.FirstOrDefault(x =>
            string.Equals(x.AddressText.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            match.LastUsedAtUtc = order.CreatedAtUtc;
            if (!string.IsNullOrWhiteSpace(order.DeliveryInstructions))
                match.DeliveryInstructions = order.DeliveryInstructions;
            // MVP-10: keep the newest pin for this address.
            if (order.DeliveryLatitude is not null && order.DeliveryLongitude is not null)
            {
                match.Latitude = order.DeliveryLatitude;
                match.Longitude = order.DeliveryLongitude;
            }
        }
        else if (addresses.Count < MaxAutoCapturedAddresses)
        {
            _db.CustomerAddresses.Add(new CustomerAddress
            {
                Id = Guid.NewGuid(),
                CustomerId = customer.Id,
                AddressText = trimmed,
                DeliveryInstructions = string.IsNullOrWhiteSpace(order.DeliveryInstructions)
                    ? null
                    : order.DeliveryInstructions,
                IsDefault = addresses.Count == 0,
                Latitude = order.DeliveryLatitude,
                Longitude = order.DeliveryLongitude,
                LastUsedAtUtc = order.CreatedAtUtc,
                ConcurrencyStamp = Guid.NewGuid(),
                CreatedAtUtc = UtcNow,
            });
        }
        // At the cap: capture is skipped silently — the order itself is
        // unaffected; staff curate the book via the address endpoints.
    }

    /// <summary>
    /// True when a placement unique violation is the customer upsert
    /// race (D-131): two branches of one tenant taking a first-ever
    /// order for the same phone in the same instant (same-branch
    /// placements are already serialized by the order-number advisory
    /// lock). Identification prefers the PostgreSQL constraint name,
    /// but must NOT depend on it alone (the provider-degradation rule):
    /// the fall-back is "unique violation + no idempotency winner
    /// (checked by the caller) + a customer now exists for this
    /// phone" — on the retry the customer row exists, so the upsert
    /// takes the update path.
    /// </summary>
    internal async Task<bool> IsCustomerUniqueRaceAsync(
        DbUpdateException exception, Guid tenantId, string normalizedPhone, CancellationToken ct)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException pg
                && pg.ConstraintName == CustomerPhoneUniqueIndexName)
                return true;
        return await _db.Customers.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId && x.NormalizedPhone == normalizedPhone, ct);
    }

    // -------------------------------------------------------------------
    // Reads
    // -------------------------------------------------------------------

    public async Task<OrdersPage<CustomerListItemDto>> ListCustomersAsync(
        CustomerListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // MVP-09: branch staff see their branch's customers (the
        // Customers gate accepts a branch-scope members.read leg, like
        // reports); tenant-wide staff see everyone. The narrowing below
        // is authoritative either way.
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null
            || !await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return new OrdersPage<CustomerListItemDto>(Array.Empty<CustomerListItemDto>(), 1, 0, 0);
        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        if (query.BranchId is { } onlyBranch
            && authorized is not null && !authorized.Contains(onlyBranch))
            return new OrdersPage<CustomerListItemDto>(Array.Empty<CustomerListItemDto>(), 1, 0, 0);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var q = _db.Customers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var trimmed = query.Search.Trim();
            // Name matching is case-insensitive on every provider:
            // lower both sides in the query (Contains alone is
            // case-sensitive on Npgsql and on SQLite's instr).
            var nameNeedle = trimmed.ToLower();
            var normalized = OrdersPhone.Normalize(trimmed);
            if (normalized is not null)
            {
                // A full phone in any accepted spelling: match the
                // normalized phone (exact/prefix), or the name.
                q = q.Where(x => x.NormalizedPhone.StartsWith(normalized)
                    || x.DisplayName.ToLower().Contains(nameNeedle));
            }
            else
            {
                // Partial digits staff pasted: match as a phone prefix
                // over the stored normalized form (a leading 0 / 92 is
                // re-based onto +92), or as a name substring.
                var digits = new string(trimmed.Where(char.IsDigit).ToArray());
                string? phonePrefix = digits.Length == 0
                    ? null
                    : digits.StartsWith("92", StringComparison.Ordinal) ? "+" + digits
                    : digits.StartsWith("0", StringComparison.Ordinal) ? "+92" + digits[1..]
                    : digits.StartsWith("3", StringComparison.Ordinal) ? "+92" + digits
                    : null;
                q = q.Where(x => (phonePrefix != null && x.NormalizedPhone.StartsWith(phonePrefix))
                    || x.DisplayName.ToLower().Contains(nameNeedle));
            }
        }
        // Branch narrowing: only customers with an order at an allowed
        // branch (or the one branch asked for).
        if (authorized is not null || query.BranchId is not null)
        {
            var branchIds = query.BranchId is { } bid
                ? new[] { bid }
                : authorized!.ToArray();
            q = q.Where(x => _db.Orders.Any(o => o.CustomerId == x.Id
                && branchIds.Contains(o.BranchId)));
        }
        var totalCount = await q.CountAsync(ct);
        var pageRows = await q
            .OrderByDescending(x => x.LastOrderAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.Id, x.DisplayName, x.NormalizedPhone, x.Notes, x.Preferences })
            .ToListAsync(ct);
        // MVP-09 honest counts: genuine orders only — cancelled, rejected
        // and staff-reviewed-as-fake (cancelled-as-duplicate) orders do
        // not count, and last-order/display name come from genuine ones.
        var stats = await GenuineStatsAsync(pageRows.Select(x => x.Id).ToArray(), ct);
        var rows = pageRows.Select(x =>
        {
            var st = stats.GetValueOrDefault(x.Id);
            return new CustomerListItemDto(x.Id,
                st?.LatestName ?? x.DisplayName, x.NormalizedPhone,
                st?.Count ?? 0, st?.LastAtUtc ?? DateTime.MinValue,
                x.Notes != null || x.Preferences != null);
        }).ToList();
        return new OrdersPage<CustomerListItemDto>(rows, page, pageSize, totalCount);
    }

    public async Task<OrdersResult<CustomerDetailDto>> GetCustomerAsync(
        Guid customerId, CancellationToken ct = default)
    {
        if (await GuardAsync<CustomerDetailDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<CustomerDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (!await CustomerVisibleAsync(customerId, ct))
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        var detail = await LoadCustomerDetailAsync(customerId, ct);
        return detail is null
            ? Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404)
            : OrdersResult<CustomerDetailDto>.Success(detail);
    }

    public async Task<OrdersPage<OrderSummaryDto>> ListCustomerOrdersAsync(
        Guid customerId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null
            || !await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return new OrdersPage<OrderSummaryDto>(Array.Empty<OrderSummaryDto>(), 1, 0, 0);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var customer = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == customerId, ct);
        // List semantics (D-131): a missing/foreign customer answers an
        // empty page, not a failure — the list guard pattern.
        if (customer is null)
            return new OrdersPage<OrderSummaryDto>(Array.Empty<OrderSummaryDto>(), page, pageSize, 0);
        // The defensive second leg keeps any order the migration
        // backfill could not link: unlinked rows whose phone matches
        // the customer's normalized phone are still this customer's
        // history. After backfill + placement linking it matches
        // nothing in practice.
        var q = _db.Orders.AsNoTracking()
            .Where(x => x.CustomerId == customerId
                || (x.CustomerId == null && x.CustomerPhone == customer.NormalizedPhone));
        // MVP-09: branch staff see only their branch's orders here too.
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorizedOrders)
            q = q.Where(x => authorizedOrders.Contains(x.BranchId));
        var totalCount = await q.CountAsync(ct);
        var rows = await q
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OrderSummaryDto(x.Id, x.OrderNumber, x.BranchId, x.Channel, x.OrderType,
                x.OrderStatus, x.PaymentStatus, x.FulfillmentStatus, x.CustomerName,
                x.Total, x.Currency, x.AmountPaid, x.CreatedAtUtc, null))
            .ToListAsync(ct);
        return new OrdersPage<OrderSummaryDto>(await EnrichSummariesAsync(CurrentTenantId.Value, rows, ct), page, pageSize, totalCount);
    }

    // -------------------------------------------------------------------
    // Writes (orders.update, fresh + suspended-tenant guard)
    // -------------------------------------------------------------------

    public async Task<OrdersResult<CustomerDetailDto>> UpdateCustomerAsync(
        Guid customerId, UpdateCustomerRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<CustomerDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (!await TenantOnlyAsync(OrdersPermissionNames.Update, fresh: true, ct)
            || !await HasCustomersReportsAccessAsync(fresh: true, tenantOnly: true, ct))
            return Fail<CustomerDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(customer.TenantId, ct) is { } suspended)
            return suspended;
        if (await FirstValidationErrorAsync(_updateCustomerValidator, request, ct) is { } updateValidation)
            return Fail<CustomerDetailDto>("orders.validation", updateValidation, 400);
        if (request.ExpectedConcurrencyStamp is { } expected && expected != customer.ConcurrencyStamp)
            return Fail<CustomerDetailDto>("orders.concurrency_conflict",
                "The customer was changed by someone else; reload and retry.", 409);
        // Staff-owned fields only: DisplayName is a derived fact,
        // refreshed at placement, and is never staff-edited (D-131).
        customer.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        customer.Preferences = string.IsNullOrWhiteSpace(request.Preferences) ? null : request.Preferences.Trim();
        customer.UpdatedAtUtc = UtcNow;
        customer.ConcurrencyStamp = Guid.NewGuid();
        return await SaveCustomerAsync(customer.Id, ct);
    }

    public async Task<OrdersResult<CustomerDetailDto>> AddCustomerAddressAsync(
        Guid customerId, SaveCustomerAddressRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<CustomerDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (!await TenantOnlyAsync(OrdersPermissionNames.Update, fresh: true, ct)
            || !await HasCustomersReportsAccessAsync(fresh: true, tenantOnly: true, ct))
            return Fail<CustomerDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(customer.TenantId, ct) is { } suspended)
            return suspended;
        if (await FirstValidationErrorAsync(_saveAddressValidator, request, ct) is { } addValidation)
            return Fail<CustomerDetailDto>("orders.validation", addValidation, 400);
        var trimmed = request.AddressText.Trim();
        if (customer.Addresses.Any(x =>
                string.Equals(x.AddressText.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            return Fail<CustomerDetailDto>("orders.validation",
                "This address is already saved for the customer.", 400);
        var address = new CustomerAddress
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            AddressText = trimmed,
            DeliveryInstructions = string.IsNullOrWhiteSpace(request.DeliveryInstructions)
                ? null
                : request.DeliveryInstructions.Trim(),
            IsDefault = request.IsDefault,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            LastUsedAtUtc = UtcNow,
            ConcurrencyStamp = Guid.NewGuid(),
            CreatedAtUtc = UtcNow,
        };
        if (address.IsDefault) ClearOtherDefaults(customer, except: null);
        // DbSet.Add, NOT customer.Addresses.Add: the customer is a
        // TRACKED parent, and a child with a preset (non-default) Guid
        // key discovered through its navigation is graph-attached as
        // Modified — assumed to already exist — not Added (the EF Core
        // disconnected-graph rule). DbSet.Add marks it Added
        // explicitly, exactly as the placement upsert adds its rows.
        _db.CustomerAddresses.Add(address);
        // Staff adds are NOT capped (D-131): the 10-address cap governs
        // automatic placement capture only.
        return await SaveCustomerAsync(customer.Id, ct);
    }

    public async Task<OrdersResult<CustomerDetailDto>> UpdateCustomerAddressAsync(
        Guid customerId, Guid addressId, SaveCustomerAddressRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<CustomerDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (!await TenantOnlyAsync(OrdersPermissionNames.Update, fresh: true, ct)
            || !await HasCustomersReportsAccessAsync(fresh: true, tenantOnly: true, ct))
            return Fail<CustomerDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(customer.TenantId, ct) is { } suspended)
            return suspended;
        var address = customer.Addresses.FirstOrDefault(x => x.Id == addressId);
        if (address is null)
            return Fail<CustomerDetailDto>(NotFoundCode, AddressNotFoundMessage, 404);
        if (await FirstValidationErrorAsync(_saveAddressValidator, request, ct) is { } addressValidation)
            return Fail<CustomerDetailDto>("orders.validation", addressValidation, 400);
        if (request.ExpectedConcurrencyStamp is { } expected && expected != address.ConcurrencyStamp)
            return Fail<CustomerDetailDto>("orders.concurrency_conflict",
                "The address was changed by someone else; reload and retry.", 409);
        var trimmed = request.AddressText.Trim();
        if (customer.Addresses.Any(x => x.Id != addressId
                && string.Equals(x.AddressText.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            return Fail<CustomerDetailDto>("orders.validation",
                "This address is already saved for the customer.", 400);
        address.AddressText = trimmed;
        address.DeliveryInstructions = string.IsNullOrWhiteSpace(request.DeliveryInstructions)
            ? null
            : request.DeliveryInstructions.Trim();
        if (request.IsDefault) ClearOtherDefaults(customer, except: address);
        address.IsDefault = request.IsDefault;
        if (request.Latitude is not null && request.Longitude is not null)
        {
            address.Latitude = request.Latitude;
            address.Longitude = request.Longitude;
        }
        address.UpdatedAtUtc = UtcNow;
        address.ConcurrencyStamp = Guid.NewGuid();
        return await SaveCustomerAsync(customer.Id, ct);
    }

    public async Task<OrdersResult<CustomerDetailDto>> DeleteCustomerAddressAsync(
        Guid customerId, Guid addressId, CancellationToken ct = default)
    {
        if (await GuardAsync<CustomerDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (!await TenantOnlyAsync(OrdersPermissionNames.Update, fresh: true, ct)
            || !await HasCustomersReportsAccessAsync(fresh: true, tenantOnly: true, ct))
            return Fail<CustomerDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        var customer = await LoadCustomerTrackedAsync(customerId, ct);
        if (customer is null)
            return Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<CustomerDetailDto>(customer.TenantId, ct) is { } suspended)
            return suspended;
        var address = customer.Addresses.FirstOrDefault(x => x.Id == addressId);
        if (address is null)
            return Fail<CustomerDetailDto>(NotFoundCode, AddressNotFoundMessage, 404);
        // Hard delete: an address-book entry is not a financial record —
        // orders keep their own address snapshots, so deletion rewrites
        // nothing. Deleting the default promotes NO other address
        // (D-131): the book simply has no default until staff set one.
        customer.Addresses.Remove(address);
        _db.CustomerAddresses.Remove(address);
        return await SaveCustomerAsync(customer.Id, ct);
    }

    // -------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------

    // The former ValidateAddressText helper's checks now live in
    // SaveCustomerAddressRequestValidator (FluentValidation Stage 4),
    // executed by both address operations at the positions the helper ran.

    private void ClearOtherDefaults(Customer customer, CustomerAddress? except)
    {
        foreach (var other in customer.Addresses)
        {
            if (except is not null && other.Id == except.Id) continue;
            if (!other.IsDefault) continue;
            other.IsDefault = false;
            other.UpdatedAtUtc = UtcNow;
            other.ConcurrencyStamp = Guid.NewGuid();
        }
    }

    private async Task<Customer?> LoadCustomerTrackedAsync(Guid customerId, CancellationToken ct)
        => await _db.Customers.Include(x => x.Addresses)
            .FirstOrDefaultAsync(x => x.Id == customerId, ct);

    private async Task<CustomerDetailDto?> LoadCustomerDetailAsync(Guid customerId, CancellationToken ct)
    {
        var customer = await _db.Customers.AsNoTracking().Include(x => x.Addresses)
            .FirstOrDefaultAsync(x => x.Id == customerId, ct);
        if (customer is null) return null;
        var detail = ProjectCustomerDetail(customer);
        // MVP-09 honest counts on the detail too (genuine orders only).
        var stats = await GenuineStatsAsync(new[] { customerId }, ct);
        return stats.TryGetValue(customerId, out var st)
            ? detail with
            {
                DisplayName = st.LatestName ?? detail.DisplayName,
                OrderCount = st.Count,
                FirstOrderAtUtc = st.FirstAtUtc ?? detail.FirstOrderAtUtc,
                LastOrderAtUtc = st.LastAtUtc ?? detail.LastOrderAtUtc,
            }
            : detail with { OrderCount = 0 };
    }

    private static CustomerDetailDto ProjectCustomerDetail(Customer customer) => new(
        customer.Id, customer.DisplayName, customer.NormalizedPhone,
        customer.Notes, customer.Preferences, customer.OrderCount,
        customer.FirstOrderAtUtc, customer.LastOrderAtUtc, customer.ConcurrencyStamp,
        customer.Addresses
            .OrderByDescending(x => x.IsDefault)
            .ThenByDescending(x => x.LastUsedAtUtc)
            .ThenByDescending(x => x.Id)
            .Select(x => new CustomerAddressDto(x.Id, x.AddressText, x.DeliveryInstructions,
                x.IsDefault, x.LastUsedAtUtc, x.ConcurrencyStamp, x.Latitude, x.Longitude))
            .ToArray());

    private async Task<OrdersResult<CustomerDetailDto>> SaveCustomerAsync(Guid customerId, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<CustomerDetailDto>("orders.concurrency_conflict",
                "The customer was changed by someone else; reload and retry.", 409);
        }
        var detail = await LoadCustomerDetailAsync(customerId, ct);
        return detail is null
            ? Fail<CustomerDetailDto>(NotFoundCode, CustomerNotFoundMessage, 404)
            : OrdersResult<CustomerDetailDto>.Success(detail);
    }
}
