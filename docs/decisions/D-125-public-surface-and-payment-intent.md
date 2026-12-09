# D-125 — B-fix Round 3: payment intent, public pricing visibility, channel-filtered menu, default-branch placement, staff WhatsApp contact (B-07..B-11)

- **Status:** Implemented (B-fix program Round 3, 2026-12-09). Built on
  branch `bfix-work`, baseline `be86915` (master after CI #444).
- **Closes:** B-07, B-08, B-09, B-10, B-11 of the missing-functionalities
  review (2026-12-09). Owner authorization: Waqas, 2026-12-09 12:52 PKT —
  "solve the b".

## B-07 — Payment methods are branch configuration; payment intent is a placement fact

1. **Per-branch payment-method toggles live in Store.** Three booleans on
   the branch — `CashAtCounterEnabled`, `CashOnDeliveryEnabled`,
   `ManualTransferEnabled` — written ONLY through the dedicated operation
   `PUT /store/branches/{id}/payment-methods` (fresh `store.manage`, the
   STR-SEC-008 dedicated-operation discipline, Closed-branch freeze,
   no-change shortcut, one audit row `branch.payment_methods_updated` per
   change). All three default **ON**, in the entity and in the migration
   backfill (hand-adjusted from the scaffolded `false`): before B-07 every
   method was implicitly accepted, so an existing branch must wake up
   accepting all three. No existing tenant changes behaviour.
2. **Intent is stated at placement, validated, snapshotted — never a
   payment.** `OrderPaymentIntent { CashAtCounter, CashOnDelivery,
   ManualTransfer }` is appended optional to `PublicOrderRequest` and
   `CreateStaffOrderRequest`. In the one creation funnel it is validated
   against the branch toggles carried on the SAME ordering-settings read
   that supplies fee/tax/radius (`BranchOrderingSettingsDto` gains the
   three flags — no extra cross-module call). A disabled method answers
   `orders.payment_method_not_eligible` (409, nothing created) — a
   channel_not_eligible-style refusal under its own code. The intent is
   snapshotted onto the order (`ORD_Orders.PaymentIntent`, string-stored,
   nullable; migration `AddOrderPaymentIntent`), fingerprinted as part of
   the idempotency "same details", and projected on the order detail and
   both receipts (the receipt's "to pay: …" data). An absent intent is
   never refused and behaves exactly as before. **The intent never
   auto-confirms payment:** the order still starts `Unpaid`, and `Paid`
   still arrives only through the staff payment-recording path. The
   toggles likewise never gate recording a payment on a placed order.
3. **Public-plane posture:** `orders.payment_method_not_eligible` does NOT
   collapse to `orders.not_found` on the public plane. It is not an
   existence signal — the branch's accepted methods are customer-facing
   configuration the customer is entitled to be told about — so it passes
   through like `orders.price_changed` and `orders.delivery_out_of_area`.
   An undefined intent value is `orders.validation` on both planes.

## B-08 — The customer sees the fee, radius and tax before ordering

4. `StorePublicBranchDto` gains `DeliveryFeeAmount` and
   `DeliveryRadiusKm`; `StorePublicProfileDto` gains `TaxRatePercent`
   (the §D.10 allow-list and its field-set test amended together, per the
   ST-09 discipline). The values are projected in the existing
   public-profile composition from the SAME columns
   `IBranchOrderingSettingsReader` charges from, so the fee shown is the
   fee charged by construction. **Display only:** placement remains
   server-priced; no client-computed figure is ever trusted, and the
   `ExpectedTotal` guard is unchanged. A null radius keeps its meaning
   (no geo restriction — address-only delivery).

## B-09 — The public menu can be filtered by channel

5. Both public menu routes accept an optional `?channel=`; the value is
   parsed by hand at the endpoint (a present-but-unparseable value
   answers the one identical storefront 404, never a framework binding
   shape). `ICatalogPublicMenu` gains an optional `CatalogChannel?`
   argument; when supplied, `CatalogResolver.ProjectItems` applies the
   identical per-channel leg the order validator composes (an undefined
   channel value offers nothing, as in validation). When absent, the
   projection is byte-for-byte the previous channel-agnostic display
   menu — back-compat for the digital-menu use case is the recorded
   default.

## B-10 — Placement at the store's main branch

6. `POST /s/{slug}/orders` places at the store's main branch: the
   service resolves it through Store's public lookup
   (`IStorePublicLookup.GetPublicMainBranchIdentityAsync` — the
   STR-FR-027 visibility gate, Active main branch only) and delegates to
   the IDENTICAL `PlacePublicOrderAsync` funnel with that branch's code.
   The explicit-code route stays canonical; the short route is sugar
   over it, with the same hand-read 16 KB body discipline. No visible
   store, or no Active main branch, answers the same generic
   `orders.not_found` as an unknown branch code — no new oracle.

## B-11 — PRD §14's customer leg for MVP: status lookup + manual wa.me share

7. **Ruling:** for MVP, PRD §14's customer-notification requirement is
   fulfilled by (a) the existing phone-matched public status lookup and
   public receipt, and (b) a staff-initiated manual WhatsApp share from
   the order. **Automated customer notification (WhatsApp gateway/Cloud
   API sending) stays a recorded Category-C deferral** — nothing is ever
   sent automatically, consistent with the D-044 posture for tenant
   alerts.
8. `OrderDetailDto` gains `CustomerWhatsAppUrl`: a wa.me click-to-chat
   URL composed in the detail projection from the customer's phone ON
   the order (the D-044 `DuePaymentShareEnricher` pattern — digits-only
   number, prefilled message — except no cross-module contact resolution
   is needed, because the recipient phone is an order fact). The message
   is prefilled with the order number and the order's CURRENT status, so
   the URL tracks the order as staff re-read it. Null when the order
   carries no usable phone. Staff press send personally; the platform
   sends nothing.

## Migrations and pins

9. Store: `AddBranchPaymentMethods` (three boolean columns on
   `STO_Branches`, backfill `true`); Orders: `AddOrderPaymentIntent`
   (nullable string(16) column on `ORD_Orders`). No new tables, so the
   RLS policy total is unchanged (47). Both model snapshots regenerated
   by EF and pinned by the existing snapshot tests.
