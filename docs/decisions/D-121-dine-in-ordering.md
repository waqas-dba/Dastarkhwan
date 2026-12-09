# D-121 — Dine-in ordering: table sessions + running bill (F5 — PRD §2.4/§6)

- **Status:** Implemented (MVP features program Round 4, 2026-12-09). Built on
  branch `feat/mvp-r4`, baseline `c562d57` (master `999ad33` + Round 1 D-118 +
  Round 2 D-119 + Round 3 D-120).
- **Closes:** the final MVP gap (F5): dine-in ordering with table sessions
  and a running bill.

## The D-004 amendment (explicit)

1. **D-004 is AMENDED.** D-004 (initial product scope) excluded dine-in
   ordering from the Orders build; the `OrderType` doc comment and the
   `BranchChannelFor` WalkIn comment recorded that exclusion in code. Under
   Waqas's 2026-12-09 MVP-gaps ruling, the exclusion is lifted: dine-in
   ordering is built in this round. `OrderType` gains `DineIn = 3` —
   APPENDED, never renumbering the existing values (the enum is
   string-stored, max 16, `"DineIn"` fits; no data migration for the enum
   itself). Both comments that cited D-004 as excluding dine-in are
   rewritten to record this amendment; WalkIn's own behaviour (Takeaway
   legs, AwaitingPickup → HandedOver) is unchanged and pinned by a
   regression test.

## Session ownership — Orders, not Store

2. **Table sessions live in Orders** (`ORD_TableSessions`, tenant-direct).
   Store's `BranchTable` states verbatim that there is no occupancy or
   reservation state in Store and there never will be — that is the Order
   module's domain. A session is ordering state (Open → BillRequested →
   Closed/Cancelled) whose entire content is orders. `StoreId`/`BranchId`/
   `TableId` on the session and on dine-in orders are plain values (the
   `Order.StoreId/BranchId` precedent — no cross-schema FK). No new
   entitlement key and no Catalog change: `StoreFeatureKeys.DineIn =
   "ordering.dine_in"` and `CatalogChannel.DineIn` already existed
   (verified in source), as did the branch `DineInEnabled` flag.
   **Catalogue-data step (platform, not code):** `ordering.dine_in` must
   be configured on plans through the Subscription CreateFeature API —
   absent ⇒ fail closed, like every key.

## The waiter-activation control (PRD §6)

3. **Sessions are staff-opened only.** The customer QR path
   (`POST /qr/table/orders`) can only ADD a DineIn order to an already
   staff-opened session for that table — a customer can never open a
   session, so a stray scan can never start a bill. This is the
   session-activation reading of PRD §2.4 ("waiter activates session,
   customer scans/orders"). Session orders use the dedicated
   `CreateSessionOrderRequest` / `PublicDineInOrderRequest`, NOT
   `CreateStaffOrderRequest`: the generic staff create rejects
   `OrderType.DineIn` outright, and `CreateOrderAsync` rejects any DineIn
   input without a session link — so no client can attach an order to a
   session (or another tenant's session) by guessing an id.
4. **The QR path is oracle-free.** The token resolves through Store's
   `ITableContextResolver.ResolveTableContextAsync` (a required
   `OrderService` constructor parameter, N-26 discipline; already
   registered by Store). Bad token ≡ unknown table ≡ no open session ≡
   BillRequested session ≡ eligibility/validator failure — all collapse to
   the one identical `orders.not_found`; only `orders.price_changed` and
   `orders.idempotency_conflict` pass through (the placement precedent:
   neither is an existence signal). The endpoint is anonymous, hand-reads
   its body under the 16 KB placement cap (malformed ⇒ the identical
   not-found), and the `/qr` prefix lands it in the stricter 20/min/IP
   partition of the shared store.public rate-limit policy.

## Session rules

5. **One live session per table.** A second open while a session is Open
   or BillRequested answers `orders.session_already_open` (409); the
   partial unique index on `(TenantId, TableId)` filtered to the two live
   statuses (the STO_Branches IsMain precedent) is the race backstop, with
   the placement-style unique-violation catch answering the same code.
6. **State reading (the design left this to be stated): orders may be
   added only while a session is Open.** BillRequested means the party has
   asked for the bill, so it blocks new orders on both planes — the staff
   add answers `orders.session_not_open` (409); the QR add collapses to
   `orders.not_found`. Request-bill is staff-only in MVP (`orders.update`);
   PRD §2.4's customer bill request is served by the waiter in person.
7. **Close rule.** Close (from Open or BillRequested, `orders.update`
   fresh) requires every session order terminal
   (Completed/Cancelled/Rejected) AND every Completed order fully settled
   (`AmountPaid − AmountRefunded ≥ Total`), else
   `orders.session_not_settled` (409). Closure records `ClosedAtUtc` +
   `ClosedByUserId`. Payments are recorded per order through the existing
   `POST /orders/{id}/payments` — no session-level payment operation, no
   split bill (PRD §8 defers split bills). Cancel requires a reason and a
   session with no orders, or all orders Cancelled/Rejected, else the same
   `orders.session_not_settled`.
8. **Running bill.** `GET /orders/table-sessions/{id}` returns the session
   with its bill: the per-order F1 snapshots (`Subtotal`, `DiscountAmount`,
   `TaxAmount`, `Total`, `AmountPaid`, `AmountRefunded`) summed over the
   session's LIVE orders — Cancelled/Rejected orders are listed with their
   status but excluded from the sums (the summary-report live/dead split).
   No recomputation: a settings change mid-sitting never moves a running
   bill. `DeliveryCharge` is structurally 0 for dine-in and is carried so
   the bill shape is the receipt shape (F2).
9. **Eligibility is single-channel** (unlike Delivery's dual leg):
   `BranchChannelFor` maps DineIn → `BranchChannel.DineIn` BEFORE the
   WhatsApp branch, and `CatalogChannelFor` maps it to
   `CatalogChannel.DineIn` — the one existing eligibility call + validator
   call then enforce entitled (`ordering.dine_in`) ∧ configured
   (`DineInEnabled`) ∧ open, and item DineIn applicability. Fulfillment
   needs no `OrderRules` change: DineIn starts at `AwaitingPickup` and
   completes via `HandedOver` ("served to the table").
10. **Waiter validation.** A supplied `WaiterUserId` at open is validated
    through the F4 membership port (`IOrdersStaffMembershipChecker`); a
    non-member answers `orders.waiter_not_member` (400) —
    `orders.rider_not_member` is deliberately NOT reused (a waiter is not
    a rider). Membership only, not a role check (the D-120 posture).
11. **Accepted MVP seam — staff open takes TableId as a plain value.**
    Orders has no by-id table read contract and none was added: staff read
    table ids from Store's own table list (`GET /store/branches/{id}/tables`),
    and session-open additionally requires the branch's DineIn eligibility
    verdict. A bogus table id therefore creates a session only that
    tenant's staff can see, for an id only they supplied — tenant-contained,
    no cross-tenant leak. The customer QR path is fully validated through
    the resolver. No dine-in notification kind was added (the design does
    not call for one; session placements notify through the existing
    NewOrder staging like every placement).

## Migration and RLS

12. **Orders migration `AddTableSessionsAndDineInOrderLink`:**
    `ORD_TableSessions` (tenant-direct, fail-closed query filter, Status
    string conversion max 16, indexes `(TenantId, BranchId, Status)` and
    `(TenantId, TableId, Status)` plus the partial unique live-session
    index); `ORD_Orders.TableSessionId`/`TableId` uuid NULL + index
    `(TenantId, TableSessionId)`. The tenant-direct RLS policy ships in the
    SAME migration (ENABLE + FORCE, Down drops the policy first):
    **forced-RLS total 46 → 47** — `RoleAndStartupTests` pins updated
    (total 46→47, orders per-schema 7→8), the no-context sweep in
    `TenantIsolationTests` 46→47 (plus an `ORD_TableSessions` cross-tenant
    row), and the RLS plan doc's classification/counts updated.
    `docs/database/sql/create-app-role.sql` needs **no change**: its grants
    are `ON ALL TABLES IN SCHEMA … orders …` and the script is re-run
    against the migrated schema at deployment; `ORD_TableSessions` is fully
    mutable, so it does not join the append-only REVOKE list.
    **Activation-day checklist item (flagged, not built):** per N-11's
    standing warning, when RLS activates the public QR path — which reads
    `ORD_TableSessions`/`ORD_Orders` under the public-plane discipline
    (IgnoreQueryFilters + explicit tenant from the resolver) — needs the
    system-scope treatment the resolvers already received. The flag remains
    off (D-033).

## Tests (house harness; executed verdict is CI)

- `CoreKit.Orders.Tests/OrdersTableSessionTests.cs` (new): staff open +
  opener recorded; second live open ⇒ `session_already_open`; waiter
  non-member ⇒ `waiter_not_member`; ineligible branch open ⇒
  `channel_not_eligible`; running bill sums two orders' F1 snapshots and
  is unmoved by a later settings change; close blocked while non-terminal
  and while terminal-but-unpaid ⇒ `session_not_settled`, then succeeds
  after per-order payment and records ClosedAtUtc + closed-by; adds to
  BillRequested/Closed ⇒ `session_not_open`; cancel with live orders ⇒
  `session_not_settled`, empty-session cancel + reason rule; foreign
  session ⇒ `orders.not_found` on get/add/close and invisible in list;
  session order with no phone anywhere ⇒ `orders.validation`; generic
  staff create cannot mint a DineIn order.
- `CoreKit.Orders.Tests/OrdersDineInPlacementTests.cs` (new): eligibility
  legs fail with `channel_not_eligible` on the DineIn channel; Catalog
  DineIn applicability failure passes through; QR add joins the
  staff-opened session with `Channel=Website`, `OrderType=DineIn`; QR with
  no open session fails oracle-free; bad token ≡ unknown table ≡
  BillRequested session (identical code, status AND message);
  `price_changed` passes through; dine-in completes via HandedOver;
  WalkIn behaviour unchanged (regression pin).
- `CoreKit.Orders.Tests/OrdersMigrationSnapshotTests.cs`: eight-table pin
  + new facet fact for the session table, the partial unique index and
  the order link columns.
- `CoreKit.PostgresSecurity.Tests`: forced count 47, orders per-schema 8,
  no-context sweep 47, `ORD_TableSessions` cross-tenant row.
- `Dastarkhwan.WebHttp.Tests/OrdersHttpTests.cs`: session routes
  anonymous ⇒ 401, owner reaches the service (unknown branch/session ⇒
  `orders.not_found`), session list answers; `/qr/table/orders` anonymous
  with bad token ≡ malformed body (identical `orders.not_found`).
- Fakes/seed: `FakeTableContextResolver` (token → context / null) added;
  `OrdersSeed` threads it into the one `OrderService` construction site.

## Review fix-ups

- **L-1 (Low) — session status re-validated inside placement.**
  `AddSessionOrderAsync` and the QR add checked `Status == Open` on a
  no-tracking read BEFORE delegating to `CreateOrderAsync`, but nothing
  re-validated the session inside the placement itself: a close or
  request-bill committed in the window between the pre-check and the
  insert could leave a live order attached to a BillRequested/Closed
  session. Fix: `CreateOrderAsync` now re-validates the session INSIDE
  the numbered-insert transaction, immediately before the order is
  added — when the creation input carries a `TableSessionId`, the
  session row is loaded `AsNoTracking` with `IgnoreQueryFilters()` plus
  an explicit `TenantId == input.TenantId` (the
  `FindByIdempotencyKeyAsync` pattern, so the staff plane and the
  ambient-tenant-less QR plane behave identically) and must have
  `Status == Open`, else the transaction rolls back and placement fails
  with `orders.session_not_open` (409) before any row is written. The
  existing pre-checks stay as the fast path; this is the backstop. The
  QR caller needed no change: its collapse already maps every failure
  except `orders.price_changed` / `orders.idempotency_conflict` to the
  identical `orders.not_found`, so `orders.session_not_open` collapses
  with the rest and the oracle discipline is preserved; the staff
  session-add path surfaces `orders.session_not_open` as before.
- **N-1 — the session-link check is now referential.** The same
  revalidation makes the link check referential rather than a bare id
  copy: the session must EXIST and belong to the order's tenant (the
  explicit tenant leg above), and its `BranchId` must equal the creation
  input's branch and — when the input carries a table — its `TableId`
  must equal the input's table; a mismatch fails with the same
  `orders.session_not_open` (and collapses identically on the QR plane).
  No new request fields were introduced.
- Tests: the flip-in-the-window is staged honestly through a new
  `FakeCatalogOrderValidator.OnValidate` hook, which `CreateOrderAsync`
  invokes mid-placement (after the caller's pre-check, before the
  insert): the hook commits the session's flip to `BillRequested`
  through the context, modelling the concurrent actor. The staff-plane
  pin (`OrdersTableSessionTests.Add_SessionFlipsToBillRequestedDuringPlacement_IsRejectedByTheInPlacementBackstop`)
  asserts `orders.session_not_open` (409) and that no order exists on
  the session afterwards; the QR-plane pin
  (`OrdersDineInPlacementTests.QrOrder_SessionFlipsToBillRequestedDuringPlacement_CollapsesToNotFoundAndCreatesNoOrder`)
  asserts the identical `orders.not_found` and likewise no order.
  Without the backstop both placements succeed, so the tests pin the
  fix rather than the pre-checks.
