# D-126 — Dine-in / QR plane completion: public bill, waiter reassignment, session expiry, detection-lite (B-12..B-15)

- **Status:** Implemented (B-fix program Round 4, 2026-12-09). Built on
  branch `bfix-work`, baseline `be86915`.
- **Closes:** B-12, B-13, B-14, B-15 of the Missing-Functionalities Review
  (2026-12-09) — the residual holes in the D-121 dine-in build.

## B-12 — the customer can see their own running bill

1. **`POST /qr/table/bill`** (anonymous, `/qr` 20/min/IP partition of the
   shared store.public policy, no-store): the table QR token travels in
   the POST body, read by hand under the 4 KB status-lookup cap; a
   malformed/oversized body IS the one identical `orders.not_found`.
2. **Service:** `IOrderPublicService.GetPublicTableSessionBillAsync`
   resolves the token through Store's `ITableContextResolver` (oracle-free)
   and composes the bill for the token's currently-live session (Open or
   BillRequested) through the SAME `BuildBillAsync` the staff read uses —
   same frozen F1 snapshots, same live/dead split — so public totals
   always match staff totals. Bad token ≡ unknown table ≡ no session ≡
   closed/cancelled/expired session: the identical `orders.not_found`
   (code, message, 404).
3. **Projection:** `PublicTableSessionBillDto` is id-free (the
   `PublicOrderReceiptDto` discipline): per-order number/status/money
   lines and the session totals; no session/table/branch ids, no phone.
   Read-only — the public plane never changes session state beyond the
   B-14 lazy-expiry evaluation. Customer request-bill stays staff-only
   (the C-11 recorded substitution is unchanged).

## B-13 — waiter reassignment

4. **`POST /orders/table-sessions/{sessionId}/assign-waiter`**
   (`orders.update`, fresh; service re-checks in-layer) onto
   `ITableSessionService.AssignSessionWaiterAsync`, the session counterpart
   of the D-120 rider assignment. The open-time membership validation is
   reused verbatim — same F4 membership port, same
   `orders.waiter_not_member` (400) shape; membership only, not a role
   check. A null `WaiterUserId` unassigns.
5. **State rule (recorded default):** reassignment is allowed only while
   the session is Open or BillRequested; any other state (including a
   session this touch just expired under B-14) answers
   `orders.invalid_transition` (409).
6. **Audit** follows the session/rider pattern: the assignment (waiter,
   timestamp, assigning actor) is recorded on the session row
   (`WaiterAssignedAtUtc` / `WaiterAssignedByUserId`, also stamped at open
   when a waiter is named there); unassignment clears all three together.

## B-14 — session auto-expiry; QR tokens stay manual-rotation

7. **Setting:** the branch's session lifetime lives in Store beside the
   other branch ordering settings — `STO_Branches.TableSessionLifetimeHours`
   (default **12**), written only through the dedicated operation
   `PUT /store/branches/{branchId}/session-settings`
   (`UpdateBranchSessionSettingsRequest`, fresh `store.manage`, Closed
   branch frozen, no-change = no save/no audit, range 1–720 hours) and
   read by Orders through `IBranchOrderingSettingsReader`
   (`BranchOrderingSettingsDto` gains the value, appended).
8. **Snapshot:** at open, Orders sets `TableSession.ExpiresAtUtc =
   opened + lifetime`. A later settings change never moves a live
   session. Sessions opened before this field existed carry null and
   never expire.
9. **Lazy evaluation only — no new worker.** A live (Open/BillRequested)
   session past its expiry is auto-cancelled with the system reason
   `"Session expired."` on its next touch: staff get/list/add/
   request-bill/close/cancel/assign-waiter, session open for the same
   table (which first expires that table's stale sessions), and both QR
   paths (placement collapses to `orders.not_found`; the B-12 bill
   likewise). The placement transaction's in-flight backstop also treats
   a past-expiry session as not open. Expiry frees the table (the partial
   unique live index no longer sees the row) and touches nothing else:
   **unsettled orders on an expired session remain payable and visible
   staff-side** — payments and transitions are per-order and never
   consult the session.
10. **QR token expiry stays manual-rotation (recorded):** printed table
    QRs must not die on a timer; rotation/revocation (ST-08) remain the
    only token lifetime controls. No `expir*` field is added to
    `BranchTableQr`.

## B-15 — detection-lite (PRD §6: flag for review, not auto-fraud)

11. **Soft duplicate flag:** placement computes a duplicate hash
    (SHA-256, the idempotency fingerprint's hashing discipline) over the
    narrower canonical string — branch + normalized phone + the
    order-insensitive line set — and probes for an identical hash from
    the same branch+phone inside a **10-minute window**. A hit sets
    `Order.IsPossibleDuplicate`, visible on the staff order detail and
    riding the NewOrder notification (`OrderNotification.IsPossibleDuplicate`
    → `OrderNotificationDto`). **Placement is never refused for it.** An
    idempotent replay returns before the probe and is never flagged. The
    full flag-for-review queue remains A-09; this is its first slice.
12. **Failed-QR attempt counter:** `STO_BranchTableQrs.FailedAttemptCount`
    (+ `LastFailedAttemptAtUtc`) is incremented inside
    `StoreResolver.ResolveTableContextAsync` on every failure path where
    the presented token's hash matched a row (revoked, inactive chain,
    tenant inactive, not entitled…). Malformed and unknown tokens match
    no row and are counted nowhere — attributing them would require
    attacker-steered rows. The increment is best-effort (a counter write
    failure never changes the answer) and the answer never changes:
    failures still collapse to the identical null, no new oracle. Staff
    see the count on the Store table read
    (`BranchTableDto.FailedQrAttemptCount`, summed over the table's QR
    rows — probing a rotated-away code counts too). Per-IP attribution is
    not recorded: the resolver is a module-internal contract with no
    request context, and the 20/min/IP rate-limit partition already
    bounds per-IP probing (recorded limitation, not an oversight).

## Migrations

13. **Orders `AddSessionExpiryWaiterAuditAndDuplicateDetection`:**
    `ORD_TableSessions.ExpiresAtUtc` / `WaiterAssignedAtUtc` /
    `WaiterAssignedByUserId`; `ORD_Orders.IsPossibleDuplicate` (default
    false) / `DuplicateLineHash` (64, nullable) + index
    `(TenantId, BranchId, DuplicateLineHash, CreatedAtUtc)`;
    `ORD_OrderNotifications.IsPossibleDuplicate` (default false). No new
    table — the forced-RLS total stays **47** and no RLS pin moves.
14. **Store `AddSessionLifetimeAndQrFailedAttempts`:**
    `STO_Branches.TableSessionLifetimeHours` (default 12);
    `STO_BranchTableQrs.FailedAttemptCount` (default 0) /
    `LastFailedAttemptAtUtc`. No new table — RLS total unchanged.

## Tests

- `CoreKit.Orders.Tests/OrdersDineInRound4Tests.cs` (new): public bill
  matches staff totals and carries no ids; bad token ≡ no session ≡
  closed session (identical failure); waiter reassign mid-service +
  audit fields; non-member refused; closed session refused; expiry —
  open sets ExpiresAtUtc from the configured lifetime, a past-expiry
  session auto-cancels with the system reason on next touch and frees
  the table, its unsettled order stays payable/visible, an unexpired
  session is unaffected, QR placement/bill on an expired session
  collapse; duplicate — identical order inside the window is flagged on
  detail + notification and still placed, a different line set is not
  flagged, an order outside the window is not flagged.
- `CoreKit.Store.Tests/StoreSessionSettingsAndQrAttemptsTests.cs` (new):
  session-settings update + validation + no-change shortcut; resolver
  failure against a revoked token increments the counter (twice = 2) and
  still answers null; unknown token counts nowhere; the table read
  surfaces the count.
- `OrdersMigrationSnapshotTests` / Store snapshot pins updated for the
  new columns and the Orders duplicate index.
