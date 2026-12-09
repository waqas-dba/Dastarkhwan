# D-120 — Delivery completion: service-area validation + rider assignment (F4 — PRD §2.6)

- **Status:** Implemented (MVP features program Round 3, 2026-12-09). Built on
  branch `feat/mvp-r3`, baseline `9293bfc` (master `999ad33` + Round 1 D-118 +
  Round 2 D-119).
- **Closes:** the delivery-completion half of the MVP gap list (PRD §2.6):
  service-area validation at placement and rider assignment.

## Premise correction — the Haversine helper did not exist

1. **GeoDistance was created, not reused.** The ST-05 assessment recorded a
   Haversine helper as Store's unbuilt remainder ("only the Haversine helper
   (no consumer) … remain") and it was never built — `git grep` over the tree
   found zero haversine/earth-radius code. It now exists as
   `CoreKit.Store.Contracts/GeoDistance.cs`: a pure, static
   `DistanceKm(decimal lat1, decimal lon1, decimal lat2, decimal lon2)`,
   following the `BranchHoursEvaluator` precedent (pure shared logic lives in
   Store.Contracts, consumable without an implementation reference; Orders
   already references Store.Contracts). Earth radius 6371.0088 km; inputs are
   converted to double only inside the helper — distance is not money, so no
   double enters any money path. Unit tests in
   `CoreKit.Store.Tests/GeoDistanceTests.cs` (Lahore–Karachi ≈ 1033 km and
   Islamabad–Lahore ≈ 272.7 km within tolerance, same-point = 0, symmetry,
   antipodal ≈ half the Earth's circumference).

## Service-area validation

2. **The radius is the ONE area mechanism.** `StoreBranch.DeliveryRadiusKm`
   (added in Round 1's Store migration, written by the dedicated
   delivery-settings operation) is the branch's service area: one number
   around the branch's already-validated location marker
   (`Latitude`/`Longitude`, both-or-neither with range check constraints —
   no new Store columns or migration were needed in this round). It is
   operable by a low-literacy owner ("we deliver within 5 km"),
   deterministic server-side, and needs no data entry beyond what exists.
3. **Area-name lists were rejected as the mechanism.** Customer delivery
   addresses are free text — there is no structured locality field on an
   order — so matching area names against free-text Pakistani addresses is
   guesswork that fails open or closed unpredictably; maintaining locality
   lists per branch is also the highest-effort option for the owner. Area
   names may return later as a *display* aid, never as the validator.
4. **The coordinate requirement rule.** Placement validation sits in the ONE
   shared `CreateOrderAsync` — after eligibility and the ordering-settings
   read, before pricing (fail cheap; an out-of-area order consumes no
   validator work) — so the staff, public and WhatsApp planes all pass
   through it, respecting the D-115 dual-channel delivery legs. It applies
   only when `OrderType == Delivery` **and** a radius is configured:
   - customer coordinates missing ⇒ `orders.validation` (400) — the branch
     opted into geo-validation, so a location-less order cannot be accepted
     blind;
   - branch marker missing while a radius is set ⇒ fail closed
     `orders.delivery_out_of_area` (409) — a configuration error that must
     surface, not silently pass;
   - computed distance > radius ⇒ `orders.delivery_out_of_area` (409,
     "The delivery address is outside this branch's delivery area."). The
     comparison uses the unrounded distance; the snapshot rounds to 2dp, so
     an order metres outside cannot round its way in. 409 matches the house
     placement-refusal code (`orders.channel_not_eligible`). On the public
     plane this code does **not** collapse to `orders.not_found` — it is not
     an existence signal (the customer addressed the branch themselves); it
     passes through like `orders.price_changed`.
   - When no radius is configured: no geo validation at all — coordinates
     remain optional and the free-text address works exactly as before
     (PRD §2.6 minimum); every existing branch keeps working.
   Coordinates, when supplied on any order, are shape-validated at the
   Orders boundary with Store's marker rules (both-or-neither, latitude
   [-90, 90], longitude [-180, 180], never (0, 0)) — a malformed pair is a
   400, never a 500. For Delivery orders the coordinates and the computed
   `DeliveryDistanceKm` are snapshotted on the order (numeric(8,6) /
   numeric(9,6) / numeric(18,2), mirroring the branch marker precisions) as
   the audit evidence for the decision; the coordinates also enter the
   idempotency fingerprint (client-supplied details, the D-118 discount
   precedent — the server-computed distance does not).

## Rider assignment

5. **Shape.** `Order.AssignedRiderUserId` (nullable) + `AssignedRiderAtUtc`
   + `AssignedRiderByUserId` — the assignment records the rider, the
   timestamp and the assigning actor on the order itself, following the
   module's existing audit discipline (who + when on every staff action;
   status history remains for status transitions). Projected on
   `OrderDetailDto` (all three) and `OrderSummaryDto` (rider id).
   Endpoint `POST /orders/{id}/delivery/assign` under `orders.update` +
   `tenant.write`; the service re-checks `orders.update` fresh in-layer.
   Request `AssignOrderRiderRequest(Guid? RiderUserId)` — null unassigns
   (rider, stamp and actor clear together). Re-assignable while the order
   is non-terminal; a terminal order (Completed/Rejected/Cancelled) or one
   already `Delivered` answers `orders.invalid_transition` (409); a
   non-Delivery order answers `orders.validation` (400).
6. **Membership bridge.** "A user of this tenant" is validated through the
   new Orders port `IOrdersStaffMembershipChecker`, implemented in
   Integration as `OrdersStaffMembershipCheckerBridge` over Tenant's
   `ITenantMembershipReader.FindFreshAsync` (the TenantScopeMembershipProvider
   precedent) — `FindFreshAsync(...) is not null`, fail closed on exception.
   The port is a required `OrderService` constructor parameter (N-26
   discipline). A non-member, a member of another tenant, and an
   unanswerable check all answer the one `orders.rider_not_member` (400) —
   no oracle about which. **Membership only, not a role check:** there is
   no Rider role template, and any tenant member (owner/manager/waiter) may
   ride; tightening to a role check later is an Access port addition,
   recorded here as a non-goal.
7. **No dispatch gate.** `AdvanceFulfillmentAsync` is NOT blocked on an
   unassigned rider — the owner often delivers personally, and PRD §2.6
   requires the assignment capability, not a hard gate. A test pins that an
   unassigned delivery order can still be dispatched and delivered.

## Migration and RLS

8. **Orders migration `AddDeliveryAssignmentAndGeo`** (columns only):
   `ORD_Orders.AssignedRiderUserId` uuid NULL, `AssignedRiderAtUtc`
   timestamp NULL, `AssignedRiderByUserId` uuid NULL, `DeliveryLatitude`
   numeric(8,6) NULL, `DeliveryLongitude` numeric(9,6) NULL,
   `DeliveryDistanceKm` numeric(18,2) NULL. No new table, so the RLS policy
   total stays **45** and the app-role script needs no change. No Store
   migration in this round (radius + coordinates already exist from
   ST-03/R1).

## Tests (house harness; executed verdict is CI)

- `CoreKit.Store.Tests/GeoDistanceTests.cs` (new): known city pairs, zero,
  symmetry, antipodal, equatorial degree.
- `CoreKit.Orders.Tests/OrdersDeliveryAreaTests.cs` (new): no radius ⇒
  accepted without coordinates (and far coordinates accepted + distance
  snapshotted); inside radius accepted with the 1.11 km snapshot; outside ⇒
  `orders.delivery_out_of_area` on staff, WhatsApp and public planes (public
  does not collapse to not-found); radius + missing coordinates ⇒
  `orders.validation`; radius + missing branch marker ⇒ 409 fail-closed;
  half pair / out-of-range ⇒ 400; non-Delivery never geo-checked; replay
  with a moved location ⇒ `orders.idempotency_conflict`.
- `CoreKit.Orders.Tests/OrdersRiderAssignmentTests.cs` (new): member assign
  happy path (rider + timestamp + actor on detail, rider on list),
  reassign while active, unassign clears without a membership check,
  non-member ⇒ `orders.rider_not_member`, cross-tenant member rejected,
  unanswerable membership fails closed, Takeaway ⇒ 400, Completed ⇒ 409,
  Delivered ⇒ 409, missing order ⇒ 404, without `orders.update` ⇒ 403
  (fresh check pinned), and the no-dispatch-gate pin.
- `CoreKit.Orders.Tests/OrdersMigrationSnapshotTests.cs`: facet pins for
  the six new columns (N-12 lesson).
- `CoreKit.Orders.Tests/Fakes.cs`: `FakeOrdersStaffMembershipChecker`
  (per-(tenant, user) member set, throw mode, recorded calls);
  `OrdersSeed` threads it (and R1's settings fake already carried
  radius/marker cases).
