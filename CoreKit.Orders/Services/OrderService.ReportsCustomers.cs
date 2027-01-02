using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// Reports &amp; customers prototype (2026-12-31) reads: customer-book
/// search/filter/sort/pagination + chip counts, customer spend, and
/// paged detailed reports. Same gate as ListCustomersAsync / the five
/// detailed reports (orders.view AND billing.view OR
/// tenants.members.read, branch narrowing authoritative server-side).
/// All aggregation is in the database over genuine orders (MVP-09:
/// cancelled/rejected/fake excluded); the only in-memory paging is over
/// the branch/staff dimension rows the existing reports already return
/// whole (bounded by branch/staff count, never by order count).
/// </summary>
public sealed partial class OrderService : IReportsCustomersService
{
    /// <summary>True when the caller holds tenants.members.read in any
    /// scope (owner/manager/branch-manager). The cashier leg of the
    /// Customers/Reports gate passes on billing.view alone and must
    /// see only their own staff-work row.</summary>
    private async Task<bool> HasMembersReadAnyAsync(CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (await _permissions.HasPermissionAsync(OrdersPermissionNames.MembersRead, ct))
            return true;
        if (_branchGuard is null) return false;
        var branches = await _branchGuard.AuthorizedBranchIdsAsync(
            OrdersPermissionNames.MembersRead, ct);
        return branches is null || branches.Count > 0;
    }

    private IQueryable<Order> GenuineOrdersFor(Guid customerId)
    {
        var fakeOrderIds = _db.SuspiciousReviews
            .Where(r => r.Outcome == SuspiciousReviewOutcome.CancelledAsDuplicate)
            .Select(r => r.OrderId);
        return _db.Orders.AsNoTracking().Where(o => o.CustomerId == customerId
            && o.OrderStatus != OrderStatus.Cancelled
            && o.OrderStatus != OrderStatus.Rejected
            && !fakeOrderIds.Contains(o.Id));
    }

    /// <summary>Scoped customer base: gate + branch narrowing + search,
    /// shared by the book list and its chip counts so they can never
    /// disagree. Null = caller may not read the book (empty answers).</summary>
    private async Task<IQueryable<Customer>?> CustomerBookBaseAsync(
        string? search, Guid? branchId, CancellationToken ct)
    {
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null
            || !await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return null;
        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        if (branchId is { } onlyBranch
            && authorized is not null && !authorized.Contains(onlyBranch))
            return _db.Customers.AsNoTracking().Where(x => false);
        var q = _db.Customers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            // Same matching as ListCustomersAsync (name substring, or
            // phone prefix over the normalized form).
            var trimmed = search.Trim();
            var nameNeedle = trimmed.ToLower();
            var normalized = OrdersPhone.Normalize(trimmed);
            if (normalized is not null)
            {
                q = q.Where(x => x.NormalizedPhone.StartsWith(normalized)
                    || x.DisplayName.ToLower().Contains(nameNeedle));
            }
            else
            {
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
        if (authorized is not null || branchId is not null)
        {
            var branchIds = branchId is { } bid ? new[] { bid } : authorized!.ToArray();
            q = q.Where(x => _db.Orders.Any(o => o.CustomerId == x.Id
                && branchIds.Contains(o.BranchId)));
        }
        return q;
    }

    private IQueryable<Customer> ApplyBookFilter(IQueryable<Customer> q, string? filter)
    {
        var now = UtcNow;
        var fakeOrderIds = _db.SuspiciousReviews
            .Where(r => r.Outcome == SuspiciousReviewOutcome.CancelledAsDuplicate)
            .Select(r => r.OrderId);
        // Genuine-order subqueries per customer (database-side).
        return filter switch
        {
            "repeat" => q.Where(x => _db.Orders.Count(o => o.CustomerId == x.Id
                && o.OrderStatus != OrderStatus.Cancelled
                && o.OrderStatus != OrderStatus.Rejected
                && !fakeOrderIds.Contains(o.Id)) >= 2),
            "new" => q.Where(x => _db.Orders.Count(o => o.CustomerId == x.Id
                    && o.OrderStatus != OrderStatus.Cancelled
                    && o.OrderStatus != OrderStatus.Rejected
                    && !fakeOrderIds.Contains(o.Id)) == 1
                && _db.Orders.Where(o => o.CustomerId == x.Id
                        && o.OrderStatus != OrderStatus.Cancelled
                        && o.OrderStatus != OrderStatus.Rejected
                        && !fakeOrderIds.Contains(o.Id))
                    .Max(o => (DateTime?)o.CreatedAtUtc) >= now.AddDays(-30)),
            "notes" => q.Where(x => x.Notes != null || x.Preferences != null),
            "away" => q.Where(x => _db.Orders.Where(o => o.CustomerId == x.Id
                        && o.OrderStatus != OrderStatus.Cancelled
                        && o.OrderStatus != OrderStatus.Rejected
                        && !fakeOrderIds.Contains(o.Id))
                    .Max(o => (DateTime?)o.CreatedAtUtc) < now.AddDays(-90)),
            _ => q,
        };
    }

    public async Task<OrdersPage<CustomerBookItemDto>> ListCustomerBookAsync(
        string? search, string? filter, string? sort,
        int page, int pageSize, Guid? branchId, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var baseQ = await CustomerBookBaseAsync(search, branchId, ct);
        if (baseQ is null)
            return new OrdersPage<CustomerBookItemDto>(Array.Empty<CustomerBookItemDto>(), 1, pageSize, 0);
        var q = ApplyBookFilter(baseQ, filter);
        var totalCount = await q.CountAsync(ct);
        var fakeOrderIds = _db.SuspiciousReviews
            .Where(r => r.Outcome == SuspiciousReviewOutcome.CancelledAsDuplicate)
            .Select(r => r.OrderId);
        IQueryable<Customer> ordered = sort switch
        {
            "name" => q.OrderBy(x => x.DisplayName).ThenBy(x => x.Id),
            "most" => q.OrderByDescending(x => _db.Orders.Count(o => o.CustomerId == x.Id
                    && o.OrderStatus != OrderStatus.Cancelled
                    && o.OrderStatus != OrderStatus.Rejected
                    && !fakeOrderIds.Contains(o.Id)))
                .ThenByDescending(x => x.LastOrderAtUtc).ThenByDescending(x => x.Id),
            _ => q.OrderByDescending(x => x.LastOrderAtUtc).ThenByDescending(x => x.Id),
        };
        var pageRows = await ordered.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.Id, x.DisplayName, x.NormalizedPhone, x.Notes, x.Preferences })
            .ToListAsync(ct);
        var ids = pageRows.Select(x => x.Id).ToArray();
        var stats = await GenuineStatsAsync(ids, ct);
        var spend = await CustomerSpendMapAsync(ids, ct);
        var rows = pageRows.Select(x =>
        {
            var st = stats.GetValueOrDefault(x.Id);
            var sp = spend.GetValueOrDefault(x.Id);
            return new CustomerBookItemDto(x.Id,
                st?.LatestName ?? x.DisplayName, x.NormalizedPhone,
                st?.Count ?? 0, st?.LastAtUtc ?? DateTime.MinValue,
                x.Notes != null || x.Preferences != null,
                sp?.LastBranchName, sp?.TotalSpent ?? 0m);
        }).ToList();
        return new OrdersPage<CustomerBookItemDto>(rows, page, pageSize, totalCount);
    }

    public async Task<CustomerBookSummaryDto> GetCustomerBookSummaryAsync(
        Guid? branchId, CancellationToken ct = default)
    {
        var baseQ = await CustomerBookBaseAsync(null, branchId, ct);
        if (baseQ is null) return new CustomerBookSummaryDto(0, 0, 0, 0, 0);
        return new CustomerBookSummaryDto(
            await baseQ.CountAsync(ct),
            await ApplyBookFilter(baseQ, "repeat").CountAsync(ct),
            await ApplyBookFilter(baseQ, "new").CountAsync(ct),
            await ApplyBookFilter(baseQ, "notes").CountAsync(ct),
            await ApplyBookFilter(baseQ, "away").CountAsync(ct));
    }

    /// <summary>Spend (finished genuine orders) + latest genuine branch
    /// name per customer, grouped in the database for the page's ids.</summary>
    private async Task<Dictionary<Guid, CustomerSpendDto>> CustomerSpendMapAsync(
        Guid[] customerIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, CustomerSpendDto>();
        if (customerIds.Length == 0) return result;
        var fakeOrderIds = _db.SuspiciousReviews
            .Where(r => r.Outcome == SuspiciousReviewOutcome.CancelledAsDuplicate)
            .Select(r => r.OrderId);
        var spent = await _db.Orders.AsNoTracking()
            .Where(o => o.CustomerId != null && customerIds.Contains(o.CustomerId.Value)
                && o.OrderStatus == OrderStatus.Completed
                && !fakeOrderIds.Contains(o.Id))
            .GroupBy(o => o.CustomerId!.Value)
            .Select(g => new { CustomerId = g.Key, Total = g.Sum(o => o.Total) })
            .ToListAsync(ct);
        var branchNames = CurrentTenantId is { } tenantId
            ? (await _branches.ListBranchesAsync(tenantId, ct))
                .ToDictionary(b => b.BranchId, b => b.Name)
            : new Dictionary<Guid, string>();
        foreach (var id in customerIds)
        {
            var lastBranchId = await GenuineOrdersFor(id)
                .OrderByDescending(o => o.CreatedAtUtc).ThenByDescending(o => o.Id)
                .Select(o => (Guid?)o.BranchId).FirstOrDefaultAsync(ct);
            result[id] = new CustomerSpendDto(
                spent.FirstOrDefault(s => s.CustomerId == id)?.Total ?? 0m,
                lastBranchId is { } bid && branchNames.TryGetValue(bid, out var name)
                    ? name : null);
        }
        return result;
    }

    public async Task<OrdersResult<CustomerSpendDto>> GetCustomerSpendAsync(
        Guid customerId, CancellationToken ct = default)
    {
        if (await GuardAsync<CustomerSpendDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<CustomerSpendDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (!await CustomerVisibleAsync(customerId, ct))
            return Fail<CustomerSpendDto>(NotFoundCode, CustomerNotFoundMessage, 404);
        var map = await CustomerSpendMapAsync(new[] { customerId }, ct);
        return OrdersResult<CustomerSpendDto>.Success(
            map.GetValueOrDefault(customerId) ?? new CustomerSpendDto(0m, null));
    }

    public async Task<OrdersResult<OrdersPage<TopProductDto>>> GetTopProductsPageAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId,
        string? search, string? sort, int page, int pageSize,
        CancellationToken ct = default)
    {
        if (await GuardAsync<OrdersPage<TopProductDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<OrdersPage<TopProductDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<OrdersPage<TopProductDto>>(fromUtc, toUtc) is { } range)
            return range;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);
        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        var items = _db.OrderItems.AsNoTracking()
            .Where(i => _db.Orders.Any(o => o.Id == i.OrderId
                && o.CreatedAtUtc >= fromUtc && o.CreatedAtUtc <= toUtc
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))
                && o.OrderStatus == OrderStatus.Completed));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim().ToLower();
            items = items.Where(i => i.ProductName.ToLower().Contains(needle)
                || (i.VariantName != null && i.VariantName.ToLower().Contains(needle)));
        }
        var grouped = items.GroupBy(i => new { i.MenuItemId, i.ProductName, i.VariantName });
        var totalCount = await grouped.Select(g => g.Key.MenuItemId).CountAsync(ct);
        var ordered = sort == "money"
            ? grouped.OrderByDescending(g => g.Sum(i => i.LineTotal))
                .ThenByDescending(g => g.Sum(i => i.Quantity))
                .ThenBy(g => g.Key.ProductName)
            : grouped.OrderByDescending(g => g.Sum(i => i.Quantity))
                .ThenByDescending(g => g.Sum(i => i.LineTotal))
                .ThenBy(g => g.Key.ProductName);
        var rows = await ordered.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(g => new TopProductDto(g.Key.MenuItemId, g.Key.ProductName, g.Key.VariantName,
                g.Sum(i => i.Quantity), g.Sum(i => i.LineTotal),
                g.Select(i => i.OrderId).Distinct().Count()))
            .ToListAsync(ct);
        return OrdersResult<OrdersPage<TopProductDto>>.Success(
            new OrdersPage<TopProductDto>(rows, page, pageSize, totalCount));
    }

    public async Task<OrdersResult<OrdersPage<BranchSalesDto>>> GetBranchComparisonPageAsync(
        DateTime fromUtc, DateTime toUtc, string? search,
        int page, int pageSize, CancellationToken ct = default)
    {
        var all = await GetBranchComparisonAsync(fromUtc, toUtc, ct);
        if (!all.IsSuccess)
            return Fail<OrdersPage<BranchSalesDto>>(
                all.Failure!.Code, all.Failure.Message, all.Failure.HttpStatus);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);
        var rows = (all.Value ?? Array.Empty<BranchSalesDto>()).AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim();
            rows = rows.Where(r => (r.BranchName ?? string.Empty)
                .Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        var list = rows.ToList();
        return OrdersResult<OrdersPage<BranchSalesDto>>.Success(
            new OrdersPage<BranchSalesDto>(
                list.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                page, pageSize, list.Count));
    }

    public async Task<OrdersResult<OrdersPage<StaffActivityDto>>> GetStaffActivityPageAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId,
        int page, int pageSize, CancellationToken ct = default)
    {
        var all = await GetStaffActivityAsync(fromUtc, toUtc, branchId, ct);
        if (!all.IsSuccess)
            return Fail<OrdersPage<StaffActivityDto>>(
                all.Failure!.Code, all.Failure.Message, all.Failure.HttpStatus);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);
        var list = (all.Value ?? Array.Empty<StaffActivityDto>())
            .OrderByDescending(r => r.OrdersCreated)
            .ThenByDescending(r => r.OrdersCompleted)
            .ThenBy(r => r.DisplayName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return OrdersResult<OrdersPage<StaffActivityDto>>.Success(
            new OrdersPage<StaffActivityDto>(
                list.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                page, pageSize, list.Count));
    }
}
