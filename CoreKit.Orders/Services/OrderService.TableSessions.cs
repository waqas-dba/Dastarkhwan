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

    private static TableSessionDto ToSessionDto(TableSession s, string? liveTableName = null) => new(
        s.Id, s.BranchId, s.TableId, s.Status, s.WaiterUserId, s.OpenedByUserId,
        s.CustomerName, s.CustomerPhone, s.OpenedAtUtc, s.BillRequestedAtUtc,
        s.ClosedAtUtc, s.ConcurrencyStamp,
        s.ExpiresAtUtc, s.WaiterAssignedAtUtc, s.WaiterAssignedByUserId,
        // Snapshot-first (2026-12-16); the live name only fills
        // pre-snapshot sessions.
        s.TableNameSnapshot ?? liveTableName);

    /// <summary>One session DTO with the legacy live-name fallback.</summary>
    private async Task<TableSessionDto> SessionDtoAsync(TableSession s, CancellationToken ct)
        => ToSessionDto(s, s.TableNameSnapshot is null && _tableNames is not null
            ? await _tableNames.GetTableNameAsync(s.TenantId, s.BranchId, s.TableId, ct)
            : null);

    /// <summary>A page of session DTOs, one batch live-name read.</summary>
    private async Task<IReadOnlyList<TableSessionDto>> SessionDtosAsync(
        IReadOnlyList<TableSession> rows, CancellationToken ct)
    {
        var liveNames = await LiveTableNamesAsync(
            rows.FirstOrDefault()?.TenantId ?? Guid.Empty,
            rows.Where(r => r.TableNameSnapshot is null).Select(r => (Guid?)r.TableId), ct);
        return rows.Select(r => ToSessionDto(r,
            liveNames.TryGetValue(r.TableId, out var name) ? name : null)).ToArray();
    }

    // -----------------------------------------------------------------------
    // Lazy expiry (D-126, B-14)
    // -----------------------------------------------------------------------

    /// <summary>The system cancel reason stamped on an auto-expired session.</summary>
    private const string SessionExpiredReason = "Session expired.";

    private bool IsPastExpiry(TableSession s)
        => s.Status is TableSessionStatus.Open or TableSessionStatus.BillRequested
            && s.ExpiresAtUtc is { } expires && expires <= UtcNow;

    /// <summary>
    /// Lazy expiry evaluation (D-126, B-14): there is NO background worker.
    /// A live session whose snapshotted ExpiresAtUtc has passed is
    /// auto-cancelled with the system reason the first time anything
    /// touches it, and the (possibly reloaded, tracked) session is
    /// returned so the caller continues against the expired state — the
    /// table is freed (the partial unique live index no longer sees the
    /// row), while the session's orders are untouched: unsettled orders on
    /// an expired session remain payable and visible on the staff plane.
    /// </summary>
    private async Task<TableSession> ExpireSessionIfPastAsync(TableSession session, CancellationToken ct)
    {
        if (!IsPastExpiry(session)) return session;
        var tracked = await _db.TableSessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == session.TenantId && x.Id == session.Id, ct);
        if (tracked is null || !IsPastExpiry(tracked)) return tracked ?? session;
        tracked.Status = TableSessionStatus.Cancelled;
        tracked.CancelReason = SessionExpiredReason;
        tracked.UpdatedAtUtc = UtcNow;
        tracked.ConcurrencyStamp = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another touch expired or moved it first; the caller's status
            // checks re-read through this same helper's return, so reload.
            _db.ChangeTracker.Clear();
            return await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.TenantId == session.TenantId && x.Id == session.Id, ct) ?? tracked;
        }
        return tracked;
    }

    /// <summary>Expires every past-expiry live session of the ambient
    /// tenant (the list/open touches): each is auto-cancelled with the
    /// system reason in one save.</summary>
    private async Task ExpireLiveSessionsAsync(CancellationToken ct, Guid? tableId = null)
    {
        var now = UtcNow;
        var q = _db.TableSessions.Where(x =>
            (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested)
            && x.ExpiresAtUtc != null && x.ExpiresAtUtc <= now);
        if (tableId is { } tid) q = q.Where(x => x.TableId == tid);
        var stale = await q.ToListAsync(ct);
        if (stale.Count == 0) return;
        foreach (var s in stale)
        {
            s.Status = TableSessionStatus.Cancelled;
            s.CancelReason = SessionExpiredReason;
            s.UpdatedAtUtc = now;
            s.ConcurrencyStamp = Guid.NewGuid();
        }
        await _db.SaveChangesAsync(ct);
    }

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
        if (await GuardBranchAsync<TableSessionDto>(branch.BranchId, OrdersPermissionNames.Create, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        // Customer defaults are validated now so a session never carries a
        // phone its orders cannot use: a supplied phone must normalize
        // (OrdersPhone, the order-phone rule), a supplied name must fit.
        // Shape via OpenTableSessionRequestValidator (FluentValidation
        // Stage 4) at the former checks' position.
        if (await FirstValidationErrorAsync(_openSessionValidator, request, ct) is { } openValidation)
            return Fail<TableSessionDto>("orders.validation", openValidation, 400);
        var phone = string.IsNullOrWhiteSpace(request.CustomerPhone)
            ? null
            : OrdersPhone.Normalize(request.CustomerPhone);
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
        // Audit D-01: the table must exist in THIS branch of THIS tenant.
        // Store's branch-table resolver answers null for a bogus id and for
        // another branch's table alike; an unwired resolver fails closed.
        // (The D-121 MVP seam accepted any Guid, which let staff block
        // another branch's table and surface its session on the QR bill.)
        var openedTableName = _tableNames is null
            ? null
            : await _tableNames.GetTableNameAsync(tenantId, branch.BranchId, request.TableId, ct);
        if (openedTableName is null)
            return Fail<TableSessionDto>(NotFoundCode, "The table was not found.", 404);
        // The branch must be able to serve dine-in right now (entitled ∧
        // configured ∧ open — the same composed Store verdict placement
        // uses).
        var eligibility = await _availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.BranchId, BranchChannel.DineIn, UtcNow, ct);
        if (eligibility is null || !eligibility.IsEligible)
            return Fail<TableSessionDto>("orders.channel_not_eligible",
                "This branch cannot accept orders for this channel right now.", 409);
        // Lazy expiry (D-126, B-14): a forgotten session past its expiry
        // must not block its table forever — opening a new session is a
        // touch, so stale live sessions for this table expire first.
        await ExpireLiveSessionsAsync(ct, request.TableId);
        // One live session per table: the friendly pre-check; the partial
        // unique index on (TenantId, TableId) over live statuses is the
        // race backstop (its violation re-read below mirrors placement).
        var live = await _db.TableSessions.AsNoTracking().AnyAsync(
            x => x.TableId == request.TableId
                && (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested), ct);
        if (live)
            return Fail<TableSessionDto>("orders.session_already_open",
                "This table already has an open session.", 409);

        // The session lifetime (D-126, B-14): the branch's configured value
        // through Store's ordering-settings port (the Store settings
        // pattern), snapshotted as an absolute expiry at open — a later
        // settings change never moves a live session. A missing settings
        // read falls back to the recorded 12-hour default.
        var settings = await _orderingSettings.GetBranchOrderingSettingsAsync(tenantId, branch.BranchId, ct);
        var lifetimeHours = settings?.TableSessionLifetimeHours is { } hours and >= 1 and <= 720 ? hours : 12;

        var now = UtcNow;
        var session = new TableSession
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            StoreId = store.StoreId,
            BranchId = branch.BranchId,
            TableId = request.TableId,
            TableNameSnapshot = openedTableName,
            Status = TableSessionStatus.Open,
            WaiterUserId = request.WaiterUserId,
            WaiterAssignedAtUtc = request.WaiterUserId is null ? null : now,
            WaiterAssignedByUserId = request.WaiterUserId is null ? null : ActorId,
            ExpiresAtUtc = now.AddHours(lifetimeHours),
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
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null
            || !await BranchAllowedAsync(branchId, OrdersPermissionNames.View, fresh: false, ct))
            return new OrdersPage<TableSessionDto>(Array.Empty<TableSessionDto>(), 1, 0, 0);
        await ExpireLiveSessionsAsync(ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = _db.TableSessions.AsNoTracking().Where(x => x.BranchId == branchId);
        if (status is { } s) q = q.Where(x => x.Status == s);
        var totalCount = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new OrdersPage<TableSessionDto>(await SessionDtosAsync(rows, ct), page, pageSize, totalCount);
    }

    public async Task<OrdersResult<TableSessionDetailDto>> GetTableSessionAsync(
        Guid sessionId, CancellationToken ct = default)
    {
        if (await GuardAsync<TableSessionDetailDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session is null)
            return Fail<TableSessionDetailDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardBranchAsync<TableSessionDetailDto>(session.BranchId, OrdersPermissionNames.View, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        session = await ExpireSessionIfPastAsync(session, ct);
        return OrdersResult<TableSessionDetailDto>.Success(
            new TableSessionDetailDto(await SessionDtoAsync(session, ct), await BuildBillAsync(session, ct)));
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
                x.Subtotal, x.DiscountAmount, x.TaxAmount, x.Total, x.AmountPaid, x.AmountRefunded,
                x.ServiceChargeAmount))
            .ToListAsync(ct);
        var live = orders.Where(o => o.Status is not (OrderStatus.Cancelled or OrderStatus.Rejected)).ToArray();
        var total = live.Sum(o => o.Total);
        var paid = live.Sum(o => o.AmountPaid);
        var refunded = live.Sum(o => o.AmountRefunded);
        return new TableSessionBillDto(session.Id, session.BranchId, session.TableId, session.Status,
            orders, live.Sum(o => o.Subtotal), live.Sum(o => o.DiscountAmount),
            live.Sum(o => o.TaxAmount), DeliveryCharge: 0m, total, paid, refunded,
            total - (paid - refunded),
            // D-133 (A-05): the service-charge sum over the same LIVE
            // orders only, from the frozen per-order snapshots.
            ServiceChargeAmount: live.Sum(o => o.ServiceChargeAmount));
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
        if (await GuardBranchAsync<OrderDetailDto>(session.BranchId, OrdersPermissionNames.Create, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        session = await ExpireSessionIfPastAsync(session, ct);
        if (await GuardTenantActiveAsync<OrderDetailDto>(session.TenantId, ct) is { } suspended)
            return suspended;
        // D-124 (B-04): a discount on a session add is an additional
        // privilege on top of creation — fresh-checked exactly as generic
        // placement (CreateStaffOrderAsync) checks it, before any
        // placement work runs. The B-03 approval tier is NOT re-checked
        // here: it lives in the shared CreateOrderAsync guard, which this
        // path delegates to below.
        if (request.DiscountType != OrderDiscountType.None
            && await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Discount, fresh: true, ct) is { } discountGuard)
            return discountGuard;
        // Audit F-02 (D-153): the coarse guard above admits a discount
        // grant held in ANY branch; generic placement additionally
        // requires the grant in the order's exact branch, and a session
        // add must too — the session's branch, fresh. A tenant-scope
        // grant passes the branch guard by construction.
        if (request.DiscountType != OrderDiscountType.None
            && await GuardBranchAsync<OrderDetailDto>(session.BranchId, OrdersPermissionNames.Discount, fresh: true, ct) is { } discountBranchGuard)
            return discountBranchGuard;
        // Open only: BillRequested has asked for the bill, Closed/Cancelled
        // are history — no plane may add to any of them (D-121 reading).
        if (session.Status != TableSessionStatus.Open)
            return Fail<OrderDetailDto>("orders.session_not_open",
                "Orders can only be added to an open table session.", 409);
        var branch = await _branches.GetBranchAsync(session.TenantId, session.BranchId, ct);
        if (branch is null)
            return Fail<OrderDetailDto>(NotFoundCode, "The branch was not found.", 404);
        // Request shape (FluentValidation Stage 4): the funnel's former
        // request-validation block for this plane, via
        // CreateSessionOrderRequestValidator at exactly its position. (The
        // name/phone legs stay in the funnel — they judge the
        // session-defaulted values computed below.)
        if (await FirstValidationErrorAsync(_sessionOrderValidator, request, ct) is { } sessionValidation)
            return Fail<OrderDetailDto>("orders.validation", sessionValidation, 400);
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
            // D-124 (B-04): the staff session-add discount triplet, threaded
            // into the shared creation funnel — the same D-118 validation,
            // guard, approval tier and snapshot as generic placement. The
            // QR path below constructs its input WITHOUT discount fields,
            // so a customer can never self-discount (the D-118 rule).
            DiscountType: request.DiscountType, DiscountValue: request.DiscountValue,
            DiscountReason: request.DiscountReason,
            TableSessionId: session.Id, TableId: session.TableId,
            // Table snapshot as sold + not_required (2026-12-16):
            // staff presence is the verification on this path, so no
            // policy is read or snapshotted.
            TableNameSnapshot: session.TableNameSnapshot
                ?? (_tableNames is null ? null
                    : await _tableNames.GetTableNameAsync(session.TenantId, session.BranchId, session.TableId, ct)),
            DineInVerificationOutcome: DineInVerificationOutcomes.NotRequired), ct);
        if (!created.IsSuccess) return Fail<OrderDetailDto>(created.Failure!.Code, created.Failure.Message, created.Failure.HttpStatus);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(created.Value!.Id, ct));
    }

    // -----------------------------------------------------------------------
    // Add orders (customer QR plane)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicDineInOrderAsync(
        PublicDineInOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        // Oracle-free, exactly like every public surface in the module:
        // the resolver answers null for EVERY failure (bad token, unknown
        // table, revoked code, dine-in not configured/entitled), and a
        // table with no live Open session is indistinguishable from all of
        // them — one identical orders.not_found.
        var context = await _tableContexts.ResolveTableContextAsync(request.Token, ct);
        // S-5: same digital-menu gate as website placement (see
        // PlacePublicOrderAsync), collapsing to the identical not-found.
        if (context is null || !context.DigitalMenuEnabled)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // Idempotent replay after close (2026-12-16): a guest whose
        // phone retries after staff closed the session must get their
        // EXISTING order back, not the oracle not-found — but only on
        // an exact key + fingerprint match against an order of THIS
        // table (the token above must still resolve valid; a revoked
        // code keeps the identical 404). A non-match falls through to
        // the normal flow untouched: open session ⇒ the funnel's
        // idempotency_conflict, closed ⇒ the oracle 404.
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existing = await FindByIdempotencyKeyAsync(context.TenantId, request.IdempotencyKey, ct);
            if (existing is not null && existing.TableId == context.TableId
                && existing.TableSessionId is not null)
            {
                var replayLines = await ResolvePublicLinesAsync(
                    context.TenantId, context.StoreId, context.BranchId, request.Lines, ct);
                var replayPhone = OrdersPhone.Normalize(request.CustomerPhone);
                if (replayLines.IsSuccess && replayPhone is not null
                    && !string.IsNullOrWhiteSpace(request.CustomerName))
                {
                    var probe = new CreationInput(
                        context.TenantId, context.StoreId, context.BranchId, context.BranchCode,
                        OrderChannel.Website, OrderType.DineIn, replayLines.Value!,
                        request.CustomerName, request.CustomerPhone, request.IdempotencyKey,
                        request.ExpectedTotal,
                        DeliveryAddress: null, DeliveryInstructions: null, request.Notes,
                        ActorUserId: null, OrderActorKind.Customer,
                        TableSessionId: existing.TableSessionId, TableId: context.TableId);
                    // S-05 (L5-05): the probe carries no guest fix —
                    // location/status are not fingerprint details, so
                    // a retry with jittered (or denied) location
                    // still matches and rotates the S-01 token.
                    if (Fingerprint(probe, replayPhone) == existing.IdempotencyFingerprint)
                    {
                        // S-01: exact replay rotates the access token
                        // (hash-at-rest — the original plaintext cannot
                        // be re-disclosed) and returns the fresh one.
                        var replayToken = await RotatePublicAccessTokenAsync(existing.Id, ct);
                        return OrdersResult<PublicOrderPlacementDto>.Success(
                            new PublicOrderPlacementDto(existing.OrderNumber,
                                existing.OrderStatus, replayToken));
                    }
                }
            }
        }
        // The waiter-activation control (PRD §6): the customer can only ADD
        // to a session staff already opened for this table, and only while
        // it is Open. The lookup names its tenant explicitly (the public
        // plane has no ambient tenant; the session set's filter is bypassed
        // per query, the public-plane discipline).
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == context.TenantId && x.BranchId == context.BranchId
                && x.TableId == context.TableId
                && x.Status == TableSessionStatus.Open, ct);
        if (session is null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // Lazy expiry (D-126, B-14): a past-expiry session is not open —
        // this touch auto-cancels it and the placement collapses to the
        // identical not-found, like every dead session on this plane.
        session = await ExpireSessionIfPastAsync(session, ct);
        if (session.Status != TableSessionStatus.Open)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);

        // D-123 (B-01): order-code lines resolve to Guids before the one
        // creation funnel, exactly as on the website plane. A resolution
        // failure answers orders.price_changed, which passes through on
        // this plane by the existing precedent (it is not an existence
        // signal — the customer scanned a real table; a stale menu is a
        // menu fact, not a table fact).
        var lines = await ResolvePublicLinesAsync(context.TenantId, context.StoreId, context.BranchId,
            request.Lines, ct);
        if (!lines.IsSuccess)
            return Fail<PublicOrderPlacementDto>(lines.Failure!.Code, lines.Failure.Message, lines.Failure.HttpStatus);
        // Request shape (FluentValidation Stage 4): the funnel's former
        // request-validation block for this plane, via
        // PublicDineInOrderRequestValidator at exactly its position. Its
        // failure collapses to the identical not-found, exactly as the
        // funnel's orders.validation did on this oracle-free plane — no
        // per-field message ever reaches the anonymous caller.
        if (await FirstValidationErrorAsync(_publicDineInValidator, request, ct) is not null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);

        // Dine-in verification (2026-12-16), evaluated only now —
        // token, digital menu, open session, lines and shape all
        // validated — so its distinct 403 codes can never probe
        // token/session existence. Raw coordinates are judged in
        // memory and never stored; the verdict snapshots below.
        var verdict = DineInVerificationEvaluator.Evaluate(
            context.Verification,
            request.Location?.Latitude, request.Location?.Longitude,
            request.Location?.AccuracyMeters, request.LocationStatus);
        if (!verdict.Allowed)
            return Fail<PublicOrderPlacementDto>(verdict.FailureCode!,
                verdict.FailureCode switch
                {
                    DineInVerificationEvaluator.LocationRequiredCode =>
                        "Please allow location so we can confirm you are at the branch, then try again. If it still does not work, please ask staff for help.",
                    DineInVerificationEvaluator.OutsideAreaCode =>
                        "Your phone location looks outside this branch's dine-in area. Please ask staff for help.",
                    _ =>
                        "Your phone location is not accurate enough to confirm you are at the branch. Please try again, or ask staff for help.",
                }, 403);

        // S-02: layered anti-spam incl. the per-table-session cap,
        // evaluated only now — token, session, shape and verification
        // all passed — so the distinct plain refusal can never probe
        // token/session existence, and a throttled flood creates
        // nothing. One refusal for every leg; funnel refusal releases.
        if (!TryReserveAnonymousOrder(context.TenantId, context.BranchId, session.Id,
                request.CustomerPhone, request.IdempotencyKey, out var antiSpamLease))
            return AntiSpamRefusal<PublicOrderPlacementDto>();

        // S-02 settle on EVERY exit: a funnel exception or cancellation
        // (client abort — RequestAborted) releases the reservation and
        // rethrows unchanged. Settling only on the result path would let
        // an abort-flood hold phone/branch/session slots for the full
        // window with zero orders placed, locking out genuine customers.
        OrdersResult<CreatedOrder?> created;
        try
        {
            created = await CreateOrderAsync(new CreationInput(
                context.TenantId, context.StoreId, context.BranchId, context.BranchCode,
                OrderChannel.Website, OrderType.DineIn, lines.Value!, request.CustomerName,
                request.CustomerPhone, request.IdempotencyKey, request.ExpectedTotal,
                DeliveryAddress: null, DeliveryInstructions: null, request.Notes,
                ActorUserId: null, OrderActorKind.Customer,
                TableSessionId: session.Id, TableId: context.TableId,
                TableNameSnapshot: context.TableName, SectionNameSnapshot: context.SectionName,
                DineInVerificationOutcome: verdict.Outcome,
                DineInVerificationPolicy: context.Verification?.Policy
                    ?? DineInVerificationPolicies.QrOnly,
                DineInAccuracyMeters: verdict.AccuracyMeters,
                DineInVerifiedAtUtc: verdict.Outcome == DineInVerificationOutcomes.Verified
                    ? UtcNow : null,
                // S-05 (L5-05): request.Location/LocationStatus stop
                // here — judged above, never threaded into the funnel,
                // so neither a column nor the idempotency fingerprint
                // can recover the precise fix.
                IssuePublicAccessToken: true), ct);
        }
        catch
        {
            antiSpamLease.Release();
            throw;
        }
        // S-02 settle: placed (or idempotent replay) keeps the slot; any
        // funnel refusal frees it (exception/cancellation freed it above).
        if (created.IsSuccess) antiSpamLease.Commit(); else antiSpamLease.Release();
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
            .FirstAsync(x => x.Id == created.Value!.Id, ct);
        // S-01: access-token plaintext once, hash at rest, never logged.
        return OrdersResult<PublicOrderPlacementDto>.Success(
            new PublicOrderPlacementDto(order.OrderNumber, order.OrderStatus,
                created.Value!.PublicAccessToken));
    }

    // -----------------------------------------------------------------------
    // The public running bill (D-126, B-12)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<PublicTableSessionBillDto>> GetPublicTableSessionBillAsync(
        PublicTableBillRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        // The same oracle-free discipline as placement on this plane: the
        // resolver answers null for EVERY token failure, and a table with
        // no live session — or a closed/cancelled/expired one — is
        // indistinguishable from all of them: one identical orders.not_found.
        var context = await _tableContexts.ResolveTableContextAsync(request.Token, ct);
        if (context is null)
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == context.TenantId && x.BranchId == context.BranchId && x.TableId == context.TableId
                && (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested))
            .OrderByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (session is null)
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // Lazy expiry (D-126, B-14): this read is a touch — a past-expiry
        // session auto-cancels and the bill collapses to the same not-found.
        session = await ExpireSessionIfPastAsync(session, ct);
        if (session.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // The bill composes through the SAME BuildBillAsync the staff read
        // uses — same frozen snapshots, same live/dead split — so the
        // customer's totals always match the staff bill; only the
        // projection differs (id-free, the PublicOrderReceiptDto discipline).
        var bill = await BuildBillAsync(session, ct);
        return OrdersResult<PublicTableSessionBillDto>.Success(new PublicTableSessionBillDto(
            bill.Status,
            bill.Orders.Select(o => new PublicTableSessionBillOrderDto(o.OrderNumber, o.Status,
                o.PaymentStatus, o.Subtotal, o.DiscountAmount, o.TaxAmount, o.Total,
                o.AmountPaid, o.AmountRefunded, o.ServiceChargeAmount)).ToArray(),
            bill.Subtotal, bill.DiscountAmount, bill.TaxAmount, bill.DeliveryCharge,
            bill.Total, bill.AmountPaid, bill.AmountRefunded, bill.OutstandingAmount,
            bill.ServiceChargeAmount));
    }

    /// <summary>B9 light session-state read for /qr/table/validate.</summary>
    public async Task<TableSessionStatus?> GetPublicTableSessionStateAsync(
        string? token, CancellationToken ct = default)
    {
        using var _ = EnterPublicSystemScope();
        var context = await _tableContexts.ResolveTableContextAsync(token, ct);
        if (context is null) return null;
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == context.TenantId && x.BranchId == context.BranchId && x.TableId == context.TableId
                && (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested))
            .OrderByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (session is null) return null;
        session = await ExpireSessionIfPastAsync(session, ct);
        return session.Status is TableSessionStatus.Open or TableSessionStatus.BillRequested
            ? session.Status : null;
    }

    // -----------------------------------------------------------------------
    // Waiter reassignment (D-126, B-13)
    // -----------------------------------------------------------------------

    public async Task<OrdersResult<TableSessionDto>> AssignSessionWaiterAsync(
        Guid sessionId, AssignSessionWaiterRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<TableSessionDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session is null)
            return Fail<TableSessionDto>(NotFoundCode, SessionNotFoundMessage, 404);
        if (await GuardBranchAsync<TableSessionDto>(session.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        session = await ExpireSessionIfPastAsync(session, ct);
        // Reassignment is a live-service operation (PRD §5): only while the
        // sitting is still being served — Open or BillRequested. A closed,
        // cancelled or just-expired session's waiter is history.
        if (session.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
            return Fail<TableSessionDto>("orders.invalid_transition",
                "A waiter can only be assigned while the session is open or bill-requested.", 409);
        // The open-time membership validation, reused verbatim (the F4
        // membership port, orders.waiter_not_member — a waiter is not a
        // rider, so the rider code is deliberately NOT reused).
        if (request.WaiterUserId is { } waiterId)
        {
            bool isMember;
            try { isMember = await _membership.IsTenantMemberAsync(session.TenantId, waiterId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            if (!isMember)
                return Fail<TableSessionDto>("orders.waiter_not_member",
                    "The assigned waiter is not a member of this tenant's staff.", 400);
        }
        // Audit via the session's own pattern (the rider-assignment
        // precedent): who was assigned, when, and by whom, on the row.
        // A null WaiterUserId unassigns — all three clear together.
        session.WaiterUserId = request.WaiterUserId;
        session.WaiterAssignedAtUtc = request.WaiterUserId is null ? null : UtcNow;
        session.WaiterAssignedByUserId = request.WaiterUserId is null ? null : ActorId;
        session.UpdatedAtUtc = UtcNow;
        session.ConcurrencyStamp = Guid.NewGuid();
        return await SaveSessionAsync(session, ct);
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
        if (await GuardBranchAsync<TableSessionDto>(session.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        session = await ExpireSessionIfPastAsync(session, ct);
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
        if (await GuardBranchAsync<TableSessionDto>(session.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        session = await ExpireSessionIfPastAsync(session, ct);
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
        if (await GuardBranchAsync<TableSessionDto>(session.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<TableSessionDto>(session.TenantId, ct) is { } suspended) return suspended;
        session = await ExpireSessionIfPastAsync(session, ct);
        if (request.ExpectedConcurrencyStamp is { } expected && expected != session.ConcurrencyStamp)
            return Fail<TableSessionDto>("orders.concurrency_conflict",
                "The session was changed by someone else; reload and retry.", 409);
        if (await FirstValidationErrorAsync(_cancelSessionValidator, request, ct) is { } cancelValidation)
            return Fail<TableSessionDto>("orders.validation", cancelValidation, 400);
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
        return OrdersResult<TableSessionDto>.Success(await SessionDtoAsync(session, ct));
    }
}
