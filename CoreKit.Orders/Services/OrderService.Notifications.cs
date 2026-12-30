using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

public sealed partial class OrderService
{
    // The staff order-notification inbox (D-119, F3 — PRD §14): the Orders
    // mirror of Subscription's TenantAlert inbox (D-044), shape for shape.
    // Notifications are STAGED inside the raising transaction — placement
    // for NewOrder (in CreateOrderAsync), the cancel transition's save for
    // OrderCancelled (in TransitionAsync) — so a notification can never be
    // visible for a rolled-back order event. In-portal only (PRD §14's
    // "initial: in-app indicators"): no outbox, no sender; real-time push
    // and WhatsApp delivery are deferred (D-119). Every read stays inside
    // the tenant query filter, and a notification id belonging to another
    // tenant resolves to nothing — the module's not-found behaviour for
    // cross-tenant ids.
    //
    // Read state is PER USER since D-124 (B-06): the D-119 row carried a
    // single tenant-wide ReadAtUtc, so one staff member marking a
    // notification read cleared the unread badge for EVERY staff member.
    // Now a read is an ORD_OrderNotificationReads row keyed by
    // (NotificationId, UserId): the list's IsRead/ReadAtUtc, the unread
    // count and mark-read are all computed for the CALLING user. The
    // legacy ReadAtUtc column is no longer written or read. (Subscription's
    // TenantAlert inbox has the same shared-read-state shape — recorded in
    // D-124 as a parallel for a future round; B-06 fixes Orders only.)

    /// <summary>Stages one notification row for the order's current facts.
    /// Called inside the placement/cancel transaction, before its save, so
    /// the row commits with the event it reports. The facts are snapshots:
    /// a later order edit never rewrites the notification.</summary>
    private void StageNotification(Order order, OrderNotificationKind kind)
        => OrderNotificationStaging.Stage(_db, order, kind, UtcNow);

    public async Task<OrdersPage<OrderNotificationDto>> ListOrderNotificationsAsync(
        int page, int pageSize, Guid? branchId = null, CancellationToken ct = default)
    {
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null)
            return new OrdersPage<OrderNotificationDto>(Array.Empty<OrderNotificationDto>(), 1, 0, 0);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.OrderNotifications.AsNoTracking().AsQueryable();
        if (branchId is { } bid) query = query.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            query = query.Where(x => authorized.Contains(x.BranchId));
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        // Caller-relative read state (D-124, B-06): one extra query for
        // THIS caller's read rows over exactly the page's notifications.
        var reads = await CallerReadsAsync(rows.Select(x => x.Id).ToArray(), ct);
        // Current order status per row (one bounded query over the
        // page's orders, tenant-filtered like every read here) so an
        // old unread "new order" alert never claims the order is still
        // waiting after a colleague answered it.
        var orderIds = rows.Select(x => x.OrderId).Distinct().ToArray();
        var currentStatuses = orderIds.Length == 0
            ? new Dictionary<Guid, OrderStatus>()
            : await _db.Orders.AsNoTracking()
                .Where(x => orderIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.OrderStatus, ct);
        var tableNames = await NotificationTableNamesAsync(rows, ct);
        // MVP-15: branch label per row — distinct branches on the page only.
        var branchNames = new Dictionary<Guid, string?>();
        foreach (var rowBranchId in rows.Select(r => r.BranchId).Distinct())
            branchNames[rowBranchId] = (await _branches.GetBranchAsync(rows[0].TenantId, rowBranchId, ct))?.Name;
        return new OrdersPage<OrderNotificationDto>(
            rows.Select(row => ToNotificationDto(row, reads,
                row.TableNameSnapshot
                ?? (tableNames.TryGetValue(row.Id, out var name) ? name : null),
                branchNames.GetValueOrDefault(row.BranchId),
                currentStatuses.TryGetValue(row.OrderId, out var current) ? current : null)).ToArray(),
            page, pageSize, total);
    }

    public async Task<OrdersResult<int>> GetUnreadNotificationCountAsync(Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<int>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        // The tenant query filter scopes the count; with no resolved tenant
        // it matches nothing (fail closed), exactly like the list. The
        // count is the CALLER's (D-124, B-06): notifications with no read
        // row for this user. A caller with no actor id (a system call) has
        // no personal read state, so every notification counts as unread
        // for them — GuardAsync has already refused actorless non-system
        // callers above.
        var actorId = ActorId;
        // D-153: branch-only holders count only their authorized branches,
        // matching the list restriction above.
        var query = _db.OrderNotifications.AsNoTracking().AsQueryable();
        // MVP-15: badge follows the selected branch when one is named.
        if (branchId is { } bid) query = query.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            query = query.Where(x => authorized.Contains(x.BranchId));
        var count = actorId is { } userId
            ? await query.CountAsync(x => !_db.OrderNotificationReads
                .Any(r => r.NotificationId == x.Id && r.UserId == userId), ct)
            : await query.CountAsync(ct);
        return OrdersResult<int>.Success(count);
    }

    public async Task<OrdersResult<OrderNotificationDto>> MarkOrderNotificationReadAsync(
        Guid notificationId, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderNotificationDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var row = await _db.OrderNotifications
            .FirstOrDefaultAsync(x => x.Id == notificationId, ct);
        if (row is null)
            return Fail<OrderNotificationDto>(NotFoundCode, "The notification was not found.", 404);
        if (await GuardBranchAsync<OrderNotificationDto>(row.BranchId, OrdersPermissionNames.View, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        // Per-user mark (D-124, B-06): insert the CALLER's read row. The
        // composite key makes it idempotent — re-marking finds the row and
        // changes nothing, so the first read time stands (the Subscription
        // inbox precedent, now per user). An actorless system call has no
        // user to key a read to: it answers the notification as read
        // without persisting personal state.
        var currentStatus = await _db.Orders.AsNoTracking()
            .Where(x => x.Id == row.OrderId)
            .Select(x => (OrderStatus?)x.OrderStatus)
            .FirstOrDefaultAsync(ct);
        if (ActorId is not { } userId)
            return OrdersResult<OrderNotificationDto>.Success(
                ToNotificationDto(row, new OrderNotificationRead
                {
                    NotificationId = row.Id, UserId = Guid.Empty, ReadAtUtc = UtcNow,
                }, await NotificationTableNameAsync(row, ct), orderStatus: currentStatus));
        var existing = await _db.OrderNotificationReads
            .FirstOrDefaultAsync(x => x.NotificationId == notificationId && x.UserId == userId, ct);
        if (existing is null)
        {
            existing = new OrderNotificationRead
            {
                NotificationId = notificationId,
                UserId = userId,
                ReadAtUtc = UtcNow,
            };
            _db.OrderNotificationReads.Add(existing);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Lost the insert race: a concurrent mark by the same user
                // won — its row is this caller's read state, so re-read it
                // and answer success (idempotent by construction).
                _db.ChangeTracker.Clear();
                existing = await _db.OrderNotificationReads.AsNoTracking()
                    .FirstAsync(x => x.NotificationId == notificationId && x.UserId == userId, ct);
            }
        }
        return OrdersResult<OrderNotificationDto>.Success(
            ToNotificationDto(row, existing, await NotificationTableNameAsync(row, ct),
                orderStatus: currentStatus));
    }

    public async Task<OrdersResult<int>> MarkAllOrderNotificationsReadAsync(
        Guid? branchId = null, CancellationToken ct = default)
    {
        // Identical permission posture to single mark-read: orders.view,
        // cached (non-fresh) check; branch-only holders pass the coarse
        // gate and are narrowed by the authorized-branch intersection below.
        if (await GuardAsync<int>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        // An actorless system call has no user to key read rows to: it
        // marks nothing (the single mark-read precedent). A non-system
        // actorless caller was already refused by GuardAsync above.
        if (ActorId is not { } userId)
            return OrdersResult<int>.Success(0);

        // The caller's currently-visible unread set: tenant query filter,
        // optional branch filter intersected with authorized branches
        // (list lines above), minus notifications this user already read
        // (count anti-join above). An empty authorized set, or a branchId
        // outside it, intersects to nothing and marks 0 — never a 403,
        // matching the list.
        var query = _db.OrderNotifications.AsNoTracking().AsQueryable();
        if (branchId is { } bid) query = query.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            query = query.Where(x => authorized.Contains(x.BranchId));
        query = query.Where(x => !_db.OrderNotificationReads
            .Any(r => r.NotificationId == x.Id && r.UserId == userId));

        // One anti-join id select + one SaveChanges per attempt (EF batches
        // the inserts); already-read rows are never touched, so first-read
        // times stand. A concurrent mark-one/mark-all by the same user can
        // win some rows between select and insert: the composite PK turns
        // that into a unique violation, the whole attempt rolls back, and
        // the retry re-selects only what is still unread — so the returned
        // count is exactly the rows THIS call inserted (truthful), and a
        // repeat call selects nothing and returns 0 (idempotent).
        var marked = 0;
        for (var attempt = 0; ; attempt++)
        {
            var unreadIds = await query.Select(x => x.Id).ToListAsync(ct);
            if (unreadIds.Count == 0)
                return OrdersResult<int>.Success(marked);
            var now = UtcNow;
            _db.OrderNotificationReads.AddRange(unreadIds.Select(id => new OrderNotificationRead
            {
                NotificationId = id,
                UserId = userId,
                ReadAtUtc = now,
            }));
            try
            {
                await _db.SaveChangesAsync(ct);
                return OrdersResult<int>.Success(marked + unreadIds.Count);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex) && attempt < 2)
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>The calling user's read rows for the given notifications,
    /// keyed by notification id (D-124, B-06). An actorless caller (system
    /// call) has no personal read state and gets an empty map — every
    /// notification projects unread for them.</summary>
    private async Task<IReadOnlyDictionary<Guid, OrderNotificationRead>> CallerReadsAsync(
        IReadOnlyCollection<Guid> notificationIds, CancellationToken ct)
    {
        if (ActorId is not { } userId || notificationIds.Count == 0)
            return new Dictionary<Guid, OrderNotificationRead>();
        var reads = await _db.OrderNotificationReads.AsNoTracking()
            .Where(x => x.UserId == userId && notificationIds.Contains(x.NotificationId))
            .ToListAsync(ct);
        return reads.ToDictionary(x => x.NotificationId);
    }

    /// <summary>Table names for pre-snapshot notifications, keyed by
    /// notification id: the order's snapshot first, then the live
    /// Store name — batch reads only, never an N+1.</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> NotificationTableNamesAsync(
        IReadOnlyList<OrderNotification> rows, CancellationToken ct)
    {
        var legacy = rows.Where(r => r.TableNameSnapshot is null
            && r.OrderType == OrderType.DineIn).ToArray();
        if (legacy.Length == 0) return new Dictionary<Guid, string>();
        var orderIds = legacy.Select(r => r.OrderId).Distinct().ToArray();
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => orderIds.Contains(x.Id))
            .Select(x => new { x.Id, x.TenantId, x.TableId, x.TableNameSnapshot })
            .ToListAsync(ct);
        var byOrder = orders.ToDictionary(x => x.Id);
        var liveNames = await LiveTableNamesAsync(
            legacy[0].TenantId,
            orders.Where(o => o.TableNameSnapshot is null).Select(o => o.TableId), ct);
        var result = new Dictionary<Guid, string>();
        foreach (var row in legacy)
        {
            if (!byOrder.TryGetValue(row.OrderId, out var order)) continue;
            var name = order.TableNameSnapshot
                ?? (order.TableId is { } tableId
                    && liveNames.TryGetValue(tableId, out var live) ? live : null);
            if (name is not null) result[row.Id] = name;
        }
        return result;
    }

    private async Task<string?> NotificationTableNameAsync(OrderNotification row, CancellationToken ct)
    {
        if (row.TableNameSnapshot is not null) return row.TableNameSnapshot;
        var names = await NotificationTableNamesAsync(new[] { row }, ct);
        return names.TryGetValue(row.Id, out var name) ? name : null;
    }

    private static OrderNotificationDto ToNotificationDto(
        OrderNotification row, IReadOnlyDictionary<Guid, OrderNotificationRead> callerReads,
        string? tableName = null, string? branchName = null, OrderStatus? orderStatus = null)
        => ToNotificationDto(row,
            callerReads.TryGetValue(row.Id, out var read) ? read : null, tableName, branchName,
            orderStatus);

    private static OrderNotificationDto ToNotificationDto(
        OrderNotification row, OrderNotificationRead? callerRead, string? tableName = null,
        string? branchName = null, OrderStatus? orderStatus = null)
        => new(row.Id, row.Kind, row.OrderId, row.OrderNumber, row.BranchId, row.Channel,
            row.OrderType, row.Total, row.Currency, row.CreatedAtUtc,
            callerRead is not null, callerRead?.ReadAtUtc, row.IsPossibleDuplicate,
            tableName, branchName, orderStatus);
}

/// <summary>Shared staging shape for order notifications. OrderService
/// stages inside placement/cancel transactions; the narrow
/// OrderNotificationRaiser stages cross-module raises. Keeping the row
/// construction here prevents the two paths drifting.</summary>
internal static class OrderNotificationStaging
{
    public static void Stage(
        OrdersDbContext db, Order order, OrderNotificationKind kind, DateTime createdAtUtc)
    {
        db.OrderNotifications.Add(new OrderNotification
        {
            Id = Guid.NewGuid(),
            TenantId = order.TenantId,
            Kind = kind,
            OrderId = order.Id,
            OrderNumber = order.OrderNumber,
            BranchId = order.BranchId,
            Channel = order.Channel,
            OrderType = order.OrderType,
            Total = order.Total,
            Currency = order.Currency,
            // D-126 (B-15): the duplicate flag rides the notification.
            IsPossibleDuplicate = order.IsPossibleDuplicate,
            TableNameSnapshot = order.TableNameSnapshot,
            CreatedAtUtc = createdAtUtc,
            ReadAtUtc = null,
        });
    }
}
