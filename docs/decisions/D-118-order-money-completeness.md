# D-118 — Order money completeness: branch delivery fee, store tax, order-level discount (F1 / N-06)

- **Status:** Implemented (MVP features program Round 1, 2026-12-09). Built on
  branch `feat/mvp-features-2026-12-09`, baseline `999ad33`.
- **Closes:** the money-completeness half of deep-review finding N-06 (order
  delivery charges + order-level discounts + tax). Catalog promo/combo engine
  remains out of scope, per the 2026-12-09 MVP gaps ruling.

## Decisions (design defaults, recorded for owner visibility)

1. **Delivery fee home = branch.** Flat per-order fee on `StoreBranch`
   (`DeliveryFeeAmount`, numeric(18,2), default 0 = free delivery). Delivery
   is dispatched per branch; a store-level fee could not differ between a
   city-centre and a suburban branch.
2. **Tax rate home = store.** `Store.TaxRatePercent` (numeric(5,2), percent
   0–100, default 0 = no tax configured). One business = one tax
   registration/rate; per-branch tax would invite contradictory rates for
   one legal business.
3. **Settings write discipline (STR-SEC-008).** Both settings change only
   through dedicated operations — `PUT /store/tax`
   (`UpdateStoreTaxRequest`) and
   `PUT /store/branches/{id}/delivery-settings`
   (`UpdateBranchDeliverySettingsRequest`) — never through the full-replace
   profile/branch requests. Fresh `store.manage` guard, T-3, Closed-branch
   freeze (branch op), no-change shortcut, one audit row per change
   (`store.tax_updated`, `branch.delivery_settings_updated`).
4. **The delivery radius rides the same Store migration.** `StoreBranch.
   DeliveryRadiusKm` (numeric(8,2), nullable, null = unrestricted) and the
   branch lat/lng consumption land in the F1 Store migration
   `AddStoreTaxAndBranchDeliverySettings`, written by the same
   delivery-settings operation, so F4 (Round 3) needs no second Store
   migration. The radius is the ONE primary service-area mechanism (an
   area-name list was rejected: customer addresses are free text, so name
   matching is guesswork, and list upkeep is the highest owner effort).
5. **Cross-module read = a port, never a DbContext.**
   `IBranchOrderingSettingsReader` (Store.Contracts) returns one flat
   `BranchOrderingSettingsDto` (branch fee/radius/marker + the parent
   store's tax rate resolved inside `StoreResolver`); Orders fails closed
   (`orders.channel_not_eligible`, 409) when it answers null at placement.
6. **Discount shape.** One discount per order: `OrderDiscountType`
   (None/Percent/FixedAmount) + value + **reason (required, ≤ 500 chars)**,
   staff-plane only — the public request carries no discount fields, so a
   customer can never self-discount. Percent requires 0 < value ≤ 100;
   FixedAmount requires 0 < value ≤ subtotal (a discount may zero the
   goods, never make them negative). Values are reject-never-round (D-100):
   > 2dp is a 400 before any computation.
7. **Discount permission = `orders.discount`** (new, TenantOnly, Manager +
   Owner templates, fresh-checked in the service when a discount is
   present). The pre-existing `discounts.approve` is NOT reused: it names
   an approval-above-a-limit workflow that does not exist and is enforced
   nowhere; it stays untouched, flagged for a future owner ruling.
8. **Tax base = subtotal − discount; delivery fee is not taxed.** The one
   totals block in `OrderService.CreateOrderAsync` (PRD §8 invoice order):
   `Total = (Subtotal − Discount) + Tax + DeliveryFee`, DeliveryFee only
   for Delivery orders. The two `decimal.Round(…, 2, AwayFromZero)` calls
   (percent discount, tax) are the module's only rounding points.
9. **Snapshots.** Discount type/value/amount/reason, tax rate/amount and
   the delivery charge are frozen on the order at placement; later settings
   changes never rewrite a placed order.
10. **Idempotency fingerprint.** The client-supplied discount
    (type/value/reason) joins the fingerprint — a replay with a different
    discount is `orders.idempotency_conflict`. Server-derived tax/fee are
    NOT fingerprinted, exactly like prices. `ExpectedTotal` (public plane)
    now compares against the full computed total (tax + fee included); the
    storefront's displayed total must be built from the same formula.

## Schema

- Store migration `AddStoreTaxAndBranchDeliverySettings`:
  `STO_Stores.TaxRatePercent` numeric(5,2) NOT NULL default 0;
  `STO_Branches.DeliveryFeeAmount` numeric(18,2) NOT NULL default 0;
  `STO_Branches.DeliveryRadiusKm` numeric(8,2) NULL.
- Orders migration `AddOrderMoneySnapshots`: `ORD_Orders.DiscountType`
  varchar(16) NOT NULL default `'None'`; `DiscountValue`, `DiscountAmount`,
  `TaxAmount` numeric(18,2) NOT NULL default 0; `DiscountReason`
  varchar(500) NULL; `TaxRatePercent` numeric(5,2) NOT NULL default 0.
- No new tables, so no new RLS policies (base stays 45).

## Reporting

`OrderSummaryReportDto` gains `SubtotalTotal`, `DiscountAmountTotal`,
`TaxAmountTotal`, `DeliveryChargeTotal` — DB-side `SumAsync` aggregates
over Completed orders only (the N-22 pattern), so the report reconciles:
`SalesTotal == SubtotalTotal − DiscountAmountTotal + TaxAmountTotal +
DeliveryChargeTotal`.

## Review fix-ups

Two Low findings from the Round 1 review, fixed after the initial build:

- **Delivery radius upper bound.** `StoreService` delivery-settings
  validation now also rejects `DeliveryRadiusKm > 20,000` with
  `store.validation`. Previously only `> 0` and ≤ 2dp were checked, so a
  radius above 999,999.99 passed validation and then failed at save
  against the `numeric(8,2)` column (a 500). 20,000 km — half Earth's
  circumference — is the largest meaningful delivery radius and fits
  the column comfortably. Covered by a test in
  `StoreDeliverySettingsTests` (20,000 accepted; 20,000.01 rejected,
  nothing saved).
- **Undefined discount type rejected.** `OrderService.CreateOrderAsync`
  now rejects a `DiscountType` that is not a defined `OrderDiscountType`
  value with `orders.validation`, before any computation. Previously a
  crafted type such as `99` with a value and reason passed the shape
  check, computed a zero discount, yet stored the meaningless type and
  its unapplied `DiscountValue`. Covered by a test in
  `OrdersMoneyCompositionTests` (cast `(OrderDiscountType)99` rejected,
  no order created).
