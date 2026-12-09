# D-130 — Reporting definitions (A-04)

- **Status:** Implemented (A build program Round 1, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
- **Baseline:** `0f3bd5b` (B fix program final head, CI #449 green).
  Closes A-04 of the Missing-Functionalities review (PRD §12). Format
  follows D-118..D-128.

1. **Shape.** Reporting is five grouped read operations beside the
   existing range summary — `GET /orders/reports/daily`,
   `/branches`, `/payment-methods`, `/top-products`,
   `/staff-activity`, all under `orders.view` (endpoint filter plus
   the in-layer guard, the summary's own pattern) — implemented in a
   new partial file `OrderService.Reporting.cs`. The summary endpoint
   and its DTO are unchanged. All measures reuse the summary's
   definitions exactly (Completed-only sales; collected =
   AmountPaid − AmountRefunded over live orders; cancelled/rejected
   money visible only in the held/refunded figures), so every report
   reconciles with the summary over the same range — pinned by a
   reconciliation test. All aggregation is DB-side
   GroupBy/SumAsync/CountAsync (D-115, N-22); the only in-memory
   steps are the two-row payment-method zero-fill and the
   staff-activity merge over at most the tenant's staff count.
2. **Daily bucketing is UTC.** The daily series is bucketed by UTC
   date of `CreatedAtUtc`. This matches the module's existing date
   semantics — the summary's range is UTC and the order-number
   business date is already UTC with branch-local dating recorded as
   a later refinement in `AllocateOrderNumberAsync`. Branch-local day
   bucketing is deferred until a Store timezone port exists for
   Orders; it is a presentation refinement, not a correctness gap,
   and must not be improvised per-endpoint. The series is sparse
   (days without orders are absent; the client zero-fills).
3. **Payment-method totals bucket by payment date.** Cash-vs-digital
   totals aggregate **payment rows by the day the money moved**
   (`OrderPayment.CreatedAtUtc`), unlike the order-date-based
   summary. This is the day-end cash-reconciliation question ("what
   came in today, how"), and the DTO documents it. "Digital" is
   `BankTransferManual`, the only non-cash method in the MVP (no
   gateway exists; C-02). Both enum members are always present,
   zero-filled. The branch leg rides the parent order (the
   child-via-parent correlation), as do the item and history legs —
   those tables carry no tenant filter of their own, so the
   correlated parent predicate is also their tenant scoping.
4. **Top products.** Ranked over the live order set
   (Cancelled/Rejected excluded) by quantity sold, then revenue,
   then product name, from the item snapshots — no Catalog read
   (D-006). Grouping carries the snapshot name beside the item id, so
   an item renamed mid-range appears as two rows: the snapshot is
   the truth of what was sold under that name. Limit defaults to 10,
   clamped to [1, 50].
5. **Staff activity.** Reports user ids and counts/amounts from
   already-recorded actor facts: orders by `CreatedByUserId`;
   completions from the history stream's **Status** rows into
   Completed by staff actors (the B-05 `Kind` discriminator leg —
   fulfillment rows carry the order's unchanged status as ToStatus,
   so the Kind filter is what keeps this a lifecycle count);
   payments by `RecordedByUserId`, split Paid/Refunded; deliveries
   by the CURRENT `AssignedRiderUserId` (a snapshot of who holds
   deliveries placed in the range, labelled as such in the DTO);
   sessions by `WaiterUserId`. Orders does not resolve display names
   (Identity owns them — the D-119 boundary). Branch comparison
   likewise returns branch ids only.
6. **Range guard.** Report ranges are capped at 366 days: an inverted
   range or a longer span answers `orders.validation` (400) on all
   five operations — grouped reports are the first
   unbounded-by-paging reads in the module. `GetOrderSummaryAsync`
   is deliberately NOT retro-fitted with the cap (known asymmetry,
   recorded for a future round).
7. **Unpaid bills + export.** No new list or export endpoint: the
   unpaid-bills need is met by an appended optional `PaymentStatus`
   member on `OrderListQuery` and one `Where` leg in the shared
   `ApplyListFilters`, bound as the `paymentStatus` query parameter
   on `GET /orders/`. Because B-19's `GET /orders/export.csv` runs
   over the same `ApplyListFilters` predicates (verified against the
   landed `ExportOrdersCsvAsync`), the export inherits the filter —
   its route binds the same parameter too. No report-level export
   endpoint is built in this item; report CSV follows the B-19
   writer pattern when a client needs it.
8. **No schema change.** No new tables, columns, indexes, migration,
   permissions or error codes; RLS total unchanged (49). The grouped
   queries ride the existing `(TenantId, BranchId, CreatedAtUtc)` /
   `(TenantId, OrderStatus, CreatedAtUtc)` and `(OrderId)` indexes,
   proportionate at MVP volumes; a composite `(TenantId, CreatedAtUtc)`
   index is deliberately not added (smallest build; revisit only on
   measured slowness). Branch scoping is the tenant filter plus the
   optional `branchId` argument, identical to the summary — if A-07
   (branch-scoped assignments) lands later, the five operations must
   additionally intersect the caller's assigned branches; no such
   mechanism exists yet and none is invented here.

## Verification

- `CoreKit.Orders.Tests/OrdersReportingTests.cs` — 15 facts: daily
  grouping by UTC day; daily↔summary reconciliation; dead orders in
  totals only; two-branch comparison; payment-method grouping with a
  refund netted; payment-date (not order-date) bucketing; the branch
  filter via the parent order; top-products ranking over live orders
  with the cancelled order excluded; revenue tie-break; limit
  clamping; per-actor staff activity with a second actor separate;
  rider-assignment and waiter-session counts; the unpaid-bills filter
  and its composition with the status filter; inverted and >366-day
  ranges answering `orders.validation` on all five operations (and
  exactly-366 accepted); `orders.view` denied → `orders.forbidden`
  on all five and the empty page on the list.
- `Dastarkhwan.WebHttp.Tests/OrdersHttpTests.cs` — +3 facts: the five
  report routes answer for the owner (JSON arrays) and reject
  anonymous callers with 401, with the range guard riding through
  HTTP as `orders.validation`; `paymentStatus` passes through on
  `GET /orders/`; a report route without a tenant scope is refused
  by the Access filter.
## Addendum — Round 3 pre-step (2026-12-09)

- **WebHttp fixture change (R1, recorded late).** R1's HTTP facts needed
  a no-tenant caller for the report routes; the shared
  `RegisterVerifyLoginNoTenantAsync` helper in
  `Dastarkhwan.WebHttp.Tests/OrdersHttpTests.cs` gives each caller its
  own identity, and the `"reports"` caller got its own mobile
  **03001110011** — because mobile is a unique LOGIN identifier
  (D-044), reusing another caller's number makes the registration fail
  validation. (The `"customers"` caller added in R2 took 03001110012
  for the same reason.) No production code changed; this records the
  fixture fact where a future reader of the R1 diff will look for it.
- **Verification wording made true (L1).** The Verification section
  above claims inverted and >366-day ranges answer
  `orders.validation` on all five operations; as landed in R1 the
  >366-day leg asserted only daily + top-products (the inverted leg
  did cover all five). The range-guard fact now asserts the >366-day
  case on all five operations, so the claim stands as written.
- **Two further R1-review pins (L2, L4)** landed with this addendum: a
  staff-activity test proving a `Kind = Fulfillment` history row whose
  `ToStatus` is Completed never counts as a completion (the Kind leg
  in §5 is load-bearing), and a deterministic customer-cancel race
  test (staff confirm landing first → `orders.invalid_transition`, no
  Customer cancel history row, no duplicate notification).

- **EF translation (§A-04.7 of the design):** the payment-method,
  staff-money, staff-history, top-products and daily query shapes
  were replicated verbatim against the Npgsql provider in a scratch
  program and their `ToQueryString()` output inspected: every leg is
  a single SQL statement; the child-via-parent legs render as
  `EXISTS (SELECT 1 FROM orders."ORD_Orders" …)` with the tenant
  filter parameter applied; the daily leg buckets with
  `date_trunc('day', …, 'UTC')`. No client evaluation anywhere.
