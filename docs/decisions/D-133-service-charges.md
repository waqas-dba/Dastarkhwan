# D-133 — Service charges (A-05)

- **Status:** Implemented (A build program Round 4, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
- **Baseline:** `ab884ee` (A build program Round 3 head). Closes A-05
  of the Missing-Functionalities review (PRD §8). Format follows
  D-118..D-132. Design: `~/workspace/abuild-design/D2-service-charges.md`
  in full; this record adjusts its draft decision text (§4) to landed
  reality where the B fix program and Rounds 1–3 had moved the ground.

1. **Home = store.** `Store.ServiceChargeRatePercent` (numeric(5,2),
   percent 0–100, default 0 = no service charge configured). One
   business = one service-charge policy, the D-118 tax-home argument
   verbatim; not per branch (the per-branch delivery fee is the
   exception, because dispatch is per branch — service is not
   dispatched). Store migration `AddStoreServiceChargeRate`
   (`20261209112115`): `STO_Stores.ServiceChargeRatePercent`
   numeric(5,2) NOT NULL default 0; Down drops it.
2. **Percent only.** The store configures a percentage rate, mirroring
   tax end-to-end. A flat per-order service charge is deferred — PRD
   §8 is silent on shape; percent is the dominant restaurant practice
   for a service charge, it scales without re-configuration, and a
   second shape would double the setting's validation/snapshot
   surface for a case no owner has asked for. A store that wants "no
   charge" sets 0 (the default); there is no separate enable flag —
   0 *is* off, as with tax.
3. **Write discipline (STR-SEC-008).** Dedicated operation only —
   `PUT /store/service-charge` (`UpdateStoreServiceChargeRequest`,
   `StoreService.ServiceCharge.cs`, a structural copy of the tax
   operation) — never on the full-replace profile record. Fresh
   `store.manage`, T-3, validation 0–100 / ≤2dp / reject-never-round
   (D-100), no-change shortcut, one audit row per change
   (`store.service_charge_updated`). No new GET (the rate reads back
   on `StoreDto`, appended after B-03's
   `DiscountApprovalThresholdPercent`, the last field on the landing
   tip); NOT on the public profile. **No new permission, no
   entitlement key** — the launch data pack needs no new row.
4. **Base = discounted subtotal, same base as tax.**
   `ServiceChargeAmount = Round((Subtotal − DiscountAmount) ×
   ServiceChargeRatePercent / 100, 2, AwayFromZero)`, computed in the
   one totals block in `OrderService.CreateOrderAsync`, immediately
   after the tax computation. The B-03 interaction was re-verified on
   this tip: B-03's approval tier reads the SAME final `discountAmount`
   variable the totals block derives (percent/fixed switch, unchanged)
   and only gates it — so §4's base is the landed `discountAmount`,
   whatever produced it, exactly as designed. The funnel claim was
   also re-confirmed: all four placement callers on this tip (staff,
   public, staff session-add, QR session-add) route through the one
   `CreateOrderAsync`, so no caller changed.
5. **The service charge is NOT taxed, and it does not enter the tax
   base.** Tax stays exactly as D-118 defined it, on the discounted
   subtotal alone: (a) D-118's tax base is a settled, verified
   decision — widening it would change the tax owed on every existing
   store's orders the moment a service charge is switched on; (b) the
   delivery fee already establishes the precedent that a non-goods
   term sits outside the tax base; (c) where a tenant's tax advisor
   requires tax-on-service-charge, that is a distinct owner-visible
   ruling to record then. The two percentage terms are **parallel,
   not stacked**: both computed on `taxableBase = Subtotal −
   DiscountAmount`, neither computed on the other. Pinned by an
   explicit negative test (tax == Round(900 × 16%) = 144.00, not
   Round(945 × 16%) = 151.20).
6. **The formula.** `Total = (Subtotal − DiscountAmount) + TaxAmount +
   ServiceChargeAmount + DeliveryFee`, DeliveryFee only for Delivery
   orders, in the PRD §8 invoice order. The service-charge Round is
   the module's **third** rounding point; the totals-block comment
   says so. Server-derived → NOT in the idempotency fingerprint
   (D-118 §10 precedent); `ExpectedTotal` compares against the full
   new total (pinned: an ExpectedTotal excluding the charge 409s
   `orders.price_changed`, one including it succeeds).
7. **Snapshots.** `ServiceChargeRatePercent` + `ServiceChargeAmount`
   frozen on the order at placement (Orders migration
   `AddOrderServiceChargeSnapshots` (`20261209112156`): both numeric
   NOT NULL default 0 — (5,2) and (18,2)); later rate changes never
   rewrite a placed order; the running bill and both receipts project
   the snapshots and never recompute (D-119/D-121 discipline).
8. **Cross-module read = the existing port.** The rate rides
   `BranchOrderingSettingsDto` (appended, defaulted `= 0m`) from
   `IBranchOrderingSettingsReader`, resolved inside `StoreResolver`
   from the parent store row in the SAME probe that reads the tax
   rate (the probe's select was extended — one probe, not two);
   Orders fails closed on a null settings answer as today.
9. **Applies to every order type and channel** — Delivery, Takeaway,
   WalkIn and DineIn, staff/public/WhatsApp/QR — because it is
   computed in the one creation funnel. Unlike the delivery fee it is
   not Delivery-only: a service charge is for service received, and
   dine-in is its most typical case. Session orders carry it per
   order, and the running bill sums it over live orders only.
10. **Projections (the §5 site table, re-verified on this tip — 7
    sites, count unchanged).** (1) the totals block; (2) the
    ExpectedTotal check (no code change, pinned by test); (3)
    `ProjectDetail` → `OrderDetailDto` (both fields inserted after
    `TaxAmount`); (4) `GetReceiptAsync` → `OrderReceiptDto` (both
    fields after `TaxAmount`; the DTO doc identity updated); (5)
    `GetPublicReceiptAsync` → `PublicOrderReceiptDto` (both fields
    after `TaxAmount`); (6) `BuildBillAsync` → `TableSessionBillOrderDto`
    + `TableSessionBillDto` (amount only, appended defaulted, live-only
    sum); (7) `GetOrderSummaryAsync` → `OrderSummaryReportDto`
    (`ServiceChargeAmountTotal = 0m` appended, DB-side SumAsync over
    Completed only; the reconciliation identity is now `SalesTotal ==
    SubtotalTotal − DiscountAmountTotal + TaxAmountTotal +
    ServiceChargeAmountTotal + DeliveryChargeTotal`, in the DTO doc,
    the service comment and a numeric test). **Site 6b (found at code
    time, per the design's §7.4 rule):** B-12's public session bill
    (`PublicTableSessionBillOrderDto` / `PublicTableSessionBillDto`)
    is a post-design projection of the same bill — it carries the SC
    amount too (appended defaulted on both), so the customer's bill
    reconciles with the staff bill exactly, as its own doc promises.
    Verified non-sites untouched: payment recording, refund path,
    cancel/reject guard, session settle check, public status DTO,
    list DTO, kitchen DTO, notification DTO/creation, and the B-19
    CSV export (carries Total only).
11. **A-04 reporting consistency (decided on landed shape).** R1's
    reporting DTOs were checked first: `DailySalesDto` and
    `BranchSalesDto` carry NO tax breakout at all (their measure set
    is SalesTotal / CollectedAmount / OutstandingAmount only), so —
    consistency with the landed shape governing — NO service-charge
    measure was added to either. The summary (site 7) is the one
    reporting surface with money breakouts, and it gained the SC
    total. Payment-method totals, top-products and staff-activity
    carry no SC measure (payment rows / item snapshots / actor facts
    — not order-total breakouts).
12. **Schema / RLS.** Two column-only migrations (above), scaffolded
    with EF tooling against this tip's snapshots (Store snapshot
    already carried B-03's threshold + B-07's payment methods; Orders
    snapshot carried B-03..B-06 + R1/R2 changes) — never hand-written
    deltas. **No new tables, so the RLS total stays 51**; the
    PostgresSecurity 51 pins pass unchanged.
13. **Deferred, explicitly:** flat-amount service charge; per-branch
    rates; per-order-type rates; per-order waiver/opt-out (a 100%
    discount is the waiver path — it zeroes the SC base); tax-on-
    service-charge. None is in PRD §8; each needs its own
    owner-visible ruling if wanted.

## Verification

- `CoreKit.Store.Tests` — **339/339 executed green** (baseline 328;
  +11 in new `StoreServiceChargeTests.cs`: set/read-back with exactly
  one audit row, zero-from-configured as a real audited change, the
  100 boundary, the rejection theory (100.01 / −0.01 / 5.005 →
  `store.validation`, nothing saved), no-change → no audit row, the
  fresh-`store.manage` guard, the T-3 suspended-tenant block, the
  resolver returning both rates from the one store probe + null for
  unknown tenant/branch, and the migration-snapshot facets of the new
  column in snapshot and live models).
- `CoreKit.Orders.Tests` — **276/276 executed green** (baseline 263;
  +13: 12 in new `OrdersServiceChargeTests.cs` — composition
  1000@5% → 50.00/1050; discounted base 1000 −10% with SC 5% + tax
  16% → SC 45.00, tax 144.00, total 1089; the NOT-taxed negative pin;
  half-cent rounding 333.33×5% → 16.67; zero-default back-compat
  total; snapshot freeze under fake-reader mutation; delivery
  stacking; takeaway SC-without-fee; ExpectedTotal excluding SC →
  409 `orders.price_changed`, including → success; staff + public
  receipts projecting both fields with the receipt identity holding;
  the discounted dine-in session order (B-04 interaction) carrying
  the charge with the running bill summing live orders only; the
  summary's Completed-only `ServiceChargeAmountTotal` with the full
  reconciliation identity — plus the migration-snapshot facet
  extension in `OrdersMigrationSnapshotTests.cs`, and +1 from the
  pre-step's two-customer erasure fact).
- `CoreKit.PostgresSecurity.Tests` — **35/35 via the local skip
  path** (no PostgreSQL reachable in the sandbox); the 51 pins are
  unchanged in source and execute for real in CI.
- `CoreKit.Architecture.Tests` — **168/168 executed green**
  (baseline 168; no new pins needed — Contracts/Integration changes
  only).
- `Dastarkhwan.WebHttp.Tests` — **50/50 executed green** (baseline
  50, unchanged; the new `/store/service-charge` route breaks no
  surface pin).
- `dotnet ef migrations has-pending-model-changes` — clean for both
  Store and Orders.
- Pre-step (R2-review leftovers, landed in the same push): **P1** —
  the `TenantIsolationTests.cs` 51-count comment was verified
  byte-level on this tip and already carries clean em-dashes (zero
  U+FFFD in the tracked tree); no edit was needed or made, the
  assertion untouched. **P2** — the two-customer erasure fact above.
  **P3** — the D-131 addendum recording that the landed list-search
  rebasing also handles a bare `3…` prefix.

## Addendum (2026-12-09, R4 review F-1/F-2)

- §10's classification of the B-19 CSV export as a verified non-site
  was wrong: its premise — the export "carries Total only" — is
  false. The export (`OrderService.PlatformReads.cs`,
  `ExportOrdersCsvAsync`) carries the full money breakout set
  (Subtotal, DiscountAmount, TaxAmount, DeliveryCharge, Total), so
  an exported row for an order with a service charge did not
  reconcile. The export is **site 7b**: `ServiceChargeAmount` now
  sits in the projection, the header and the row as a sibling of
  `TaxAmount`, the pattern of every other A-05 site. The sibling-rule
  sweep in §10 stands corrected accordingly; the remaining verified
  non-sites are unaffected. Pinned by
  `Export_row_reconciles_with_a_service_charge_configured` in
  `OrdersExportTests.cs` (subtotal 1000 − 10% discount, tax 16%,
  service charge 5% → the exported row satisfies Subtotal −
  DiscountAmount + TaxAmount + ServiceChargeAmount + DeliveryCharge
  == Total).
- F-2: the pre-A-05 totals comment above `GetOrderSummaryAsync`
  stated the D-118 identity without `ServiceChargeAmountTotal`,
  contradicting the D-133 comment directly beneath it; the stale
  line now states the corrected identity (five breakouts).
