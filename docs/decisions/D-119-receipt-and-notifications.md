# D-119 — Order receipt + staff order notifications (F2 / F3 — PRD §8, §14)

- **Status:** Implemented (MVP features program Round 2, 2026-12-09). Built on
  branch `feat/mvp-r2`, baseline `dfd986e` (master `999ad33` + Round 1 D-118).
- **Closes:** the receipt half of the MVP gap list (PRD §8 itemized bill) and
  the staff new-order notification surface (PRD §14).

## F2 — Receipt

1. **The receipt is a read model, not a table.** A receipt is a pure
   projection over the order's frozen placement snapshots plus its
   `ORD_OrderPayments` rows — no invoice entity, no new table. PRD §8's
   "separate orders/invoices/payments" is already satisfied structurally:
   payments are their own rows, and the receipt is the itemized rendering
   of one order + its payments. An invoice table would duplicate snapshot
   data with no second writer. Figures are never recomputed from live
   settings: `Total == (Subtotal − DiscountAmount) + TaxAmount +
   DeliveryCharge` holds from the snapshots alone, and
   `OutstandingAmount == Total − (AmountPaid − AmountRefunded)` (a negative
   outstanding would be change due; the payment path's exact-balance rule
   makes it unreachable in practice).
2. **Staff endpoint.** `GET /orders/{id}/receipt` under `orders.view`
   (service re-checks non-fresh, a read). The DTO carries branch name and
   store slug resolved through Store's resolver contracts — Orders never
   touches Store's DbContext. A foreign tenant's order is
   `orders.not_found`.
3. **Public endpoint — POST discipline.** `POST /s/{slug}/orders/
   {orderNumber}/receipt` is a clone of the D-115/N-20 public status
   handler: the customer's phone travels in the POST body
   (`PublicOrderReceiptRequest`), the body is read by hand under the same
   4 KB cap, and a malformed/oversized body answers the byte-identical
   `orders.not_found` — wrong phone ≡ unknown order ≡ malformed body, no
   oracle. Anonymous, `no-store`, the shared `store.public` rate-limit
   policy. The service lookup is the ONE extracted
   `FindPublicOrderAsync` shared by status and receipt, so the two
   surfaces can never drift in what they treat as findable. The public
   DTO carries no internal Guids and no customer phone.
4. **Store display name is composed at the Integration endpoint.** No
   cross-module contract exposes the store's display name (`StoreSummary`
   carries slug, not name), so `IOrderPublicService.GetPublicReceiptAsync`
   leaves `PublicOrderReceiptDto.StoreName` empty and the endpoint wraps
   it with `IStorePublicProfile.GetPublicProfileAsync(slug, …).Name` —
   composition above the module, the ST-09 pattern. A store that no
   longer resolves publicly collapses to the same `orders.not_found`.
   No Store contract change was needed. Consequential pin update:
   `StorePublicArchitectureTests`' IStorePublicProfile consumer list now
   sanctions exactly two Integration consumers (the storefront mapping
   and this receipt handler); any third still fails the pin.

## F3 — Staff notifications

5. **A mirror of the Subscription alert inbox (D-044), shape for shape.**
   `OrderNotification` (`ORD_OrderNotifications`, tenant-direct) in
   `CoreKit.Orders/Domain/OrderNotificationEntities.cs`; `OrderService`
   is now `partial` with the inbox in `OrderService.Notifications.cs`
   (the `SubscriptionAlertInboxOperations` precedent); endpoints
   `GET /orders/notifications`, `GET /orders/notifications/unread-count`,
   `POST /orders/notifications/{id}/read` under `orders.view` (mark-read
   also rides the `tenant.write` rate limit, like Subscription's).
   List paging is bounded (page ≥ 1, size clamped 1–100, newest first),
   the unread count runs under the tenant filter, and mark-read is
   idempotent (Subscription precedent: only the first read stamps
   `ReadAtUtc`). A foreign notification id is `orders.not_found`.
6. **Staged inside the raising transaction.** The `NewOrder` notification
   is staged in `CreateOrderAsync` immediately after the order is added,
   inside the one advisory-locked placement transaction — order and
   notification commit together or not at all, and an idempotent replay
   (which returns before the insert path) never duplicates it. The
   `OrderCancelled` notification is staged in `TransitionAsync` when the
   target is `Cancelled`, in the same save as the transition + history.
   Facts are snapshots frozen at creation; there is no message-text
   column — the client renders from `Kind` + facts (Urdu/English stays
   client-side, PRD §17).
7. **Cancel coverage.** The module has no customer-cancel path — every
   cancel arrives through the staff transition — so `OrderCancelled`
   fires on the staff cancel, which is exactly the case other staff need
   signalled (a cancel can hit a confirmed/preparing order). **Rejected
   is deliberately not notified:** rejection is itself a staff act on a
   pending order the staff member is already looking at.
8. **In-portal only.** No outbox, no sender, no real-time push and no
   WhatsApp delivery — PRD §14's "initial: in-app indicators" and the
   D-044 posture. Push/WhatsApp remain deferred to a later owner ruling;
   nothing built here is wasted when they land (the inbox row is the
   durable record any future sender would drain).

## Schema / RLS

- Orders migration `AddOrderNotifications`: `ORD_OrderNotifications`
  (Kind/Channel/OrderType string-stored max 16, OrderNumber 128, Total
  numeric(18,2), Currency 3) + index `(TenantId, ReadAtUtc, CreatedAtUtc)`
  + its RLS policy in the same migration (module-owns-its-policies rule),
  tenant-direct predicate identical to `ORD_Orders`.
- **RLS total 45 → 46.** Pins updated in the same change:
  `CoreKit.PostgresSecurity.Tests` forced-RLS count 45 → 46, per-schema
  orders policy count 6 → 7, the no-context sweep inventory 45 → 46, plus
  `ORD_OrderNotifications` isolation rows in the seed + isolation suite;
  `docs/database/RLS-IMPLEMENTATION-PLAN.md` classification gains the row
  (interim 46; D-121's `ORD_TableSessions` takes it to 47).
- **App-role script: no change required.** `docs/database/sql/
  create-app-role.sql` grants `ON ALL TABLES IN SCHEMA … orders …`, so
  the new table is covered when the script is re-run against the migrated
  schema at deployment; `ORD_OrderNotifications` keeps UPDATE (mark-read),
  so it does not join the append-only REVOKE list.
- Public-plane note (N-11 standing warning): the public receipt reads
  `ORD_Orders` under the existing public-plane discipline
  (`IgnoreQueryFilters` + explicit tenant from the resolver). When RLS
  activates, this path needs the system-scope treatment the resolvers
  already received — an activation-day checklist item, not built here
  (the flag remains off, D-033).

## Tests

- `CoreKit.Orders.Tests/OrdersReceiptTests.cs` (new): receipt math
  reconciles with the F1 snapshots (discounted + taxed + delivery order);
  balance across unpaid → paid → partially refunded; foreign order ⇒
  not_found; `orders.view` guard; public happy path; public failures
  (wrong phone ≡ unknown order ≡ unknown store ≡ malformed/null phone)
  are one identical not_found; the public DTO carries no internal Guids
  or phone by construction.
- `CoreKit.Orders.Tests/OrdersNotificationTests.cs` (new): placement
  creates exactly one NewOrder row in the same commit with the order's
  facts; idempotent replay does not duplicate; public placement notifies;
  cancel raises OrderCancelled and reject does not; paging/order/bounds/
  branch filter; unread count + mark-read + idempotent re-mark;
  cross-tenant invisible + unmarkable; guard-off behaviour.
- `OrdersMigrationSnapshotTests` extended: seventh table, notification
  facets, tenant filter on the new tenant-direct set.
- `Dastarkhwan.WebHttp.Tests/OrdersHttpTests.cs` extended: staff receipt
  route permission filter; notification routes require auth and answer
  for the owner; public receipt POST oracle-freeness over HTTP including
  malformed and oversized bodies.

## Review fix-ups

Independent review of this round found one Medium (blocking) leak, one
Low inefficiency, and one Low test gap; all fixed at the root:

- **Public receipt leaked internal Guids (Medium, blocking).**
  `PublicOrderReceiptDto` carried `IReadOnlyList<OrderItemDto>`, so the
  anonymous endpoint serialized the line `Id`, `MenuItemId`, `VariantId`
  and each modifier's `ModifierId`. Fixed with a dedicated public
  projection — `PublicOrderReceiptItemDto` (product/variant names,
  quantity, unit price, line total, notes, modifiers) and
  `PublicOrderReceiptModifierDto` (name + price delta) in
  `OrdersContracts.cs`, carrying NO ids at all — projected by
  `OrderService.GetPublicReceiptAsync` via `ProjectPublicItem`. The staff
  receipt keeps using `OrderItemDto` unchanged.
- **Pinning test strengthened.** `The_public_receipt_dto_carries_no_internal_ids_or_phone`
  previously inspected only the top-level DTO's properties, which is why
  the nested leak passed it. It now walks the public DTO's type graph
  recursively — nested DTOs and collection element types included —
  asserting no `Guid`/`Guid?` property and no phone-named property
  anywhere in the graph, and asserts the walk actually reaches the
  nested line/modifier DTOs.
- **Unused Include removed (Low).** `FindPublicOrderAsync` included
  `Payments`, which neither consumer (public status, public receipt)
  uses; the Include is removed — Items/Modifiers remain.
- **Receipt snapshot-immunity test added (Low test gap).**
  `Staff_receipt_is_immune_to_later_fee_and_tax_changes` places a
  fee+tax order, changes the branch delivery fee and the store tax rate,
  re-reads the staff receipt, and asserts every money figure (header and
  line) is unchanged.
