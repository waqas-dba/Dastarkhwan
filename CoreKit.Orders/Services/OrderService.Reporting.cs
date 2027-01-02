using CoreKit.Delivery.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

public sealed partial class OrderService
{
    // Reporting (A-04, D-130 — PRD §12): five grouped read operations
    // beside the existing range summary, which is NOT touched — every
    // measure below reuses the summary's definitions exactly
    // (Completed-only sales; collected = AmountPaid − AmountRefunded
    // over LIVE orders; dead orders count in totals only), so every
    // report reconciles with GetOrderSummaryAsync over the same range.
    //
    // Aggregation discipline (D-115, N-22): ALL math is GroupBy /
    // SumAsync / CountAsync IN THE DATABASE. The only in-memory steps
    // are the payment-method zero-fill (two enum members) and the
    // staff-activity merge (bounded by the tenant's staff count) —
    // neither aggregates an order range.
    //
    // Authorization: orders.view AND (billing.view OR
    // tenants.members.read) at the endpoint filters AND re-checked
    // in-layer (GuardAsync + HasCustomersReportsAccessAsync, fresh:
    // false — the summary's own pattern). Waiter/kitchen hold
    // orders.view alone and are denied sales reports.
    // Branch scoping is the tenant query filter plus the optional
    // branchId argument, identical to the summary (no branch-scoped
    // role assignment exists yet — that is A-07's seam, not invented
    // here).
    //
    // Tenancy on the child legs: ORD_OrderPayments / ORD_OrderItems /
    // ORD_OrderStatusHistory carry no tenant query filter of their own
    // (classification (b) child via parent), so those legs scope through
    // a correlated parent-order predicate — the parent leg carries the
    // tenant filter, the range and the branch filter in one place.

    /// <summary>The report range cap (D-130): grouped reports are the
    /// first unbounded-by-paging reads in the module, so the range is
    /// bounded — inverted, or spanning more than 366 days, answers
    /// orders.validation on every report operation and, since B7, on the
    /// range summary too (the recorded asymmetry is closed).</summary>
    private const int MaxReportRangeDays = 366;

    private OrdersResult<T>? GuardReportRange<T>(DateTime fromUtc, DateTime toUtc)
        => toUtc < fromUtc || toUtc - fromUtc > TimeSpan.FromDays(MaxReportRangeDays)
            ? Fail<T>("orders.validation",
                "The report range is invalid: the end must not precede the start, and the span must not exceed 366 days.", 400)
            : null;

    /// <summary>The range-scoped order set every order-based report leg
    /// starts from (the tenant query filter applies on top).</summary>
    private async Task<IQueryable<Order>> ReportOrdersAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId, CancellationToken ct)
    {
        var q = _db.Orders.AsNoTracking()
            .Where(x => x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc <= toUtc);
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        // D-153: branch-only holders report on their branches only.
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        return q;
    }

    /// <summary>The summary's currency rule: the first order's currency
    /// in range, else "PKR".</summary>
    private async Task<string> ReportCurrencyAsync(IQueryable<Order> orders, CancellationToken ct)
        => await orders.Select(x => x.Currency).FirstOrDefaultAsync(ct) ?? "PKR";

    /// <summary>The reporting timezone's UTC offset in hours at the range
    /// midpoint (D-146C). An unknown configured zone falls back to
    /// Asia/Karachi rather than failing every report read — the default
    /// market zone is the safe answer, and the misconfiguration stays
    /// visible as PKT bucketing instead of an outage.</summary>
    private double ReportingOffsetHours(DateTime fromUtc, DateTime toUtc)
    {
        var midpoint = new DateTimeOffset(fromUtc.AddTicks((toUtc - fromUtc).Ticks / 2), TimeSpan.Zero);
        return ReportingTimeZone().Zone?.GetUtcOffset(midpoint).TotalHours
            ?? 5d; // Asia/Karachi is UTC+5 with no DST.
    }

    /// <summary>The reporting timezone and the id that actually
    /// resolved (the configured id, else Asia/Karachi — the
    /// ReportingOffsetHours fallback, shared so day boundaries, hour
    /// buckets and the echoed TimeZoneId can never disagree). Zone is
    /// null only when even Asia/Karachi is unknown to the host; callers
    /// then use the fixed UTC+5 offset.</summary>
    private (TimeZoneInfo? Zone, string Id) ReportingTimeZone()
    {
        foreach (var id in new[] { _options.ReportingTimeZoneId, "Asia/Karachi" })
        {
            try { return (TimeZoneInfo.FindSystemTimeZoneById(id), id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return (null, "Asia/Karachi");
    }

    /// <summary>Hourly income for one shop-local day (Today dashboard):
    /// the summary's measures in 24 zero-filled hour buckets. Basic
    /// reporting beside GetOrderSummaryAsync — same permission gate,
    /// same branch narrowing (optional branchId, branch-only holders
    /// confined to their branches by ReportOrdersAsync), and
    /// deliberately NOT behind reports.advanced, exactly like the
    /// summary. Date defaults to today in the reporting timezone; the
    /// day is [local midnight, next local midnight) so an order placed
    /// exactly at midnight belongs to the new day's hour 0, never both
    /// days.</summary>
    public async Task<OrdersResult<HourlyIncomeDto>> GetHourlyIncomeAsync(
        DateOnly? date = null, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<HourlyIncomeDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<HourlyIncomeDto>(ForbiddenCode, ForbiddenMessage, 403);
        var (zone, zoneId) = ReportingTimeZone();
        var day = date ?? DateOnly.FromDateTime(zone is null
            ? UtcNow.AddHours(5)
            : TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone));
        DateTime LocalMidnightUtc(DateOnly localDay)
        {
            var local = DateTime.SpecifyKind(localDay.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
            if (zone is null) return DateTime.SpecifyKind(local.AddHours(-5), DateTimeKind.Utc);
            try { return TimeZoneInfo.ConvertTimeToUtc(local, zone); }
            // A zone whose DST step swallows midnight: fall back to the
            // offset in force at local noon rather than failing the read.
            catch (ArgumentException)
            {
                var offset = zone.GetUtcOffset(local.AddHours(12));
                return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
            }
        }
        var fromUtc = LocalMidnightUtc(day);
        var toUtcExclusive = LocalMidnightUtc(day.AddDays(1));
        // ReportOrdersAsync's range is inclusive at both ends (the
        // summary/reports contract); shave one tick so the next day's
        // midnight order is not double-counted in hour 23.
        var q = await ReportOrdersAsync(fromUtc, toUtcExclusive.AddTicks(-1), branchId, ct);
        var currency = await ReportCurrencyAsync(q, ct);
        // Bucketed by shop-local hour, the daily series' offset-shift
        // discipline (exact for Asia/Karachi; off by at most the DST
        // step for orders near a transition in zones that have one).
        var offsetHours = ReportingOffsetHours(fromUtc, toUtcExclusive);
        var groups = await q.GroupBy(x => x.CreatedAtUtc.AddHours(offsetHours).Hour)
            .Select(g => new
            {
                Hour = g.Key,
                TotalOrders = g.Count(),
                CompletedOrders = g.Count(x => x.OrderStatus == OrderStatus.Completed),
                SalesTotal = g.Where(x => x.OrderStatus == OrderStatus.Completed)
                    .Sum(x => (decimal?)x.Total),
                CollectedAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.AmountPaid - x.AmountRefunded)),
                OutstandingAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.Total - (x.AmountPaid - x.AmountRefunded))),
            })
            .ToListAsync(ct);
        var byHour = groups.ToDictionary(g => g.Hour);
        // Always 24 buckets, zero-filled: the Today chart's axis. The
        // day totals are the buckets' sums (24 rows — not range
        // aggregation), so the chart and the headline always reconcile.
        var hours = Enumerable.Range(0, 24).Select(hour =>
            byHour.TryGetValue(hour, out var g)
                ? new HourlyIncomeBucketDto(hour, g.TotalOrders, g.CompletedOrders,
                    g.SalesTotal ?? 0m, g.CollectedAmount ?? 0m, g.OutstandingAmount ?? 0m)
                : new HourlyIncomeBucketDto(hour, 0, 0, 0m, 0m, 0m)).ToArray();
        return OrdersResult<HourlyIncomeDto>.Success(new HourlyIncomeDto(
            day, branchId, zoneId, currency,
            hours.Sum(h => h.TotalOrders), hours.Sum(h => h.CompletedOrders),
            hours.Sum(h => h.SalesTotal), hours.Sum(h => h.CollectedAmount),
            hours.Sum(h => h.OutstandingAmount), hours));
    }

    public async Task<OrdersResult<IReadOnlyList<DailySalesDto>>> GetDailySalesAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<IReadOnlyList<DailySalesDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<IReadOnlyList<DailySalesDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<IReadOnlyList<DailySalesDto>>(fromUtc, toUtc) is { } range)
            return range;
        var q = await ReportOrdersAsync(fromUtc, toUtc, branchId, ct);
        var currency = await ReportCurrencyAsync(q, ct);
        // Bucketed by SHOP-LOCAL date (D-146C, superseding D-130's UTC
        // buckets): CreatedAtUtc shifted by the reporting timezone's UTC
        // offset, so the series counts the trading day the shop lived.
        // The offset is taken at the range midpoint — exact for zones
        // without DST (Asia/Karachi, the default) and off by at most the
        // DST step for orders near a transition in zones that have one.
        // Ranges stay caller-supplied UTC instants; only the bucketing
        // changed, so the series still reconciles with the summary.
        var offsetHours = ReportingOffsetHours(fromUtc, toUtc);
        var groups = await q.GroupBy(x => x.CreatedAtUtc.AddHours(offsetHours).Date)
            .Select(g => new
            {
                Date = g.Key,
                TotalOrders = g.Count(),
                CompletedOrders = g.Count(x => x.OrderStatus == OrderStatus.Completed),
                SalesTotal = g.Where(x => x.OrderStatus == OrderStatus.Completed)
                    .Sum(x => (decimal?)x.Total),
                CollectedAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.AmountPaid - x.AmountRefunded)),
                OutstandingAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.Total - (x.AmountPaid - x.AmountRefunded))),
            })
            .OrderBy(g => g.Date)
            .ToListAsync(ct);
        // Sparse by design (D-130): days without orders are absent; the
        // client zero-fills for charting.
        var rows = groups.Select(g => new DailySalesDto(
            DateOnly.FromDateTime(g.Date), g.TotalOrders, g.CompletedOrders,
            g.SalesTotal ?? 0m, g.CollectedAmount ?? 0m, g.OutstandingAmount ?? 0m,
            currency)).ToArray();
        return OrdersResult<IReadOnlyList<DailySalesDto>>.Success(rows);
    }

    public async Task<OrdersResult<IReadOnlyList<BranchSalesDto>>> GetBranchComparisonAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        if (await GuardAsync<IReadOnlyList<BranchSalesDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<IReadOnlyList<BranchSalesDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<IReadOnlyList<BranchSalesDto>>(fromUtc, toUtc) is { } range)
            return range;
        var q = await ReportOrdersAsync(fromUtc, toUtc, branchId: null, ct);
        var currency = await ReportCurrencyAsync(q, ct);
        var groups = await q.GroupBy(x => x.BranchId)
            .Select(g => new
            {
                BranchId = g.Key,
                TotalOrders = g.Count(),
                SalesTotal = g.Where(x => x.OrderStatus == OrderStatus.Completed)
                    .Sum(x => (decimal?)x.Total),
                CollectedAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.AmountPaid - x.AmountRefunded)),
                OutstandingAmount = g.Where(x => x.OrderStatus != OrderStatus.Cancelled && x.OrderStatus != OrderStatus.Rejected)
                    .Sum(x => (decimal?)(x.Total - (x.AmountPaid - x.AmountRefunded))),
            })
            .ToListAsync(ct);
        var statusCounts = await q.GroupBy(x => new { x.BranchId, x.OrderStatus })
            .Select(g => new { g.Key.BranchId, g.Key.OrderStatus, Count = g.Count() })
            .ToListAsync(ct);
        var countsByBranch = statusCounts
            .GroupBy(x => x.BranchId)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<OrderStatus, int>)g.ToDictionary(x => x.OrderStatus, x => x.Count));
        // D-146C: branch names composed server-side through Store's
        // resolver contract (one list read for the tenant), so clients no
        // longer join names from a second list they may not even be
        // permitted to read.
        var branchNames = CurrentTenantId is { } tenantId
            ? (await _branches.ListBranchesAsync(tenantId, ct)).ToDictionary(b => b.BranchId, b => b.Name)
            : new Dictionary<Guid, string>();
        // MVP-14: zero-order branches are included (an idle branch is a
        // fact, not an absence) and rows are in branch-name order.
        // Branch-scoped callers only get their own branches zero-filled.
        var authorizedBranches = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        var byBranch = groups.ToDictionary(g => g.BranchId);
        var allBranchIds = new HashSet<Guid>(byBranch.Keys);
        foreach (var id in branchNames.Keys)
            if (authorizedBranches is null || authorizedBranches.Contains(id))
                allBranchIds.Add(id);
        var rows = allBranchIds
            .Select(id =>
            {
                byBranch.TryGetValue(id, out var g);
                return new BranchSalesDto(id, g?.TotalOrders ?? 0,
                    countsByBranch.TryGetValue(id, out var counts)
                        ? counts
                        : new Dictionary<OrderStatus, int>(),
                    g?.SalesTotal ?? 0m, g?.CollectedAmount ?? 0m, g?.OutstandingAmount ?? 0m,
                    currency,
                    branchNames.TryGetValue(id, out var branchName) ? branchName : null);
            })
            .OrderBy(r => r.BranchName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.BranchId)
            .ToArray();
        return OrdersResult<IReadOnlyList<BranchSalesDto>>.Success(rows);
    }

    public async Task<OrdersResult<IReadOnlyList<PaymentMethodTotalDto>>> GetPaymentMethodTotalsAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<IReadOnlyList<PaymentMethodTotalDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<IReadOnlyList<PaymentMethodTotalDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<IReadOnlyList<PaymentMethodTotalDto>>(fromUtc, toUtc) is { } range)
            return range;
        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        var currency = await ReportCurrencyAsync(await ReportOrdersAsync(fromUtc, toUtc, branchId, ct), ct);
        // Bucketed by the day the money MOVED (the payment row's own
        // CreatedAtUtc — D-130), unlike the order-date-based summary:
        // this is the day-end cash-reconciliation question. The branch
        // leg rides the parent order (child-via-parent correlation).
        var groups = await _db.OrderPayments.AsNoTracking()
            .Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc)
            .Where(p => _db.Orders.Any(o => o.Id == p.OrderId
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))))
            .GroupBy(p => p.Method)
            .Select(g => new
            {
                Method = g.Key,
                CollectedAmount = g.Where(p => p.Status == PaymentStatus.Paid)
                    .Sum(p => (decimal?)p.Amount),
                RefundedAmount = g.Where(p => p.Status == PaymentStatus.Refunded)
                    .Sum(p => (decimal?)p.Amount),
            })
            .ToListAsync(ct);
        // MVP-14 held leg: net money sitting on cancelled/rejected orders.
        var heldGroups = await _db.OrderPayments.AsNoTracking()
            .Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc)
            .Where(p => _db.Orders.Any(o => o.Id == p.OrderId
                && (o.OrderStatus == OrderStatus.Cancelled || o.OrderStatus == OrderStatus.Rejected)
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))))
            .GroupBy(p => p.Method)
            .Select(g => new
            {
                Method = g.Key,
                Held = g.Where(p => p.Status == PaymentStatus.Paid).Sum(p => (decimal?)p.Amount)
                    - g.Where(p => p.Status == PaymentStatus.Refunded).Sum(p => (decimal?)p.Amount),
            })
            .ToListAsync(ct);
        // Both enum members are always present (zero-filled): two rows
        // maximum — filling them is not range aggregation.
        var rows = Enum.GetValues<OrderPaymentMethod>().Select(method =>
        {
            var group = groups.FirstOrDefault(g => g.Method == method);
            var collected = group?.CollectedAmount ?? 0m;
            var refunded = group?.RefundedAmount ?? 0m;
            var held = heldGroups.FirstOrDefault(g => g.Method == method)?.Held ?? 0m;
            return new PaymentMethodTotalDto(method, collected, refunded, collected - refunded, currency, held);
        }).ToArray();
        return OrdersResult<IReadOnlyList<PaymentMethodTotalDto>>.Success(rows);
    }

    public async Task<OrdersResult<IReadOnlyList<TopProductDto>>> GetTopProductsAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId = null, int limit = 10, CancellationToken ct = default)
    {
        if (await GuardAsync<IReadOnlyList<TopProductDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<IReadOnlyList<TopProductDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<IReadOnlyList<TopProductDto>>(fromUtc, toUtc) is { } range)
            return range;
        var take = Math.Clamp(limit, 1, 50);
        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        // MVP-14: SOLD means Completed — pending/confirmed items are not
        // sales yet, so best-sellers count finished orders only (the
        // summary's SalesTotal set), read
        // from the item SNAPSHOTS through the parent-order correlation.
        // Grouping carries the snapshot name beside the id: one
        // MenuItemId carries one snapshot name per order, so a
        // mid-range rename reads as two rows — the snapshot is the
        // truth of what was sold under that name (D-130).
        var rows = await _db.OrderItems.AsNoTracking()
            .Where(i => _db.Orders.Any(o => o.Id == i.OrderId
                && o.CreatedAtUtc >= fromUtc && o.CreatedAtUtc <= toUtc
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))
                && o.OrderStatus == OrderStatus.Completed))
            .GroupBy(i => new { i.MenuItemId, i.ProductName, i.VariantName })
            .OrderByDescending(g => g.Sum(i => i.Quantity))
            .ThenByDescending(g => g.Sum(i => i.LineTotal))
            .ThenBy(g => g.Key.ProductName)
            .Take(take)
            .Select(g => new TopProductDto(g.Key.MenuItemId, g.Key.ProductName, g.Key.VariantName,
                g.Sum(i => i.Quantity), g.Sum(i => i.LineTotal),
                g.Select(i => i.OrderId).Distinct().Count()))
            .ToListAsync(ct);
        return OrdersResult<IReadOnlyList<TopProductDto>>.Success(rows);
    }

    public async Task<OrdersResult<IReadOnlyList<StaffActivityDto>>> GetStaffActivityAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<IReadOnlyList<StaffActivityDto>>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<IReadOnlyList<StaffActivityDto>>(ForbiddenCode, ForbiddenMessage, 403);
        if (GuardReportRange<IReadOnlyList<StaffActivityDto>>(fromUtc, toUtc) is { } range)
            return range;
        var byUser = new Dictionary<Guid, StaffActivityAccumulator>();
        StaffActivityAccumulator For(Guid userId)
            => byUser.TryGetValue(userId, out var acc) ? acc : byUser[userId] = new StaffActivityAccumulator();

        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        var orders = await ReportOrdersAsync(fromUtc, toUtc, branchId, ct);

        // Created: orders grouped by their creator (public/session
        // placements carry no staff creator and are excluded by the
        // null filter).
        var created = await orders
            .Where(x => x.CreatedByUserId != null)
            .GroupBy(x => x.CreatedByUserId!.Value)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        foreach (var row in created) For(row.UserId).OrdersCreated = row.Count;

        // Completed: the B-05 history stream's STATUS rows into
        // Completed, by their actor (fulfillment rows carry the order's
        // unchanged status as ToStatus, so the Kind leg is what keeps
        // this a lifecycle count). The branch leg rides the parent
        // order, like every child leg here.
        var completed = await _db.OrderStatusHistory.AsNoTracking()
            .Where(h => h.Kind == OrderHistoryKind.Status
                && h.ActorKind == OrderActorKind.Staff
                && h.ActorUserId != null
                && h.ToStatus == OrderStatus.Completed
                && h.CreatedAtUtc >= fromUtc && h.CreatedAtUtc <= toUtc)
            .Where(h => _db.Orders.Any(o => o.Id == h.OrderId
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))))
            .GroupBy(h => h.ActorUserId!.Value)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        foreach (var row in completed) For(row.UserId).OrdersCompleted = row.Count;

        // Money: payment rows grouped by their recorder, split by
        // status, bucketed by the day the money moved (the
        // payment-method leg's rule). PaymentsRecorded counts Paid rows
        // (collections); refund rows surface in RefundsRecordedAmount.
        var money = await _db.OrderPayments.AsNoTracking()
            .Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc
                && p.RecordedByUserId != null)
            .Where(p => _db.Orders.Any(o => o.Id == p.OrderId
                && (branchId == null || o.BranchId == branchId)
                && (authorized == null || authorized.Contains(o.BranchId))))
            .GroupBy(p => p.RecordedByUserId!.Value)
            .Select(g => new
            {
                UserId = g.Key,
                Recorded = g.Count(p => p.Status == PaymentStatus.Paid),
                CollectedAmount = g.Where(p => p.Status == PaymentStatus.Paid)
                    .Sum(p => (decimal?)p.Amount),
                RefundedAmount = g.Where(p => p.Status == PaymentStatus.Refunded)
                    .Sum(p => (decimal?)p.Amount),
            })
            .ToListAsync(ct);
        foreach (var row in money)
        {
            var acc = For(row.UserId);
            acc.PaymentsRecorded = row.Recorded;
            acc.PaymentsCollectedAmount = row.CollectedAmount ?? 0m;
            acc.RefundsRecordedAmount = row.RefundedAmount ?? 0m;
        }

        // Deliveries: the CURRENT rider assignment on orders placed in
        // range (a snapshot of who holds deliveries now — D-130),
        // grouped by the rider, not the assigner.
        // Rider assignment is Delivery-owned: compose from jobs for the
        // delivery orders placed in range.
        if (_delivery is not null && CurrentTenantId is { } reportTenant)
        {
            var deliveryOrderIds = await orders
                .Where(x => x.OrderType == OrderType.Delivery)
                .Select(x => x.Id).ToListAsync(ct);
            var jobs = await _delivery.GetJobsAsync(reportTenant, deliveryOrderIds, ct);
            foreach (var group in jobs.Values
                         .Where(j => j.AssignedRiderUserId != null)
                         .GroupBy(j => j.AssignedRiderUserId!.Value))
                For(group.Key).DeliveriesAssigned = group.Count();
        }

        // Sessions: table sessions opened in range, grouped by their
        // waiter (sessions carry their own BranchId).
        var sessions = _db.TableSessions.AsNoTracking()
            .Where(x => x.OpenedAtUtc >= fromUtc && x.OpenedAtUtc <= toUtc
                && x.WaiterUserId != null);
        if (branchId is { } sessionBranch) sessions = sessions.Where(x => x.BranchId == sessionBranch);
        if (authorized is not null) sessions = sessions.Where(x => authorized.Contains(x.BranchId));
        var served = await sessions
            .GroupBy(x => x.WaiterUserId!.Value)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        foreach (var row in served) For(row.UserId).SessionsServed = row.Count;

        // B7: display names in ONE batch lookup through Identity's
        // contract (never its tables). A reader failure degrades to null
        // names — the counts are the report; the name is enrichment.
        IReadOnlyDictionary<Guid, UserContact> contacts =
            new Dictionary<Guid, UserContact>();
        if (_contacts is not null && byUser.Count > 0)
        {
            try { contacts = await _contacts.GetContactsAsync(byUser.Keys.ToArray(), ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* names degrade to null */ }
        }

        // The merge is over at most the tenant's staff count of rows —
        // not range aggregation (D-130).
        var rows = byUser
            .OrderBy(kv => kv.Key)
            .Select(kv => new StaffActivityDto(kv.Key,
                kv.Value.OrdersCreated, kv.Value.OrdersCompleted,
                kv.Value.PaymentsRecorded, kv.Value.PaymentsCollectedAmount,
                kv.Value.RefundsRecordedAmount, kv.Value.DeliveriesAssigned,
                kv.Value.SessionsServed,
                contacts.TryGetValue(kv.Key, out var contact) ? contact.DisplayName : null))
            .ToArray();
        // Reports & customers prototype (2026-12-31): the cashier leg of
        // the gate (billing.view without tenants.members.read) sees only
        // their own work — never colleagues' money. Owner/managers hold
        // members.read and keep the whole team.
        if (!IsSystemCall && ActorId is { } actorId
            && !await HasMembersReadAnyAsync(ct))
            rows = rows.Where(r => r.UserId == actorId).ToArray();
        return OrdersResult<IReadOnlyList<StaffActivityDto>>.Success(rows);
    }

    /// <summary>Mutable per-user accumulator for the staff-activity
    /// merge: each grouped leg fills its own fields, so a user who
    /// appears in only one leg still surfaces with the rest zero.</summary>
    private sealed class StaffActivityAccumulator
    {
        public int OrdersCreated;
        public int OrdersCompleted;
        public int PaymentsRecorded;
        public decimal PaymentsCollectedAmount;
        public decimal RefundsRecordedAmount;
        public int DeliveriesAssigned;
        public int SessionsServed;
    }

    /// <summary>Today live summary (2027-01-02): see
    /// TodayLiveSummaryDto for the exact definitions. Same money
    /// gate as hourly income; a supplied branchId must be one the
    /// caller is assigned to (403 otherwise — never silently
    /// narrowed), omitted means every assigned branch. All money
    /// legs aggregate in the database; the only in-memory step is
    /// the waiting-age mean over waiting timestamps and the
    /// delivery-job fold over live delivery orders in scope.</summary>
    public async Task<OrdersResult<TodayLiveSummaryDto>> GetTodayLiveSummaryAsync(
        Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<TodayLiveSummaryDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<TodayLiveSummaryDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (CurrentTenantId is not { } tenantId)
            return Fail<TodayLiveSummaryDto>("tenant.required", "A resolved tenant is required.", 400);

        var authorized = await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct);
        if (branchId is { } supplied)
        {
            if (authorized is not null && !authorized.Contains(supplied))
                return Fail<TodayLiveSummaryDto>(ForbiddenCode, ForbiddenMessage, 403);
            if (await _branches.GetBranchAsync(tenantId, supplied, ct) is null)
                return Fail<TodayLiveSummaryDto>(NotFoundCode, "The branch was not found.", 404);
        }

        var (zone, zoneId) = ReportingTimeZone();
        var now = UtcNow;
        var today = DateOnly.FromDateTime(zone is null
            ? now.AddHours(5)
            : TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        DateTime LocalMidnightUtc(DateOnly localDay)
        {
            var local = DateTime.SpecifyKind(localDay.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
            if (zone is null) return DateTime.SpecifyKind(local.AddHours(-5), DateTimeKind.Utc);
            try { return TimeZoneInfo.ConvertTimeToUtc(local, zone); }
            catch (ArgumentException)
            {
                var offset = zone.GetUtcOffset(local.AddHours(12));
                return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
            }
        }
        var fromUtc = LocalMidnightUtc(today);
        var toUtc = LocalMidnightUtc(today.AddDays(1));

        IQueryable<Order> Scope(IQueryable<Order> q)
        {
            if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
            else if (authorized is not null) q = q.Where(x => authorized.Contains(x.BranchId));
            return q;
        }

        var todayOrders = Scope(_db.Orders.AsNoTracking()
            .Where(x => x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtc));

        var waiting = todayOrders.Where(x => x.OrderStatus == OrderStatus.PendingConfirmation);
        var waitingValue = await waiting.SumAsync(x => (decimal?)x.Total, ct) ?? 0m;
        var waitingSince = await waiting.Select(x => x.CreatedAtUtc).ToListAsync(ct);
        var averageWait = waitingSince.Count == 0
            ? 0d
            : Math.Round(waitingSince.Average(t => Math.Max(0d, (now - t).TotalMinutes)), 1);

        var activeValue = await todayOrders
            .Where(x => x.OrderStatus == OrderStatus.Confirmed
                || x.OrderStatus == OrderStatus.Preparing
                || x.OrderStatus == OrderStatus.Ready)
            .SumAsync(x => (decimal?)x.Total, ct) ?? 0m;

        var cod = todayOrders.Where(x => x.OrderType == OrderType.Delivery
            && x.OrderStatus != OrderStatus.Cancelled
            && x.OrderStatus != OrderStatus.Rejected
            && x.Total - (x.AmountPaid - x.AmountRefunded) > 0);
        var codCount = await cod.CountAsync(ct);
        var oldestCod = await cod.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.CreatedAtUtc }).FirstOrDefaultAsync(ct);

        // Cash/bank collected today: payment rows by the day the
        // money moved, branch-scoped through the parent order.
        var payments = _db.OrderPayments.AsNoTracking()
            .Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc < toUtc
                && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunded))
            .Join(Scope(_db.Orders.AsNoTracking()), p => p.OrderId, o => o.Id,
                (p, o) => new { p.Method, p.Status, p.Amount });
        var paymentSums = await payments
            .GroupBy(p => new { p.Method, p.Status })
            .Select(g => new { g.Key.Method, g.Key.Status, Sum = g.Sum(p => p.Amount) })
            .ToListAsync(ct);
        decimal Collected(OrderPaymentMethod method) => paymentSums
            .Where(x => x.Method == method)
            .Sum(x => x.Status == PaymentStatus.Paid ? x.Sum : -x.Sum);

        // Entitlement legs: the plan fact is tenant-level, so one
        // in-scope branch's verdict speaks for the scope. No branch
        // in scope (or no verdict) fails closed to zero counts.
        var scopeBranchId = branchId
            ?? authorized?.FirstOrDefault()
            ?? (await _branches.GetMainBranchAsync(tenantId, ct))?.BranchId;
        async Task<bool> ChannelEntitledAsync(BranchChannel channel)
        {
            if (scopeBranchId is not { } bid || bid == Guid.Empty) return false;
            var verdict = await _availability.GetBranchChannelEligibilityAsync(
                tenantId, bid, channel, now, ct);
            return verdict?.IsEntitled ?? false;
        }

        var deliveryToSend = 0;
        var deliveryOnWay = 0;
        int? deliveryOldestMinutes = null;
        if (_delivery is not null && await ChannelEntitledAsync(BranchChannel.Delivery))
        {
            var liveDeliveryIds = await Scope(_db.Orders.AsNoTracking())
                .Where(x => x.OrderType == OrderType.Delivery
                    && (x.OrderStatus == OrderStatus.Confirmed
                        || x.OrderStatus == OrderStatus.Preparing
                        || x.OrderStatus == OrderStatus.Ready))
                .Select(x => x.Id).ToListAsync(ct);
            if (liveDeliveryIds.Count > 0)
            {
                var jobs = await _delivery.GetJobsAsync(tenantId, liveDeliveryIds, ct);
                var live = jobs.Values.Where(j => !j.IsVoid).ToArray();
                deliveryToSend = live.Count(j => j.Status == DeliveryStatus.AwaitingDispatch);
                deliveryOnWay = live.Count(j => j.Status == DeliveryStatus.Dispatched);
                var oldest = live
                    .Where(j => j.Status is DeliveryStatus.AwaitingDispatch or DeliveryStatus.Dispatched)
                    .Select(j => (DateTime?)j.CreatedAtUtc).Min();
                if (oldest is { } oldestAt)
                    deliveryOldestMinutes = Math.Max(0, (int)(now - oldestAt).TotalMinutes);
            }
        }

        var tablesEating = 0;
        var tablesBillAsked = 0;
        if (await ChannelEntitledAsync(BranchChannel.DineIn))
        {
            // Lazy expiry touch (the list-read discipline): a
            // forgotten sitting does not count as eating forever.
            await ExpireLiveSessionsAsync(ct);
            var sessions = _db.TableSessions.AsNoTracking()
                .Where(x => x.Status == TableSessionStatus.Open
                    || x.Status == TableSessionStatus.BillRequested);
            if (branchId is { } bid) sessions = sessions.Where(x => x.BranchId == bid);
            else if (authorized is not null)
                sessions = sessions.Where(x => authorized.Contains(x.BranchId));
            var byStatus = await sessions.GroupBy(x => x.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
            tablesEating = byStatus.FirstOrDefault(x => x.Status == TableSessionStatus.Open)?.Count ?? 0;
            tablesBillAsked = byStatus.FirstOrDefault(x => x.Status == TableSessionStatus.BillRequested)?.Count ?? 0;
        }

        return OrdersResult<TodayLiveSummaryDto>.Success(new TodayLiveSummaryDto(
            waitingValue, averageWait, activeValue,
            codCount,
            oldestCod is null ? null : Math.Max(0, (int)(now - oldestCod.CreatedAtUtc).TotalMinutes),
            oldestCod?.Id,
            deliveryToSend, deliveryOnWay, deliveryOldestMinutes,
            tablesEating, tablesBillAsked,
            Collected(OrderPaymentMethod.Cash),
            Collected(OrderPaymentMethod.BankTransferManual),
            branchId, zoneId));
    }
}
