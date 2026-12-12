# D-148 — Delivery module extraction (CoreKit.Delivery)

**Status:** Implemented 2026-12-12 in the working tree on baseline `f949fcc`
(owner reversal 2026-12-11 23:55 PKT of the earlier no-module
recommendation). Behaviour parity is the contract: no new features (no
minimum order, structured address, rider-only visibility, ETA, multi-zone
areas or live tracking).

## Decision

Delivery is its own module — `CoreKit.Delivery.Contracts` (standalone),
`CoreKit.Delivery`, `CoreKit.Delivery.Tests` — owning branch delivery
settings (enabled, flat fee, radius XOR polygon), serviceability/fee
quotes, rider assignment, the delivery fulfilment lifecycle + history, and
board reads. Store keeps store/branch identity, channels dine-in/takeaway/
WhatsApp, and public-profile composition; Orders keeps placement, money
snapshots (address/coords/distance/fee stay on the order), pickup handover,
and reporting (`deliveryChargeTotal` is an Orders money snapshot).

## Boundary

- `GeoDistance`, `GeoPolygon`, `GeoPointDto`, `DeliveryAreaTypes` moved
  from Store.Contracts to Delivery.Contracts. Store.Contracts, Store and
  Orders reference Delivery.Contracts; Orders.Contracts stays standalone.
- Delivery references only its contracts plus Access.Contracts and
  Tenant.Contracts. Branch facts, membership, the `ordering.delivery`
  entitlement and order facts arrive through ports
  (`IDeliveryBranchPort`, `IDeliveryMembershipPort`,
  `IDeliveryEntitlementPort`, `IDeliveryOrderPort`) implemented in
  Integration over narrow facts readers (`IStoreBranchFactsReader`,
  `IOrderDeliveryFactsReader`) so no DI cycle exists.
- Permissions are reused verbatim for parity — settings `store.manage`,
  board/check/detail `orders.view`, assign/transition `orders.update` —
  re-checked fresh in the service. No new permissions, no role-template
  churn.
- API under `/delivery`: branch settings GET/PUT, branch check POST, board
  GET, order detail GET, assign POST, transition POST. Error codes move to
  the `delivery.*` namespace mirroring the old semantics; placement errors
  stay `orders.*` (`orders.delivery_out_of_area` unchanged) for customer
  parity. The old Store delivery-settings route and Orders rider-assign
  route are removed.
- Orders `FulfillmentStatus` is pickup-only (`AwaitingPickup=0`,
  `HandedOver=1`). `DeliveryStatus` keeps the former numeric values
  (`AwaitingDispatch=2`, `Dispatched=3`, `Delivered=4`,
  `DeliveryFailed=5`), and order DTO `fulfillmentStatus` is composed:
  delivery orders report the Delivery job's numeric status, pickup orders
  report the pickup status. Assigned-rider DTO fields are sourced from the
  job; order-detail history merges Delivery history rows.
- Cancellation does not rewrite delivery state (the pre-extraction
  behaviour); `OnOrderCancelledAsync` is an explicit no-op seam and the
  terminal guards stop further assignment/transition.

## Data and migrations

Schema `delivery`: `DEL_BranchDeliverySettings` (unique tenant+branch),
`DEL_DeliveryJobs` (unique order), `DEL_DeliveryHistory`,
`DEL_DeliveryAuditLogs`, each with forced RLS `tenant_isolation` policies
and app-role grants (`docs/database/sql/create-app-role.sql`, now eight
schemas). Startup migrates Delivery after Subscription and **before**
Store/Orders: the Delivery Initial migration backfills settings from the
Store branch columns, jobs from delivery orders (rider fields, fulfilment
state, dispatched/delivered stamps from history) and delivery fulfilment
history rows — every cross-schema block guarded by existence checks so a
fresh database migrates cleanly. The Store migration then drops the branch
delivery columns; the Orders migration deletes the migrated delivery
history rows and drops the rider columns. Rolling back past the Delivery
Initial migration after those drops loses delivery data; restore from
backup instead.

## Known seams

- The delivery job is created idempotently after the order transaction
  commits (separate DbContext); idempotent placement replays and
  assign/transition load-or-create heal a crash in between.
- Settings update resolves branch existence before the closed-store
  freeze (the port cannot verdict a foreign/missing branch), so that edge
  answers not-found where Store answered invalid-transition; every other
  check keeps its former order and wording.
- The entitlement port reads Subscription fresh on each call (uncached);
  Store's cached gate still governs Store-side eligibility.
