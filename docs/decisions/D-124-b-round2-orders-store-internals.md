# D-124 — B-fix program Round 2: discount approval tier, dine-in session discounts, fulfillment audit, per-user notification reads (B-03…B-06)

- **Status:** Implemented (B-fix program Round 2, 2026-12-09). Built on
  branch `bfix-work`, baseline `be86915`. Owner authorization: Waqas,
  2026-12-09 12:52 PKT — "solve the b".
- **Closes:** findings B-03, B-04, B-05, B-06 of the missing-functionalities
  review (`Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
  Executed exactly to the review's four-part specs and recorded design
  defaults; no redesign, no scope expansion. (Round 1 — B-01/B-02, Catalog
  contracts/public placement + role templates — is a separate tree; the
  coordinator integrates.)

## B-03 — Discount approval tier (`discounts.approve` enforced)

1. **One new store setting.** `Store.DiscountApprovalThresholdPercent`
   (nullable `numeric(5,2)`; null = no approval tier, the default, which
   preserves the pre-B-03 behaviour for every existing tenant). It lives
   on the STORE beside the tax rate (one business = one discount policy)
   and changes only through a dedicated guarded operation —
   `PUT /store/discount-threshold` (`UpdateStoreDiscountThresholdRequest`),
   mirroring the tax operation exactly (STR-SEC-008): fresh `store.manage`
   guard, T-3, validation 0–100 with at most two decimal places (reject,
   never round; null clears the tier), no-change shortcut, one audit row
   per change (`store.discount_threshold_updated`). Store migration
   `AddStoreDiscountApprovalThreshold`.
2. **Cross-module read = the existing port.** `BranchOrderingSettingsDto`
   gains the threshold (appended optional), resolved inside
   `StoreResolver` from the parent store in the same probe as the tax
   rate. Orders never touches Store's DbContext.
3. **Enforcement in the one discount guard.** In
   `OrderService.CreateOrderAsync`, after the discount is computed: if a
   threshold is configured and the discount's effective percentage of the
   subtotal EXCEEDS it, the caller must also hold `discounts.approve`
   (fresh check; system calls bypass, per the guard discipline) — else
   `orders.discount_approval_required` (403) and nothing is created.
   Percent discounts compare directly; fixed amounts compare as their
   percentage of the subtotal. "Exceeds" is strict: a discount exactly at
   the threshold needs no approval. Because the check sits in the shared
   creation funnel, generic staff placement and the B-04 session adds
   inherit it; the public/QR planes carry no discount and never reach it.
   `OrdersPermissionNames.DiscountsApprove` names the pre-existing
   permission (registered in Web composition, held by the Manager
   template) — D-118 §7's "flagged for a future owner ruling" is resolved
   by the review's design default.
4. **Snapshot.** The threshold in effect at placement and whether the
   approval tier was exercised are frozen on the order
   (`DiscountApprovalThresholdPercent`, `DiscountApprovalExercised`) and
   projected on `OrderDetailDto` (appended). A later threshold change
   never rewrites a placed order. The threshold is server-derived, so —
   like tax and fee — it is NOT part of the idempotency fingerprint.

## B-04 — Discounts on dine-in session orders

5. **Staff request only.** `CreateSessionOrderRequest` gains the same
   optional discount triplet as `CreateStaffOrderRequest`
   (type/value/reason, appended). `PublicDineInOrderRequest` is unchanged:
   it carries no discount fields, so a customer scanning the table QR can
   never self-discount (the D-118 rule).
6. **Same funnel, same guards.** `AddSessionOrderAsync` fresh-checks
   `orders.discount` when a discount is present (exactly as generic
   placement) and threads the triplet into the shared `CreateOrderAsync`,
   so D-118 shape validation, the B-03 approval tier and the money
   snapshot all apply unchanged. The discount is per session-ORDER (per
   placement), not per session — the running bill sums each order's own
   snapshot.

## B-05 — Fulfillment audit

7. **One history stream.** `AdvanceFulfillmentAsync` now writes a history
   row in the same save as every fulfillment move (dispatch, delivered,
   failed delivery, handover, retry), reusing `ORD_OrderStatusHistory`
   with a kind discriminator (`Kind`: `Status` | `Fulfillment`,
   string-stored; pre-B-05 rows default to `Status`) plus nullable
   `FromFulfillmentStatus`/`ToFulfillmentStatus` columns. On a fulfillment
   entry, `FromStatus`/`ToStatus` carry the order's unchanged status
   (fulfillment advances only from Ready). One interleaved timeline, not
   two — staff read one stream, ordered by time. Orders migration
   `AddDiscountApprovalFulfillmentHistoryAndNotificationReads` (shared
   with B-03/B-06); the history table already carries an RLS policy, so
   the RLS total does not move for B-05.
8. **Reason + timestamps.** `AdvanceFulfillmentRequest` gains an optional
   `Reason` (appended, ≤ 500 chars) recorded on the entry — a failed
   delivery carries its reason there. `OrderDetailDto` projects the
   fulfillment entries (history DTO gains `Kind` + the fulfillment move,
   appended) and the dispatch/delivery timestamps
   (`DispatchedAtUtc`/`DeliveredAtUtc`, appended), derived from the LATEST
   fulfillment entry into each state — so a re-dispatch after a failed
   delivery reports the retry's dispatch time. No new timestamp columns
   on the order: the history stream is the proof, the projection is a
   read convenience over it.

## B-06 — Per-user notification read state

9. **New reads table.** `ORD_OrderNotificationReads (NotificationId,
   UserId, ReadAtUtc)` with composite key (NotificationId, UserId) —
   child-via-parent classification (no TenantId of its own; reached
   through the tenant-filtered notification), FK to
   `ORD_OrderNotifications` with cascade delete. Its migration ships its
   RLS policy in the same migration (the module-owns-its-policies rule,
   EXISTS-over-parent template over `ORD_OrderNotifications`): the
   forced-RLS total moves 47 → 48, and the PostgresSecurity pin is
   updated to match.
10. **Caller-relative reads.** Mark-read inserts the caller's read row
    (idempotent — the composite key plus a check-first read; a lost
    insert race re-reads the winner's row and answers success). The
    unread count counts notifications with no read row FOR THE CALLER;
    the list projects `IsRead`/`ReadAtUtc` from the caller's rows only.
    Two staff members now hold independent badges over the same
    tenant/branch-visible notification set — visibility is unchanged
    (every `orders.view` holder sees every notification); only read state
    is personal. The D-119 tenant-wide `ReadAtUtc` column is no longer
    written or read; it is kept on the row so the D-119 schema is not
    rewritten (a future cleanup may drop it).
11. **Recorded parallel.** Subscription's TenantAlert inbox (D-044) has
    the same shared-read-state shape. Per the review's scope, B-06 fixes
    Orders only; the Subscription parallel is recorded here for a future
    round, not built.

## Schema summary

- Store migration `AddStoreDiscountApprovalThreshold`:
  `STO_Stores.DiscountApprovalThresholdPercent` numeric(5,2) NULL.
- Orders migration `AddDiscountApprovalFulfillmentHistoryAndNotificationReads`:
  `ORD_Orders.DiscountApprovalThresholdPercent` numeric(5,2) NULL +
  `DiscountApprovalExercised` boolean NOT NULL default false;
  `ORD_OrderStatusHistory.Kind` varchar(16) NOT NULL default `'Status'` +
  `FromFulfillmentStatus`/`ToFulfillmentStatus` varchar(24) NULL;
  new table `ORD_OrderNotificationReads` (composite PK, FK cascade) with
  its tenant-isolation RLS policy (forced-RLS total 47 → 48).
