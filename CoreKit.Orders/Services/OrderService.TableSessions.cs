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
///  - ACTIVATION MODE (E-01, 2026-12-17; supersedes the PRD §6
///    waiter-only rule): scan_and_order is the branch DEFAULT — a
///    guest scan resolves, auto-opens/joins the session and orders
///    with no staff action; waiter_activation is the opt-in branch
///    setting keeping the old control (staff open first, the QR path
///    can only ADD). Auto-open never bypasses the channel legs: it
///    checks the same composed eligibility (entitled ∧ configured ∧
///    open) staff opening checks, on top of the resolver's token /
///    table / branch / store / tenant / entitlement chain. The
///    opener kind is on the row: OpenedByUserId null = guest scan.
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
///  - S-03 (static-QR blast radius): a fresh scan may auto-open, a
///    join-only poll never creates a sitting, a location-verification
///    branch opens only at placement after the verdict, new guest
///    sittings are rate-capped per table, and an empty guest sitting
///    auto-expires after an hour instead of holding the table for the
///    full session lifetime. The token reaches ordering + bill only.
///  - S-04 (session integrity): placement and request-bill/close/
///    cancel serialize on the session row (advisory lock in one
///    transaction on PostgreSQL, ConcurrencyStamp version touch in
///    the placement transaction on every provider) — exactly one
///    winner, never a live order on a Closed session. The public
///    bill enforces the digital-menu leg like its siblings.
///  - The running bill SUMS the session orders' frozen F1 snapshots; it
///    never recomputes. Cancelled/Rejected orders are listed but excluded
///    from the sums (the summary-report live/dead split).
///  - E-08 guest bill: the public bill is itemized per round (lines as
///    sold, deal composition, per-round tax/discount/service/paid/
///    outstanding) and survives close — the table's most recent
///    Closed/Cancelled sitting returns its read-only FINAL bill to the
///    table-token holder for a bounded window (see
///    FinalBillWindowHours), only while no newer sitting exists and it
///    carried an order. No guest settle/close exists on this plane;
///    staff settlement is B7's scope, not duplicated here.
/// </summary>
public sealed partial class OrderService
{
    private const string SessionNotFoundMessage = "The table session was not found.";

    /// <summary>S-04 additive refusal: the token resolved, but the
    /// table is not open for ordering (bill asked, waiter mode not
    /// yet opened, branch closed/ineligible, auto-open capped, or
    /// placement lost the close/request-bill race). Distinct from
    /// the oracle orders.not_found only AFTER token + digital-menu
    /// resolution, so it reveals nothing validate did not already
    /// show the token holder; the guest page maps it to plain
    /// table-closed words and keeps the cart.</summary>
    private const string TableNotOpenCode = "orders.table_not_open";
    private const string TableNotOpenMessage =
        "This table is not open for ordering right now. Please ask our staff for help.";

    /// <summary>Table ordering pause (2027-01-02): staff paused guest
    /// ordering at this table. The card still resolves (menu/bill
    /// visible, existing session and staff manual orders unaffected);
    /// only NEW guest order/session creation is refused, with these
    /// plain words. Distinct code, answered only after the token +
    /// digital-menu legs resolved — it reveals nothing validate did
    /// not already show the token holder (orderingPaused).</summary>
    private const string TableOrderingPausedCode = "orders.table_ordering_paused";
    private const string TableOrderingPausedMessage =
        "Ordering is paused at this table. Please ask your waiter.";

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
        s.TableNameSnapshot ?? liveTableName,
        s.LastMovedFromTableId, s.LastMovedFromTableName,
        s.LastMovedAtUtc, s.LastMovedByUserId);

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

    /// <summary>Q-06 (L5-07): sitting-scale lifetime cap. Settings
    /// writes now refuse &gt; 24h; a legacy stored value above the cap
    /// clamps to 24h at open instead of holding a sitting (and its
    /// printed QR's usefulness) for days. Absent/invalid = 12h.</summary>
    internal static int SessionLifetimeHours(int? configured)
        => configured is { } hours and >= 1 ? Math.Min(hours, 24) : 12;

    /// <summary>S-03 phantom-sitting cleanup: a guest-opened (scan)
    /// sitting that still has NO orders an hour after opening is a
    /// scan that never became a meal — a photographed QR, a guest who
    /// left, a page left open. It auto-expires on the next touch
    /// through this same lazy mechanism instead of holding the table
    /// for the full session lifetime (default 12 h). A sitting with
    /// any order, and every staff-opened sitting, keeps the normal
    /// lifetime exactly as before.</summary>
    private const int EmptyGuestSessionMinutes = 60;

    private async Task<bool> IsEmptyGuestPhantomAsync(TableSession s, CancellationToken ct)
        => s.Status == TableSessionStatus.Open && s.OpenedByUserId is null
            && s.OpenedAtUtc <= UtcNow.AddMinutes(-EmptyGuestSessionMinutes)
            && !await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.TenantId == s.TenantId && x.TableSessionId == s.Id, ct);

    /// <summary>When an expiring sitting actually ENDED, as opposed to
    /// when a lazy touch noticed: a past-expiry sitting ended at its
    /// snapshotted ExpiresAtUtc; an empty guest phantom ended when its
    /// hour ran out. Stamped into ClosedAtUtc on expiry (only when not
    /// already stamped) so the E-08 final-bill window measures from
    /// the sitting's end — a sitting nobody touched for a day must not
    /// gain a fresh window from the touch that finally expires it.
    /// Call BEFORE flipping Status (IsPastExpiry reads it).</summary>
    private DateTime ExpiryEndedAtUtc(TableSession s)
        => IsPastExpiry(s) && s.ExpiresAtUtc is { } expires
            ? expires
            : s.OpenedAtUtc.AddMinutes(EmptyGuestSessionMinutes);

    /// <summary>Q-06 (L5-07): does this sitting still owe work or
    /// money — a live (non-terminal) order, or a Completed order not
    /// fully settled. Such a sitting must NEVER be auto-cancelled by
    /// expiry: "Cancelled" would mislabel a party that ate and did
    /// not pay, free the table under unsettled orders, and kill the
    /// guest bill. It moves to (or stays in) BillRequested instead —
    /// staff-visible, no new orders, bill readable — until staff
    /// settle and close it through the normal close rule.</summary>
    private async Task<bool> HasLiveOrUnpaidOrdersAsync(TableSession s, CancellationToken ct)
        => await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == s.TenantId && x.TableSessionId == s.Id
                && x.OrderStatus != OrderStatus.Cancelled
                && x.OrderStatus != OrderStatus.Rejected
                && (x.OrderStatus != OrderStatus.Completed
                    || x.AmountPaid - x.AmountRefunded < x.Total), ct);

    private static bool OrderIsLiveOrUnpaid(OrderStatus status, decimal paid, decimal refunded, decimal total)
        => status is not (OrderStatus.Cancelled or OrderStatus.Rejected)
            && (status != OrderStatus.Completed || paid - refunded < total);

    /// <summary>
    /// Lazy expiry evaluation (D-126, B-14; Q-06 L5-07): there is NO
    /// background worker. A past-expiry live session is evaluated the
    /// first time anything touches it. Empty/settled sittings (and
    /// S-03 empty guest phantoms) auto-cancel with the system reason
    /// and free the table, exactly as before. A sitting with live or
    /// unpaid orders is NEVER auto-cancelled: Open moves to
    /// BillRequested (bill asked at the expiry instant), an already
    /// BillRequested sitting stays put — staff settle and close it.
    /// ClosedAtUtc records the expiry instant on the cancel path
    /// only, never the touch; UpdatedAtUtc remains the touch time.
    /// </summary>
    private async Task<TableSession> ExpireSessionIfPastAsync(TableSession session, CancellationToken ct)
    {
        var past = IsPastExpiry(session);
        if (!past && !await IsEmptyGuestPhantomAsync(session, ct))
            return session;
        var tracked = await _db.TableSessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == session.TenantId && x.Id == session.Id, ct);
        if (tracked is null
            || (!IsPastExpiry(tracked) && !await IsEmptyGuestPhantomAsync(tracked, ct)))
            return tracked ?? session;
        if (IsPastExpiry(tracked) && await HasLiveOrUnpaidOrdersAsync(tracked, ct))
        {
            // Q-06: keep the sitting staff-visible and payable.
            if (tracked.Status == TableSessionStatus.BillRequested)
                return tracked;
            tracked.Status = TableSessionStatus.BillRequested;
            tracked.BillRequestedAtUtc ??= tracked.ExpiresAtUtc ?? UtcNow;
            tracked.UpdatedAtUtc = UtcNow;
            tracked.ConcurrencyStamp = Guid.NewGuid();
        }
        else
        {
            tracked.ClosedAtUtc ??= ExpiryEndedAtUtc(tracked);
            tracked.Status = TableSessionStatus.Cancelled;
            tracked.CancelReason = SessionExpiredReason;
            tracked.UpdatedAtUtc = UtcNow;
            tracked.ConcurrencyStamp = Guid.NewGuid();
        }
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
    /// tenant (the list/open touches) plus S-03 empty guest phantom
    /// sittings, in one save. Q-06 (L5-07): a past-expiry sitting with
    /// live/unpaid orders moves Open → BillRequested (or stays
    /// BillRequested) instead of auto-cancelling; only empty/settled
    /// sittings cancel.</summary>
    private async Task ExpireLiveSessionsAsync(CancellationToken ct, Guid? tableId = null)
    {
        var now = UtcNow;
        var phantomCutoff = now.AddMinutes(-EmptyGuestSessionMinutes);
        var q = _db.TableSessions.Where(x =>
            ((x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested)
                && x.ExpiresAtUtc != null && x.ExpiresAtUtc <= now)
            || (x.Status == TableSessionStatus.Open && x.OpenedByUserId == null
                && x.OpenedAtUtc <= phantomCutoff));
        if (tableId is { } tid) q = q.Where(x => x.TableId == tid);
        var candidates = await q.ToListAsync(ct);
        if (candidates.Count == 0) return;
        var candidateIds = candidates.Select(x => x.Id).ToArray();
        var orderFacts = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TableSessionId != null && candidateIds.Contains(x.TableSessionId.Value))
            .Select(x => new { SessionId = x.TableSessionId!.Value, x.OrderStatus, x.AmountPaid, x.AmountRefunded, x.Total })
            .ToListAsync(ct);
        var withOrders = orderFacts.Select(x => x.SessionId).ToHashSet();
        var withLiveOrUnpaid = orderFacts
            .Where(x => OrderIsLiveOrUnpaid(x.OrderStatus, x.AmountPaid, x.AmountRefunded, x.Total))
            .Select(x => x.SessionId).ToHashSet();
        var changed = false;
        foreach (var s in candidates)
        {
            var past = IsPastExpiry(s);
            if (!past && withOrders.Contains(s.Id)) continue; // not a phantom
            if (past && withLiveOrUnpaid.Contains(s.Id))
            {
                if (s.Status == TableSessionStatus.BillRequested) continue;
                s.Status = TableSessionStatus.BillRequested;
                s.BillRequestedAtUtc ??= s.ExpiresAtUtc ?? now;
            }
            else
            {
                // Same end-instant stamp as the single-session path: the
                // final-bill window runs from expiry, not this sweep.
                s.ClosedAtUtc ??= ExpiryEndedAtUtc(s);
                s.Status = TableSessionStatus.Cancelled;
                s.CancelReason = SessionExpiredReason;
            }
            s.UpdatedAtUtc = now;
            s.ConcurrencyStamp = Guid.NewGuid();
            changed = true;
        }
        if (changed) await _db.SaveChangesAsync(ct);
    }

    // -----------------------------------------------------------------------
    // Scan-and-order auto-open (E-01)
    // -----------------------------------------------------------------------

    /// <summary>The branch activation mode from the resolved context:
    /// anything that is not explicitly waiter_activation is the
    /// scan_and_order default (absent configuration included).</summary>
    private static bool IsWaiterActivation(TableContextDto context)
        => context.Verification?.ActivationMode
            == DineInActivationModes.WaiterActivation;

    /// <summary>The table's live session (Open or BillRequested) on
    /// the public plane: explicit tenant/branch/table predicates,
    /// query filters bypassed (no ambient tenant here).</summary>
    private async Task<TableSession?> LoadLiveSessionAsync(
        TableContextDto context, CancellationToken ct)
        => await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == context.TenantId && x.BranchId == context.BranchId
                && x.TableId == context.TableId
                && (x.Status == TableSessionStatus.Open
                    || x.Status == TableSessionStatus.BillRequested))
            .OrderByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Scan-and-order session start (E-01): join the live session if
    /// one exists (expiring a past-expiry one first, which frees the
    /// table), otherwise open a fresh guest session — but ONLY when
    /// the branch can serve dine-in right now. The eligibility read
    /// is the same composed Store verdict staff opening and placement
    /// use (entitled ∧ configured ∧ open), so a closed / unentitled /
    /// unconfigured branch opens nothing; the resolver chain (token,
    /// table, branch, store, tenant, dine-in entitlement, digital
    /// menu at the endpoint) has already passed before this runs.
    /// A BillRequested session is returned as-is: the bill has been
    /// asked for, so no new sitting starts under it. The partial
    /// unique live index arbitrates the open race; the loser re-reads
    /// and joins the winner. Caller holds the public system scope.
    /// </summary>
    private async Task<(TableSession? Session, OrdersFailure? Refusal)> EnsureScanSessionAsync(
        TableContextDto context, CancellationToken ct)
    {
        var live = await LoadLiveSessionAsync(context, ct);
        if (live is not null)
        {
            live = await ExpireSessionIfPastAsync(live, ct);
            if (live.Status is TableSessionStatus.Open or TableSessionStatus.BillRequested)
                return (live, null);
        }
        var eligibility = await _availability.GetBranchChannelEligibilityAsync(
            context.TenantId, context.BranchId, BranchChannel.DineIn, UtcNow, ct);
        if (eligibility is null || !eligibility.IsEligible)
            // E-09: the guest send that cannot open a sitting because the
            // branch is closed (or dine-in is off) hears that real reason,
            // never "ask staff to open your table" for a closed kitchen.
            return (null, EligibilityRefusal<TableSession?>(
                eligibility, BranchChannel.DineIn, staffPlane: false).Failure);
        // Same lifetime snapshot rule as staff opening.
        var settings = await _orderingSettings.GetBranchOrderingSettingsAsync(
            context.TenantId, context.BranchId, ct);
        var lifetimeHours = SessionLifetimeHours(settings?.TableSessionLifetimeHours);
        // S-03 auto-open rate cap: only CREATING a guest sitting
        // counts (joining above is free, staff opening never passes
        // here). At the cap this behaves join-only — no sitting is
        // created and the caller answers its plain not-open state;
        // staff can still open the table by hand. The lease settles
        // below: commit on creation, release on race-loss/failure.
        if (!_antiSpam.TryReserveTableAutoOpen(context.TenantId, context.TableId,
                UtcNow, out var autoOpenLease))
            return (null, null);
        var now = UtcNow;
        var session = new TableSession
        {
            Id = Guid.NewGuid(),
            TenantId = context.TenantId,
            StoreId = context.StoreId,
            BranchId = context.BranchId,
            TableId = context.TableId,
            TableNameSnapshot = context.TableName,
            Status = TableSessionStatus.Open,
            // Guest-opened: no staff opener (the opener kind), no
            // waiter, no guest identity demanded (E-02).
            OpenedByUserId = null,
            ExpiresAtUtc = now.AddHours(lifetimeHours),
            OpenedAtUtc = now,
            ConcurrencyStamp = Guid.NewGuid(),
            CreatedAtUtc = now,
        };
        _db.TableSessions.Add(session);
        try
        {
            await _db.SaveChangesAsync(ct);
            autoOpenLease.Commit();
            return (session, null);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost the open race: another scan (or staff) opened the
            // sitting first — join theirs. No sitting was created by
            // this call, so the auto-open slot is freed.
            autoOpenLease.Release();
            _db.ChangeTracker.Clear();
            var winner = await LoadLiveSessionAsync(context, ct);
            if (winner is null) return (null, null);
            winner = await ExpireSessionIfPastAsync(winner, ct);
            return winner.Status is TableSessionStatus.Open or TableSessionStatus.BillRequested
                ? (winner, null) : (null, null);
        }
        catch
        {
            // Any other creation failure (incl. cancellation) frees
            // the auto-open slot and rethrows unchanged.
            autoOpenLease.Release();
            throw;
        }
    }

    // -----------------------------------------------------------------------
    // Open (staff plane — always available, both activation modes)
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
            try { isMember = await _membership.IsBranchStaffAsync(tenantId, branch.BranchId, waiterId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            if (!isMember)
                return Fail<TableSessionDto>("orders.waiter_not_member",
                    "The assigned waiter does not serve this branch. Choose a waiter assigned to this branch.", 400);
        }
        // Audit D-01: the table must exist in THIS branch of THIS tenant.
        // Store's branch-table resolver answers null for a bogus id and for
        // another branch's table alike; an unwired resolver fails closed.
        // (The D-121 MVP seam accepted any Guid, which let staff block
        // another branch's table and surface its session on the QR bill.)
        // Q-06 (L5-09): the ACTIVE leg — a deactivated table cannot
        // be opened (guests already cannot join: its QR is revoked).
        var openedTableName = _tableNames is null
            ? null
            : await _tableNames.GetActiveTableNameAsync(tenantId, branch.BranchId, request.TableId, ct);
        if (openedTableName is null)
            return Fail<TableSessionDto>(NotFoundCode, "The table was not found.", 404);
        // The branch must be able to serve dine-in right now (entitled ∧
        // configured ∧ open — the same composed Store verdict placement
        // uses).
        var eligibility = await _availability.GetBranchChannelEligibilityAsync(
            tenantId, branch.BranchId, BranchChannel.DineIn, UtcNow, ct);
        if (eligibility is null || !eligibility.IsEligible)
            return EligibilityRefusal<TableSessionDto>(eligibility, BranchChannel.DineIn,
                staffPlane: true);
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
        var lifetimeHours = SessionLifetimeHours(settings?.TableSessionLifetimeHours);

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
            // Rounds in placement order: same-tick rounds tie-break on
            // the order number (date + sequence within the branch),
            // never the random Id — the guest bill's Order 1/2 labels
            // must not shuffle between reads.
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.OrderNumber).ThenBy(x => x.Id)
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
            // Q-06 (L5-09): section snapshot parity with the QR path.
            SectionNameSnapshot: _tableNames is null ? null
                : await _tableNames.GetTableSectionNameAsync(session.TenantId, session.BranchId, session.TableId, ct),
            DineInVerificationOutcome: DineInVerificationOutcomes.NotRequired,
            // E-02: table identity is enough on a session add too —
            // staff adding a round to an anonymous scan-opened table
            // must not have to invent a name/mobile. Supplied values
            // still validate in the funnel.
            GuestIdentityOptional: true,
            BranchNameSnapshot: branch.Name,
            StoreNameSnapshot: (await _stores.GetStoreByTenantAsync(session.TenantId, ct))?.Name), ct);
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
        // Oracle-free at the token leg, exactly like every public
        // surface in the module: the resolver answers null for EVERY
        // token failure (bad token, unknown table, revoked code,
        // dine-in not configured/entitled) — one identical
        // orders.not_found. S-04: session-state refusals AFTER the
        // token resolves answer orders.table_not_open instead (see
        // TableNotOpenCode); validate already showed that state.
        var context = await _tableContexts.ResolveTableContextAsync(request.Token, ct);
        // S-5: same digital-menu gate as website placement (see
        // PlacePublicOrderAsync), collapsing to the identical not-found.
        if (context is null || !context.DigitalMenuEnabled)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        using var tenantScope = EnterPublicTenantScope(context.TenantId);
        // Idempotent replay after close (2026-12-16): a guest whose
        // phone retries after staff closed the session must get their
        // EXISTING order back, not the oracle not-found — but only on
        // an exact key + fingerprint match against an order of THIS
        // table (the token above must still resolve valid; a revoked
        // code keeps the identical 404). A non-match falls through to
        // the normal flow untouched: open session ⇒ the funnel's
        // idempotency_conflict, closed ⇒ orders.table_not_open.
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existing = await FindByIdempotencyKeyAsync(context.TenantId, request.IdempotencyKey, ct);
            if (existing is not null && existing.TableId == context.TableId
                && existing.TableSessionId is not null)
            {
                var replayLines = await ResolvePublicLinesAsync(
                    context.TenantId, context.StoreId, context.BranchId, request.Lines, ct);
                // E-02: the probe mirrors the optional-identity
                // fingerprint — absent name/phone fingerprint as
                // empty, exactly as placement stored them. A supplied
                // but unusable phone can never match (placement would
                // have refused it), so it falls through untouched.
                var replayPhone = OrdersPhone.Normalize(request.CustomerPhone);
                if (replayLines.IsSuccess
                    && (replayPhone is not null
                        || string.IsNullOrWhiteSpace(request.CustomerPhone)))
                {
                    var probe = new CreationInput(
                        context.TenantId, context.StoreId, context.BranchId, context.BranchCode,
                        OrderChannel.Website, OrderType.DineIn, replayLines.Value!,
                        request.CustomerName ?? string.Empty, request.CustomerPhone,
                        request.IdempotencyKey,
                        request.ExpectedTotal,
                        DeliveryAddress: null, DeliveryInstructions: null, request.Notes,
                        ActorUserId: null, OrderActorKind.Customer,
                        TableSessionId: existing.TableSessionId, TableId: context.TableId);
                    // S-05 (L5-05): the probe carries no guest fix —
                    // location/status are not fingerprint details, so
                    // a retry with jittered (or denied) location
                    // still matches and rotates the S-01 token.
                    if (Fingerprint(probe, replayPhone ?? string.Empty)
                        == existing.IdempotencyFingerprint)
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
        // Table ordering pause (2027-01-02): refuse NEW guest orders
        // (and therefore new guest sittings) while paused. Placed
        // AFTER the idempotent-replay leg above — a retry of an order
        // already placed still returns that order — and before terms/
        // session creation, so a paused send creates nothing. The
        // existing session, its bill and staff manual orders never
        // pass through here and are unaffected.
        if (context.OrderingPaused)
            return Fail<PublicOrderPlacementDto>(
                TableOrderingPausedCode, TableOrderingPausedMessage, 409);
        var publishedTerms = await _orderingTerms.GetPublishedOrderingTermsAsync(context.TenantId, context.StoreId, ct);
        if (publishedTerms is not null && !string.Equals(request.AcceptedTermsContentSha256,
                publishedTerms.ContentSha256, StringComparison.OrdinalIgnoreCase))
            return Fail<PublicOrderPlacementDto>("orders.terms_changed",
                "The Ordering Terms changed. Review the current terms and agree again.", 409);
        if (publishedTerms is not null && !request.AcceptOrderingTerms)
            return Fail<PublicOrderPlacementDto>("orders.terms_acceptance_required",
                "Please agree to the store's current Ordering Terms before placing your order.", 400);
        // Activation mode (E-01): waiter_activation keeps the old
        // control — the customer can only ADD to a session staff
        // already opened. scan_and_order (default) defers the open
        // until lines, shape, verification and anti-spam have passed
        // (below), so a refused order never starts a sitting; a
        // BillRequested sitting blocks both modes identically
        // (S-04 orders.table_not_open, answered before lines so a
        // bill-asked table never prices a doomed order).
        var waiterMode = IsWaiterActivation(context);
        var session = await LoadLiveSessionAsync(context, ct);
        if (session is not null)
        {
            // Lazy expiry (D-126, B-14; Q-06): a past-expiry session
            // is not open for new orders — empty/settled cancels and
            // frees the table, live/unpaid moves to BillRequested
            // (the bill-asked refusal below then applies).
            session = await ExpireSessionIfPastAsync(session, ct);
            if (session.Status is not (TableSessionStatus.Open
                    or TableSessionStatus.BillRequested))
                session = null;
        }
        if (session?.Status == TableSessionStatus.BillRequested)
            return Fail<PublicOrderPlacementDto>(TableNotOpenCode, TableNotOpenMessage, 409);
        if (waiterMode && session is null)
        {
            // E-09: a closed branch is not a waiter-activation wait —
            // staff cannot open a table into a closed kitchen, so the
            // closed reason wins over "ask staff to open your table".
            var dineIn = await _availability.GetBranchChannelEligibilityAsync(
                context.TenantId, context.BranchId, BranchChannel.DineIn, UtcNow, ct);
            if (dineIn is not null && !dineIn.IsOpen
                && dineIn.IsEntitled && dineIn.IsConfigured)
                return EligibilityRefusal<PublicOrderPlacementDto>(
                    dineIn, BranchChannel.DineIn, staffPlane: false);
            return Fail<PublicOrderPlacementDto>(TableNotOpenCode, TableNotOpenMessage, 409);
        }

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
        // token, digital menu, lines and shape all validated (and, in
        // waiter mode, the open session too) — so its distinct 403
        // codes can never probe token/session existence. In scan
        // mode session existence is not a secret: validate already
        // showed the token holder the state. Raw coordinates are
        // judged in memory and never stored; the verdict snapshots
        // below.
        var verdict = DineInVerificationEvaluator.Evaluate(
            context.Verification,
            request.Location?.Latitude, request.Location?.Longitude,
            request.Location?.AccuracyMeters, request.LocationStatus);
        if (!verdict.Allowed)
            return Fail<PublicOrderPlacementDto>(verdict.FailureCode!,
                verdict.FailureCode switch
                {
                    DineInVerificationEvaluator.LocationRequiredCode =>
                        "Please allow location so we can check your phone is at the branch, then try again. If it still does not work, please ask staff for help.",
                    DineInVerificationEvaluator.OutsideAreaCode =>
                        "Your phone location looks outside this branch's dine-in area. Please ask staff for help.",
                    _ =>
                        "Your phone location is not exact enough to check you are at the branch. Please try again, or ask staff for help.",
                }, 403);

        // S-02 + O2 ordering: anti-spam reserves BEFORE any sitting
        // opens. Token, shape and verification have passed, so the
        // distinct plain refusal probes nothing; and a throttled
        // flood now creates NOTHING — previously the scan open ran
        // first, so every refused burst still left a phantom empty
        // sitting on the table. When no sitting exists yet the
        // session legs have nothing to bucket (the IP/phone/branch
        // legs still cap the burst, and the S-03 auto-open cap
        // bounds new sittings); rounds into a live sitting reserve
        // with its id exactly as before. One refusal for every leg.
        if (!TryReserveAnonymousOrder(context.TenantId, context.BranchId, session?.Id,
                request.CustomerPhone, request.IdempotencyKey, out var antiSpamLease))
            return AntiSpamRefusal<PublicOrderPlacementDto>();

        // S-02 settle on EVERY exit: an open/funnel exception or
        // cancellation (client abort — RequestAborted) releases the
        // reservation and rethrows unchanged. Settling only on the
        // result path would let an abort-flood hold phone/branch/
        // session slots for the full window with zero orders placed,
        // locking out genuine customers.
        OrdersResult<CreatedOrder?> created;
        try
        {
            // Scan-and-order open (E-01): the first valid send opens
            // the sitting when validate has not already (verification
            // branch, closed-then-opened branch, expired/closed
            // sitting since page load). Eligibility or the S-03
            // auto-open cap refusing answers orders.table_not_open
            // and frees the anti-spam slot — nothing was placed.
            if (session is null)
            {
                var ensured = await EnsureScanSessionAsync(context, ct);
                session = ensured.Session;
                if (session is null || session.Status != TableSessionStatus.Open)
                {
                    antiSpamLease.Release();
                    // E-09: closed / dine-in-off names itself; the
                    // auto-open cap keeps the plain not-open state.
                    return ensured.Refusal is { } refusal
                        ? Fail<PublicOrderPlacementDto>(refusal.Code, refusal.Message, refusal.HttpStatus)
                        : Fail<PublicOrderPlacementDto>(TableNotOpenCode, TableNotOpenMessage, 409);
                }
            }
            created = await CreateOrderAsync(new CreationInput(
                context.TenantId, context.StoreId, context.BranchId, context.BranchCode,
                OrderChannel.Website, OrderType.DineIn, lines.Value!,
                request.CustomerName ?? string.Empty,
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
                IssuePublicAccessToken: true,
                // E-02: name/mobile optional on this plane only.
                GuestIdentityOptional: true,
                BranchNameSnapshot: context.BranchName,
                StoreNameSnapshot: context.StoreName,
                TermsConsent: new OrderingTermsConsent(
                    request.AcceptOrderingTerms, request.AcceptedTermsContentSha256)), ct);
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
            // Validator failures collapse to the identical not-found on
            // this plane; price_changed, idempotency_conflict and the
            // E-09 eligibility reasons (branch_closed /
            // channel_not_eligible) pass through — none is an existence
            // signal (the token already resolved; a kitchen that closed
            // mid-meal must say so, not "could not be found"). S-04: the
            // funnel's session_not_open (placement lost the
            // close/request-bill race inside the transaction) maps
            // to the plain orders.table_not_open — the guest keeps
            // their cart and asks staff; no order was created.
            // Consent refusals from the funnel's in-transaction re-read
            // pass through too (terms published/withdrawn mid-placement):
            // the guest must re-review, never a generic not-found.
            if (created.Failure!.Code is "orders.price_changed" or "orders.idempotency_conflict"
                or "orders.branch_closed" or "orders.channel_not_eligible"
                or "orders.terms_changed" or "orders.terms_acceptance_required")
                return Fail<PublicOrderPlacementDto>(created.Failure.Code, created.Failure.Message, created.Failure.HttpStatus);
            if (created.Failure.Code == "orders.session_not_open")
                return Fail<PublicOrderPlacementDto>(TableNotOpenCode, TableNotOpenMessage, 409);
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

    /// <summary>E-08: how long after a sitting ends its FINAL bill
    /// stays readable by the table-token holder. Bounded on purpose:
    /// the printed QR is shared and static (S-03), so the window
    /// covers leaving, checking and disputing at the counter — not
    /// the next party's meal. A newer sitting (live or empty) ends
    /// it sooner.</summary>
    private const int FinalBillWindowHours = 4;

    /// <summary>When a terminal sitting ended, for the final-bill
    /// window: ClosedAtUtc (staff close, or the expiry instant stamped
    /// by lazy expiry), else the terminal transition's UpdatedAtUtc
    /// (staff cancel). An expired sitting NEVER measures from the
    /// lazy touch that cancelled it: rows expired before the
    /// ClosedAtUtc stamp existed carry only UpdatedAtUtc = touch
    /// time, so for the system expiry reason with ExpiresAtUtc at or
    /// before that touch, the window measures from ExpiresAtUtc (the
    /// earlier of the two stamps wins, so nothing extends it). A
    /// staff cancel before expiry — even one reusing the words —
    /// has ExpiresAtUtc after its UpdatedAtUtc and keeps measuring
    /// from the cancel.</summary>
    private static DateTime FinalBillEndedAtUtc(TableSession s)
    {
        var ended = s.ClosedAtUtc ?? s.UpdatedAtUtc ?? s.CreatedAtUtc;
        if (s.Status == TableSessionStatus.Cancelled
            && s.CancelReason == SessionExpiredReason
            && s.ExpiresAtUtc is { } expires
            && expires <= (s.UpdatedAtUtc ?? expires)
            && expires < ended)
            ended = expires;
        return ended;
    }

    public async Task<OrdersResult<PublicTableSessionBillDto>> GetPublicTableSessionBillAsync(
        PublicTableBillRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        // The same oracle-free discipline as placement on this plane: the
        // resolver answers null for EVERY token failure, and every bill
        // failure below is indistinguishable from it: one identical
        // orders.not_found. The token scopes the read to its own table
        // only (S-03) — tenant/branch/table all come from the resolver,
        // never from the request.
        var context = await _tableContexts.ResolveTableContextAsync(request.Token, ct);
        // S-04 (L5-08): the digital-menu leg its siblings enforce
        // (validate, table menu, placement) — a plan without
        // store.digital_menu must not serve the public bill either.
        // Same identical not-found; staff bill reads are unaffected.
        if (context is null || !context.DigitalMenuEnabled)
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        using var tenantScope = EnterPublicTenantScope(context.TenantId);
        // E-08: the table's MOST RECENT sitting decides. A live one
        // answers its running bill; a terminal one answers its final
        // bill inside the bounded window; anything else (no sitting, an
        // empty terminal shell, a final bill past its window) collapses.
        // Most-recent-only is the privacy leg: once a newer sitting
        // exists — the next party scanning or staff reopening — the
        // previous party's bill is unreachable through the shared QR.
        var session = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == context.TenantId && x.BranchId == context.BranchId && x.TableId == context.TableId)
            // A live sitting is by construction the most recent (a new
            // one cannot open over it); ordering it first only breaks
            // same-tick OpenedAtUtc ties in the safe direction.
            .OrderByDescending(x => x.Status == TableSessionStatus.Open
                || x.Status == TableSessionStatus.BillRequested)
            .ThenByDescending(x => x.OpenedAtUtc).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (session is null)
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // Lazy expiry (D-126, B-14; Q-06): this read is a touch — a
        // past-expiry empty/settled session auto-cancels and E-08
        // then serves its final bill; a live/unpaid one moves to
        // BillRequested and this read serves its running bill
        // (its orders and outstanding survive the expiry) instead of the
        // old collapse, inside the same bounded window.
        session = await ExpireSessionIfPastAsync(session, ct);
        var isFinal = session.Status is TableSessionStatus.Closed or TableSessionStatus.Cancelled;
        // The window measures from when the sitting ENDED — for a
        // lazy-expired sitting that is ExpiresAtUtc, not this read
        // (the touch that just expired it). Untouched past
        // ExpiresAtUtc + window, the first read already collapses.
        var endedAtUtc = isFinal ? FinalBillEndedAtUtc(session) : (DateTime?)null;
        if (endedAtUtc is { } ended && ended < UtcNow.AddHours(-FinalBillWindowHours))
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // The bill composes through the SAME BuildBillAsync the staff read
        // uses — same frozen snapshots, same live/dead split — so the
        // customer's totals always match the staff bill; only the
        // projection differs (id-free, the PublicOrderReceiptDto discipline).
        var bill = await BuildBillAsync(session, ct);
        // An empty terminal shell (opened by mistake, phantom scan) has
        // no final bill to show — collapse it like no session. A live
        // empty sitting still answers its (empty) running bill.
        if (isFinal && bill.Orders.Count == 0)
            return Fail<PublicTableSessionBillDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // E-08 itemization: each round's lines as sold, through the same
        // id-free public receipt projection (names/prices/modifiers/deal
        // composition; prep notes and every Guid stay staff-side). One
        // query for the sitting's orders, grouped in memory.
        var orderIds = bill.Orders.Select(o => o.OrderId).ToArray();
        var orderRows = orderIds.Length == 0
            ? new List<Order>()
            : await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .Include(x => x.Items).ThenInclude(i => i.Modifiers)
                .Include(x => x.Items).ThenInclude(i => i.DealComponents)
                .Where(x => x.TenantId == session.TenantId && orderIds.Contains(x.Id))
                .ToListAsync(ct);
        var rowsById = orderRows.ToDictionary(x => x.Id);
        return OrdersResult<PublicTableSessionBillDto>.Success(new PublicTableSessionBillDto(
            bill.Status,
            bill.Orders.Select(o =>
            {
                var row = rowsById.GetValueOrDefault(o.OrderId);
                var counted = o.Status is not (OrderStatus.Cancelled or OrderStatus.Rejected);
                return new PublicTableSessionBillOrderDto(o.OrderNumber, o.Status,
                    o.PaymentStatus, o.Subtotal, o.DiscountAmount, o.TaxAmount, o.Total,
                    o.AmountPaid, o.AmountRefunded, o.ServiceChargeAmount,
                    Items: row is null
                        ? Array.Empty<PublicOrderReceiptItemDto>()
                        : row.Items.Select(ProjectPublicItem).ToArray(),
                    // This round's still-to-pay from its own frozen
                    // snapshots; a dead round owes nothing and is
                    // excluded from the bill sums above it.
                    OutstandingAmount: counted ? o.Total - (o.AmountPaid - o.AmountRefunded) : 0m,
                    CreatedAtUtc: row?.CreatedAtUtc);
            }).ToArray(),
            bill.Subtotal, bill.DiscountAmount, bill.TaxAmount, bill.DeliveryCharge,
            bill.Total, bill.AmountPaid, bill.AmountRefunded, bill.OutstandingAmount,
            bill.ServiceChargeAmount,
            Currency: bill.Orders.Count == 0
                ? null
                : rowsById.GetValueOrDefault(bill.Orders[0].OrderId)?.Currency,
            IsFinal: isFinal,
            ClosedAtUtc: endedAtUtc));
    }

    /// <summary>B9 session state for /qr/table/validate. E-01: in
    /// scan_and_order mode (default) a fresh scan auto-opens the
    /// session when none is live and the channel legs pass — the
    /// guest lands on an open table with no staff action.
    /// S-03: allowAutoOpen=false (the guest page's poll / recheck
    /// after a sitting was live) is join-only — it reports a live
    /// sitting but never creates one, so staff closing the table
    /// is final until a new scan. A location-verification branch
    /// (check/strict) is join-only on validate even for a fresh
    /// scan: its sitting opens at placement, after the verdict, so
    /// a photographed QR alone starts nothing. Waiter mode is the
    /// pure read it always was. Null = invalid token, or no live
    /// session (not yet opened, join-only after close, verification
    /// branch before first send, or scan mode refused by
    /// closed/entitlement/auto-open-cap legs).</summary>
    public async Task<TableSessionStatus?> GetPublicTableSessionStateAsync(
        string? token, bool allowAutoOpen = true, CancellationToken ct = default)
    {
        using var _ = EnterPublicSystemScope();
        var context = await _tableContexts.ResolveTableContextAsync(token, ct);
        if (context is null || !context.DigitalMenuEnabled) return null;
        using var tenantScope = EnterPublicTenantScope(context.TenantId);
        var verificationGated = context.Verification?.Policy
            is DineInVerificationPolicies.Check or DineInVerificationPolicies.Strict;
        // Table ordering pause (2027-01-02): a fresh scan must not
        // auto-open a sitting while paused — join-only reporting, so
        // an existing session/bill still shows and no new sitting is
        // created. Placement refuses with the plain paused words.
        if (!context.OrderingPaused
            && !IsWaiterActivation(context) && allowAutoOpen && !verificationGated)
        {
            var ensured = await EnsureScanSessionAsync(context, ct);
            return ensured.Session?.Status;
        }
        var session = await LoadLiveSessionAsync(context, ct);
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
            try { isMember = await _membership.IsBranchStaffAsync(session.TenantId, session.BranchId, waiterId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            if (!isMember)
                return Fail<TableSessionDto>("orders.waiter_not_member",
                    "The assigned waiter does not serve this branch. Choose a waiter assigned to this branch.", 400);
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
    // Move bill to another table (2027-01-02)
    // -----------------------------------------------------------------------

    /// <summary>Moves the whole sitting — bill, guest screen, future
    /// rounds — to a free table in the same branch. Only the session
    /// row moves: orders already on the bill keep their as-sold table
    /// snapshot and are never re-fired to the kitchen. The new
    /// table's QR then resolves this session and the old table reads
    /// free (guest resolution is by table). Same guard shape as
    /// request-bill/close (orders.update fresh, branch-scoped,
    /// tenant-active, lazy expiry first, serialized transition).</summary>
    public async Task<OrdersResult<TableSessionDto>> MoveTableSessionAsync(
        Guid sessionId, MoveTableSessionRequest request, CancellationToken ct = default)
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
        if (session.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
            return Fail<TableSessionDto>("orders.invalid_transition",
                "Only an open or bill-requested session can move to another table.", 409);
        // Already there: idempotent success, no audit churn.
        if (request.TargetTableId == session.TableId)
            return OrdersResult<TableSessionDto>.Success(await SessionDtoAsync(session, ct));
        // The target must be an ACTIVE table of THIS branch (the
        // open-session leg): foreign, missing and deactivated all
        // answer the same plain not-found; an unwired resolver fails
        // closed.
        var targetName = _tableNames is null
            ? null
            : await _tableNames.GetActiveTableNameAsync(
                session.TenantId, session.BranchId, request.TargetTableId, ct);
        if (targetName is null)
            return Fail<TableSessionDto>(NotFoundCode, "The table was not found.", 404);
        // A forgotten sitting on the target table must not block the
        // move forever (the open-session lazy-expiry touch).
        await ExpireLiveSessionsAsync(ct, request.TargetTableId);
        try
        {
            return await TransitionSessionAsync(sessionId, async fresh =>
            {
                if (request.ExpectedConcurrencyStamp is { } expected && expected != fresh.ConcurrencyStamp)
                    return Fail<TableSessionDto>("orders.concurrency_conflict",
                        "The session was changed by someone else; reload and retry.", 409);
                if (fresh.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
                    return Fail<TableSessionDto>("orders.invalid_transition",
                        "Only an open or bill-requested session can move to another table.", 409);
                if (fresh.TableId == request.TargetTableId) return null;
                // Occupied target: another live sitting already holds
                // it. Checked inside the serialized transaction; the
                // partial unique live-session index is the race
                // backstop (mapped below).
                var occupied = await _db.TableSessions.AsNoTracking().AnyAsync(
                    x => x.TenantId == fresh.TenantId && x.BranchId == fresh.BranchId
                        && x.TableId == request.TargetTableId && x.Id != fresh.Id
                        && (x.Status == TableSessionStatus.Open
                            || x.Status == TableSessionStatus.BillRequested), ct);
                if (occupied)
                    return Fail<TableSessionDto>("orders.table_occupied",
                        "That table already has guests. Pick a free table.", 409);
                fresh.LastMovedFromTableId = fresh.TableId;
                fresh.LastMovedFromTableName = fresh.TableNameSnapshot;
                fresh.LastMovedAtUtc = UtcNow;
                fresh.LastMovedByUserId = ActorId;
                fresh.TableId = request.TargetTableId;
                fresh.TableNameSnapshot = targetName;
                return null;
            }, ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A sitting opened/moved onto the target in the same
            // instant: the unique live-session index arbitrated.
            _db.ChangeTracker.Clear();
            return Fail<TableSessionDto>("orders.table_occupied",
                "That table already has guests. Pick a free table.", 409);
        }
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
        // S-04: the status check + write serialize against placement
        // (TransitionSessionAsync) — a guest send either commits
        // first (and this still succeeds over it, bill asked after
        // the round) or loses inside its transaction with
        // orders.table_not_open. Never a live order added after the
        // bill was asked.
        return await TransitionSessionAsync(sessionId, fresh =>
        {
            if (fresh.Status != TableSessionStatus.Open)
                return Task.FromResult<OrdersResult<TableSessionDto>?>(Fail<TableSessionDto>(
                    "orders.invalid_transition",
                    "Only an open session can move to bill-requested.", 409));
            fresh.Status = TableSessionStatus.BillRequested;
            fresh.BillRequestedAtUtc = UtcNow;
            return Task.FromResult<OrdersResult<TableSessionDto>?>(null);
        }, ct);
    }

    /// <summary>MVP-08: BillRequested → Open. The one-way trap fix — guests
    /// who asked for the bill and then want another round no longer force
    /// staff to close/settle and open a fresh session (splitting the bill).
    /// Same guard shape as request-bill (orders.update fresh, branch-scoped,
    /// tenant-active, lazy expiry first so a past-expiry session can never
    /// be revived by reopening). BillRequestedAtUtc clears so the header
    /// never claims a bill is outstanding while ordering is live again;
    /// a later request-bill stamps it afresh. Orders already on the bill
    /// are untouched.</summary>
    public async Task<OrdersResult<TableSessionDto>> ReopenTableSessionAsync(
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
        if (session.Status != TableSessionStatus.BillRequested)
            return Fail<TableSessionDto>("orders.invalid_transition",
                "Only a bill-requested session can be reopened for more orders.", 409);
        session.Status = TableSessionStatus.Open;
        session.BillRequestedAtUtc = null;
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
        // S-04: expected-stamp, status and the settled-orders check
        // all re-run on the fresh row INSIDE the serialized
        // transaction, so a placement racing this close is either
        // already committed (seen here: unsettled, close refused)
        // or blocked behind the lock (and then refused
        // table_not_open). Exactly one winner.
        return await TransitionSessionAsync(sessionId, async fresh =>
        {
            if (request.ExpectedConcurrencyStamp is { } expected && expected != fresh.ConcurrencyStamp)
                return Fail<TableSessionDto>("orders.concurrency_conflict",
                    "The session was changed by someone else; reload and retry.", 409);
            if (fresh.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
                return Fail<TableSessionDto>("orders.invalid_transition",
                    "Only an open or bill-requested session can be closed.", 409);
            // The close rule: EVERY session order terminal, and every
            // Completed order fully settled. Cancelled/Rejected
            // orders carry no settleable balance by construction
            // (the D-115 refund guard refuses to cancel an order
            // holding unrefunded money), so the settled leg is
            // checked on Completed orders only.
            var orders = await SessionOrdersAsync(fresh, ct);
            var settled = orders.All(o => o.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected
                || (o.OrderStatus == OrderStatus.Completed && o.AmountPaid - o.AmountRefunded >= o.Total));
            if (!settled)
                return Fail<TableSessionDto>("orders.session_not_settled",
                    "The session cannot close while an order is unfinished or unpaid.", 409);
            fresh.Status = TableSessionStatus.Closed;
            fresh.ClosedAtUtc = UtcNow;
            fresh.ClosedByUserId = ActorId;
            return null;
        }, ct);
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
        if (await FirstValidationErrorAsync(_cancelSessionValidator, request, ct) is { } cancelValidation)
            return Fail<TableSessionDto>("orders.validation", cancelValidation, 400);
        // S-04: same serialized transaction as close — a racing
        // placement is seen by the live-orders check or refused
        // after it, never stranded on a Cancelled session.
        return await TransitionSessionAsync(sessionId, async fresh =>
        {
            if (request.ExpectedConcurrencyStamp is { } expected && expected != fresh.ConcurrencyStamp)
                return Fail<TableSessionDto>("orders.concurrency_conflict",
                    "The session was changed by someone else; reload and retry.", 409);
            if (fresh.Status is not (TableSessionStatus.Open or TableSessionStatus.BillRequested))
                return Fail<TableSessionDto>("orders.invalid_transition",
                    "Only an open or bill-requested session can be cancelled.", 409);
            // A session with live orders is not cancellable as a
            // unit: its orders are cancelled individually through
            // the transition path (with the per-order refund guard),
            // then the empty shell cancels.
            var orders = await SessionOrdersAsync(fresh, ct);
            if (orders.Any(o => o.OrderStatus is not (OrderStatus.Cancelled or OrderStatus.Rejected)))
                return Fail<TableSessionDto>("orders.session_not_settled",
                    "The session cannot be cancelled while it has live orders.", 409);
            fresh.Status = TableSessionStatus.Cancelled;
            fresh.CancelReason = request.Reason.Trim();
            return null;
        }, ct);
    }

    private async Task<List<Order>> SessionOrdersAsync(TableSession session, CancellationToken ct)
        => await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == session.TenantId && x.TableSessionId == session.Id)
            .ToListAsync(ct);

    /// <summary>S-04 per-session advisory lock (PostgreSQL): held to
    /// transaction end, taken by placement (CreateOrderAsync, before
    /// its in-transaction session re-read) and by every staff
    /// transition below, so placement vs request-bill/close/cancel
    /// serialize on the one session. Lock ordering is session →
    /// order-number counter on the placement side and session-only
    /// here, so no inverse ordering exists. On non-PostgreSQL
    /// providers the call is skipped and the ConcurrencyStamp
    /// version touch in the placement transaction arbitrates (the
    /// TakeTableQrLockAsync precedent). Callers must already hold a
    /// transaction.</summary>
    private async Task TakeTableSessionLockAsync(Guid sessionId, CancellationToken ct)
    {
        if (!string.Equals(_db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal))
            return;
        var lockKey = $"orders:table-session:{sessionId:N}";
        await _db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", new object[] { lockKey }, ct);
    }

    /// <summary>S-04 serialized staff transition: one transaction,
    /// the per-session lock, then a FRESH tracked reload (the
    /// preamble's instance may predate a racing placement) on which
    /// <paramref name="validateAndMutate"/> re-runs its checks and
    /// stages the mutation. A returned failure rolls back; success
    /// stamps UpdatedAt/ConcurrencyStamp and commits. A version
    /// conflict (a writer that does not take the lock — waiter
    /// assignment, lazy expiry, placement on a non-PostgreSQL
    /// provider) answers the module's concurrency 409, never a 500.</summary>
    private async Task<OrdersResult<TableSessionDto>> TransitionSessionAsync(
        Guid sessionId,
        Func<TableSession, Task<OrdersResult<TableSessionDto>?>> validateAndMutate,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await TakeTableSessionLockAsync(sessionId, ct);
        // Detach the preamble instance so the reload below reads the
        // row as committed by whoever held the lock before us.
        _db.ChangeTracker.Clear();
        var fresh = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (fresh is null)
        {
            await tx.RollbackAsync(ct);
            return Fail<TableSessionDto>(NotFoundCode, SessionNotFoundMessage, 404);
        }
        if (await validateAndMutate(fresh) is { } failure)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return failure;
        }
        fresh.UpdatedAtUtc = UtcNow;
        fresh.ConcurrencyStamp = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return Fail<TableSessionDto>("orders.concurrency_conflict",
                "The session was changed by someone else; reload and retry.", 409);
        }
        await tx.CommitAsync(ct);
        return OrdersResult<TableSessionDto>.Success(await SessionDtoAsync(fresh, ct));
    }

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
