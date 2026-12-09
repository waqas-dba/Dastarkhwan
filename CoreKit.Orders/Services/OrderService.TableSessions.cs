using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Store.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// Dine-in table sessions (D-121, F5 — PRD §2.4/§6; AMENDS D-004, which
/// excluded dine-in ordering from the original build): sessions are owned
/// by Orders — Store's BranchTable carries no occupancy state and never
/// will; a session is ordering state whose entire content is orders.
///
/// The controls that shape this file:
///  - WAITER ACTIVATION (PRD §6): a session is opened by STAFF only. The
///    customer QR path (PlacePublicDineInOrderAsync) can only ADD to an
///    already-open session — a stray scan can never start a bill.
///  - READING OF THE STATE RULE (recorded in D-121): orders may be added
///    only while a session is Open. BillRequested means the party has asked
///    for the bill, so it blocks new orders on BOTH planes (staff add
///    answers orders.session_not_open; the QR add collapses to the
///    identical orders.not_found).
///  - CLOSE RULE: a session closes only when every order on it is terminal
///    (Completed/Cancelled/Rejected) AND every Completed order is fully
///    settled (AmountPaid − AmountRefunded ≥ Total), else
///    orders.session_not_settled. Payments stay per-order through the
///    existing payment path — no session-level payment, no split bill.
///  - The running bill SUMS the session orders' frozen F1 snapshots; it
///    never recomputes. Cancelled/Rejected orders are listed but excluded
///    from the sums (the summary-report live/dead split).
/// </summary>
public sealed partial class OrderService
{
    private const string SessionNotFoundMessage = "The table session was not found.";

    private async Task<TableSession?> LoadSessionAsync(Guid sessionId, bool tracking, CancellationToken ct)
    {
        var q = _db.TableSessions.AsQueryable();
        if (!tracking) q = q.AsNoTracking();
        return await q.FirstOrDefaultAsync(x => x.Id == sessionId, ct);
    }

    private static TableSessionDto ToSessionDto(TableSession s) => new(
        s.Id, s.BranchId, s.TableId, s.Status, s.WaiterUserId, s.OpenedByUserId,
        s.CustomerName, s.CustomerPhone, s.OpenedAtUtc, s.BillRequestedAtUtc,
        s.ClosedAtUtc, s.ConcurrencyStamp);

    // -----------------------------------------------------------------------
    // Open (staff only — the waiter-activation control)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<TableSessionDto>> OpenTableSessionAsync(
        OpenTableSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<TableSessionDto>(OrdersPermissionNames.Create, fresh: true, ct) is { } guard)
            return guard;
        if (CurrentTenantId is not { } tenantId)
            return Fail<TableSessionDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (await GuardTenantActiveAsync<TableSessionDto>(tenantId, ct) is { } suspended)
            return suspended;
        var store = await _stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null)
            return Fail<TableSessionDto>(NotFoundCode, "The branch was not found.", 404);
        var branch = await _branches.GetBranchAsync(tenantId, request.BranchId, ct);
        if (branch is null || branch.StoreId != store.StoreId)
            return Fail<TableSessionDto>(NotFoundCode, "The branch was not found.", 404);
        // Customer defaults are validated now so a session never carries a
        // phone its orders cannot use: a supplied phone must normalize
        // (OrdersPhone, the order-phone rule), a supplied name must fit.
        string? phone = null;
        if (!string.IsNullOrWhiteSpace(request.CustomerPhone))
        {
            phone = OrdersPhone.Normalize(request.CustomerPhone);
            if (phone is null)
                return Fail<TableSessionDto>("orders.validation",
                    "A valid Pakistani mobile number is required.", 400);
        }
        if ((request.CustomerName?.Trim().Length ?? 0) > 160)
            return Fail<TableSessionDto>("orders.validation", "A customer name is required.", 400);
        // The waiter, when named, must be a member of this tenant's staff —
        // the F4 membership port, with its own code (orders.rider_not_member
        // is deliberately NOT reused: a waiter is not a rider).
        if (request.WaiterUserId is { } waiterId)
        {
            bool isMember;
            try { isMember = await _membership.IsTenantMemberAsync(tenantId, waiterId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            if (!isMember)
                return Fail<TableSessionDto>("orders.waiter_not_member",
                    "The assigned waiter is not a member of this tenant's staff.", 400);
        }
        // The branch must be able to serve dine-in right now (entitled ∧
        // configured ∧ open — the same composed Store verdict placement
        // uses). Table validity itself is the accepted MVP seam recorded in
        // D-121: Orders has no by-id table read, so the table id is accepted
        // as a plain value staff read from Store's own table list — a bogus
        // id creates a session only this tenant's staff can see, for a table
        // id only they supplied. No cross-tenant leak (the tenant filter).
        var eligibility = await _availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.BranchId, BranchChannel.DineIn, UtcNow, ct);
        if (eligibility is null || !eligibility.IsEligible)
            return Fail<TableSessionDto>("orders.channel_not_eligible",
                "This branch cannot accept orders for this channel right now.", 409);
        // One live session per table: the friendly pre-check; the partial
        // unique index on (TenantId, TableId) over live statuses is the
        // race backstop (its violation re-read below mirrors placement).
        var live = await _db.TableSessions.AsNoTracking().AnyAsync(
            x => x.TableId == request.TableId
                && (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested), ct);
        if (live)
            return Fail<TableSessionDto>("orders.session_already_open",
                "This table already has an open session.", 409);

        var now = UtcNow;
        var session = new TableSession
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            StoreId = store.StoreId,
            BranchId = branch.BranchId,
            TableId = request.TableId,
            Status = TableSessionStatus.Open,
            WaiterUserId = request.WaiterUserId,
            OpenedByUserId = ActorId,
            CustomerName = string.IsNullOrWhiteSpace(request.CustomerName) ? null : request.CustomerName.Trim(),
            CustomerPhone = phone,
            OpenedAtUtc = now,
            ConcurrencyStamp = Guid.NewGuid(),
            CreatedAtUtc = now,
        };
        _db.TableSessions.Add(session);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost the open race: another live session for this table won.
            _db.ChangeTracker.Clear();
            return Fail<TableSessionDto>("orders.session_already_open",
                "This table already has an open session.", 409);
        }
        return OrdersResult<TableSessionDto>.Success(ToSessionDto(session));
    }

    // -----------------------------------------------------------------------
    // Reads + the running bill
    // -----------------------------------------------------------------------

    public async Task<OrdersPage<TableSessionDto>> ListTableSessionsAsync(
        Guid branchId, TableSessionStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null)
            return new OrdersPage<TableSessionDto>(Array.Empty<TableSessionDto>(), 1, 0, 0);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = _db.TableSessions.AsNoTracking().Where(x => x.BranchId == branchId);
        if (status is { } s) q = q.Where(x => x.Status == s);
        var totalCount = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new OrdersPage<TableSessionDto>(rows.Select(ToSessionDto).ToArray(), page, pageSize, totalCount);
    }

    public async Task<OrdersResult<TableSessionDetailDto>> GetTableSessionAsync(
        Guid sessionId, CancellationToken ct = default)
    {
        if (await GuardAsync<TableSessionDetailDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session is null)
            return Fail<TableSessionDetailDto>(NotFoundCode, SessionNotFoundMessage, 404);
        return OrdersResult<TableSessionDetailDto>.Success(
            new TableSessionDetailDto(ToSessionDto(session), await BuildBillAsync(session, ct)));
    }

    /// <summary>The running bill: the session's orders projected from their
    /// frozen placement snapshots. Sums run over LIVE orders only
    /// (Cancelled/Rejected are listed with their status but contribute
    /// nothing — the summary-report live/dead split); nothing is recomputed
    /// from live settings, so a settings change mid-sitting never moves a
    /// running bill.</summary>
    private async Task<TableSessionBillDto> BuildBillAsync(TableSession session, CancellationToken ct)
    {
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == session.TenantId && x.TableSessionId == session.Id)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new TableSessionBillOrderDto(x.Id, x.OrderNumber, x.OrderStatus, x.PaymentStatus,
                x.Subtotal, x.DiscountAmount, x.TaxAmount, x.Total, x.AmountPaid, x.AmountRefunded))
            .ToListAsync(ct);
        var live = orders.Where(o => o.Status is not (OrderStatus.Cancelled or OrderStatus.Rejected)).ToArray();
        var total = live.Sum(o => o.Total);
        var paid = live.Sum(o => o.AmountPaid);
        var refunded = live.Sum(o => o.AmountRefunded);
        return new TableSessionBillDto(session.Id, session.BranchId, session.TableId, session.Status,
            orders, live.Sum(o => o.Subtotal), live.Sum(o => o.DiscountAmount),
            live.Sum(o => o.TaxAmount), DeliveryCharge: 0m, total, paid, refunded,
            total - (paid - refunded));
    }

    // -----------------------------------------------------------------------
    // Add orders (staff plane)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<OrderDetailDto>> AddSessionOrderAsync(
        Guid sessionId, CreateSessionOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Create, fresh: true, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session is null)
            return Fail<OrderDetailDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<OrderDetailDto>(session.TenantId, ct) is { } suspended)
            return suspended;
        // Open only: BillRequested has asked for the bill, Closed/Cancelled
        // are history — no plane may add to any of them (D-121 reading).
        if (session.Status != TableSessionStatus.Open)
            return Fail<OrderDetailDto>("orders.session_not_open",
                "Orders can only be added to an open table session.", 409);
        var branch = await _branches.GetBranchAsync(session.TenantId, session.BranchId, ct);
        if (branch is null)
            return Fail<OrderDetailDto>(NotFoundCode, "The branch was not found.", 404);
        // Tenant/store/branch/table come from the SESSION ROW, never the
        // request; name/phone default from the session (CreateOrderAsync
        // validates whatever results — a session with no phone and a
        // request with none fails its phone leg as orders.validation).
        var created = await CreateOrderAsync(new CreationInput(
            session.TenantId, session.StoreId, session.BranchId, branch.Code,
            OrderChannel.Staff, OrderType.DineIn, request.Lines,
            request.CustomerName ?? session.CustomerName ?? string.Empty,
            request.CustomerPhone ?? session.CustomerPhone,
            request.IdempotencyKey, ExpectedTotal: null,
            DeliveryAddress: null, DeliveryInstructions: null, request.Notes,
            ActorId, OrderActorKind.Staff,
            TableSessionId: session.Id, TableId: session.TableId), ct);
        if (!created.IsSuccess) return Fail<OrderDetailDto>(created.Failure!.Code, created.Failure.Message, created.Failure.HttpStatus);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(created.Value!.Value, ct));
    }

    // -----------------------------------------------------------------------
    // Add orders (customer QR plane)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicDineInOrderAsync(
        PublicDineInOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Oracle-free, exactly like every public surface in the module:
        // the resolver answers null for EVERY failure (bad token, unknown
        // table, revoked code, dine-in not configured/entitled), and a
        // table with no live Open session is indistinguishable from all of
        // them — one identical orders.not_found.
        var context = await _tableContexts.ResolveTableContextAsync(request.Token, ct);
        if (context is null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // The waiter-activation control (PRD §6): the customer can only ADD
        // to a session staff already opened for this table, and only while
        // it is Open. The lookup names its tenant explicitly (the public
        // plane has no ambient tenant; the session set's filter is bypassed
        // per query, the public-plane discipline).
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == context.TenantId && x.TableId == context.TableId
                && x.Status == TableSessionStatus.Open, ct);
        if (session is null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);

        var created = await CreateOrderAsync(new CreationInput(
            context.TenantId, context.StoreId, context.BranchId, context.BranchCode,
            OrderChannel.Website, OrderType.DineIn, request.Lines, request.CustomerName,
            request.CustomerPhone, request.IdempotencyKey, request.ExpectedTotal,
            DeliveryAddress: null, DeliveryInstructions: null, request.Notes,
            ActorUserId: null, OrderActorKind.Customer,
            TableSessionId: session.Id, TableId: context.TableId), ct);
        if (!created.IsSuccess)
        {
            // Eligibility and validator failures collapse to the identical
            // not-found on this plane (they would leak branch/menu state);
            // price_changed and idempotency_conflict pass through — neither
            // is an existence signal (the placement precedent).
            if (created.Failure!.Code is "orders.price_changed" or "orders.idempotency_conflict")
                return Fail<PublicOrderPlacementDto>(created.Failure.Code, created.Failure.Message, created.Failure.HttpStatus);
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        }
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(x => x.Id == created.Value!.Value, ct);
        return OrdersResult<PublicOrderPlacementDto>.Success(
            new PublicOrderPlacementDto(order.OrderNumber, order.OrderStatus));
    }

    // -----------------------------------------------------------------------
    // Request-bill / close / cancel
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<TableSessionDto>> RequestSessionBillAsync(
        Guid sessionId, CancellationToken ct = default)
    {
        if (await GuardAsync<TableSessionDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session is null)
            return Fail<TableSessionDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        if (session.Status != TableSessionStatus.Open)
            return Fail<TableSessionDto>("orders.invalid_transition",
                "Only an open session can move to bill-requested.", 409);
        session.Status = TableSessionStatus.BillRequested;
        session.BillRequestedAtUtc = UtcNow;
        session.UpdatedAtUtc = UtcNow;
        session.ConcurrencyStamp = Guid.NewGuid();
        return await SaveSessionAsync(session, ct);
    }

    public async Task<OrdersResult<TableSessionDto>> CloseTableSessionAsync(
        Guid sessionId, CloseTableSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<TableSessionDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session is null)
            return Fail<TableSessionDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        if (request.ExpectedConcurrencyStamp is { } expected && expected != session.ConcurrencyStamp)
            return Fail<TableSessionDto>("orders.concurrency_conflict",
                "The session was changed by someone else; reload and retry.", 409);
        if (session.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
            return Fail<TableSessionDto>("orders.invalid_transition",
                "Only an open or bill-requested session can be closed.", 409);
        // The close rule: EVERY session order terminal, and every Completed
        // order fully settled. Cancelled/Rejected orders carry no settleable
        // balance by construction (the D-115 refund guard refuses to cancel
        // an order holding unrefunded money), so the settled leg is checked
        // on Completed orders only.
        var orders = await SessionOrdersAsync(session, ct);
        var settled = orders.All(o => o.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected
            || (o.OrderStatus == OrderStatus.Completed && o.AmountPaid - o.AmountRefunded >= o.Total));
        if (!settled)
            return Fail<TableSessionDto>("orders.session_not_settled",
                "The session cannot close while an order is unfinished or unpaid.", 409);
        session.Status = TableSessionStatus.Closed;
        session.ClosedAtUtc = UtcNow;
        session.ClosedByUserId = ActorId;
        session.UpdatedAtUtc = UtcNow;
        session.ConcurrencyStamp = Guid.NewGuid();
        return await SaveSessionAsync(session, ct);
    }

    public async Task<OrdersResult<TableSessionDto>> CancelTableSessionAsync(
        Guid sessionId, CancelTableSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<TableSessionDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session is null)
            return Fail<TableSessionDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        if (request.ExpectedConcurrencyStamp is { } expected && expected != session.ConcurrencyStamp)
            return Fail<TableSessionDto>("orders.concurrency_conflict",
                "The session was changed by someone else; reload and retry.", 409);
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500)
            return Fail<TableSessionDto>("orders.validation",
                "A cancellation reason of at most 500 characters is required.", 400);
        if (session.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
            return Fail<TableSessionDto>("orders.invalid_transition",
                "Only an open or bill-requested session can be cancelled.", 409);
        // A session with live orders is not cancellable as a unit: its
        // orders are cancelled individually through the transition path
        // (with the per-order refund guard), then the empty shell cancels.
        var orders = await SessionOrdersAsync(session, ct);
        if (orders.Any(o => o.OrderStatus is not (OrderStatus.Cancelled or OrderStatus.Rejected)))
            return Fail<TableSessionDto>("orders.session_not_settled",
                "The session cannot be cancelled while it has live orders.", 409);
        session.Status = TableSessionStatus.Cancelled;
        session.CancelReason = request.Reason.Trim();
        session.UpdatedAtUtc = UtcNow;
        session.ConcurrencyStamp = Guid.NewGuid();
        return await SaveSessionAsync(session, ct);
    }

    private async Task<List<Order>> SessionOrdersAsync(TableSession session, CancellationToken ct)
        => await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == session.TenantId && x.TableSessionId == session.Id)
            .ToListAsync(ct);

    private async Task<OrdersResult<TableSessionDto>> SaveSessionAsync(TableSession session, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<TableSessionDto>("orders.concurrency_conflict",
                "The session was changed by someone else; reload and retry.", 409);
        }
        return OrdersResult<TableSessionDto>.Success(ToSessionDto(session));
    }
}
