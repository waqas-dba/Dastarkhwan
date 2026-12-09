# D-123 — Public order codes (B-01) + stock role template completion (B-02)

- **Status:** Implemented (B fix program Round 1, 2026-12-09). Built on
  branch `bfix-work`, baseline `be86915` (master: MVP features D-118..D-121
  executed-verified + the landed ci.yml); integrated onto the B fix
  program's shared-branch tip as the coordinator stacked the rounds
  (final base: round 2, `2342c0c`, D-124) — the B-01/B-02 changes were
  re-applied onto the landed versions of the four shared files
  (OrdersContracts, Orders Fakes, OrderService,
  OrderService.TableSessions) so no other round's work was reverted.
- **Closes:** B-01 (CRITICAL) and B-02 (HIGH) of the 2026-12-09
  missing-functionalities review. Owner authorization: Waqas, 2026-12-09
  12:52 PKT — "solve the b".

## B-01 — the public menu can be ordered from

1. **The break.** The public menu DTOs carried names and prices only — no
   identifiers, by pinned ST-09 design — while every placement plane
   required Guids, priced by `ICatalogOrderValidator` by Guid only. No
   resolution mechanism existed, so website ordering (PRD §2.1, the first
   channel) and the dine-in QR path could not be completed by any real
   customer client.
2. **Order codes.** The three public DTOs (`CatalogPublicMenuItemDto`,
   `CatalogPublicVariantDto`, `CatalogPublicModifierDto`) gain an opaque
   `OrderCode` string, minted where the snapshot is projected
   (`CatalogResolver.ProjectPublicMenu`). The grammar is positional and
   version-scoped: an item code is `{publishedVersion}-{section}.{item}`
   over the PROJECTED menu (unsectioned items lead, then sections in
   display order, empty sections absent — the exact list the customer
   sees); a variant code appends `/v{variant}`; a modifier code appends
   `/m{group}.{modifier}`. Codes are public positional data, NOT security
   tokens (the menu is public data); internal Guids remain unexposed —
   no Guid appears anywhere on the public DTOs.
3. **The resolver.** New Catalog contract `ICatalogPublicOrderResolver`,
   implemented by the same `CatalogResolver` behind `ICatalogPublicMenu` /
   `ICatalogOrderValidator` and registered alongside them. Given
   tenant/store/branch + code lines it returns the Guid line set or the
   first failure: `catalog.order_code_stale` when a code's version is not
   the current published version, `catalog.order_code_invalid` for any
   other mismatch (malformed, out of range, variant/modifier code not
   belonging to the item code it rides on). It reuses the validator's own
   menu selection (primary published menu, branch assignment, branch
   ownership re-verified through Store's resolver) and the SAME projection
   the public menu serves, so a code addresses exactly the option the
   customer saw. Resolution yields identities only — pricing authority is
   unchanged: every resolved line still passes through
   `ICatalogOrderValidator` before an order exists.
4. **Orders placement.** `OrderLineRequest` gains appended optional
   `OrderCode` / `VariantOrderCode` / `ModifierOrderCodes`. A line is
   code-addressed when it carries an OrderCode AND no MenuItemId; a line
   WITH a MenuItemId keeps Guid addressing and its codes are ignored
   (staff planes are untouched — they keep Guid addressing only). The two
   public planes (`PlacePublicOrderAsync`, `PlacePublicDineInOrderAsync`)
   resolve coded lines through the resolver BEFORE the one creation
   funnel, so eligibility, validator pricing, name snapshots and the
   idempotency fingerprint all see the resolved Guid lines, unchanged.
   ANY resolution failure answers the one `orders.price_changed` (409)
   refusal on both planes — on the QR plane it passes through rather than
   collapsing to `orders.not_found`, by the existing precedent (a stale
   menu is not an existence signal). A stale or tampered code can never
   become a wrong-item order.
5. **Recorded defaults** (from the B-01 spec): positional codes scoped to
   the published version, not stable across republishes — acceptable
   because placement re-resolves and refuses on mismatch; codes are not
   security tokens; Guids never exposed. One consequence recorded: an
   idempotent replay sent with codes AFTER a republish refuses as
   price-changed instead of returning the original order, because the
   codes can no longer be proven to name the same lines — refusing is
   the safe direction.

## B-02 — stock role templates no longer block operations

6. **Template fixes at source** (`ServiceComposition.AddProductPermissions`,
   the single template source): Manager += `orders.create`,
   `orders.update`, `payments.confirm` (the Manager is the day-to-day
   operator, PRD §5 — full operational set minus platform/owner-only
   powers; no new approval mechanics); Waiter += `payments.confirm`
   (PRD §5/§8 authorized waiter cash); Cashier += `orders.view` (open an
   order to take its payment). No new permissions were needed — all exist.
7. **Existing tenants** are reached by the launch data pack's role-refresh
   SQL, extended by the program coordinator to the same deltas (the pack
   is a goal artefact, deliberately not edited from this round);
   provisioning itself stays provision-once by design (D-122 §3).

## Tests

- Catalog: `CatalogPublicOrderCodeTests` (5) — codes minted on item /
  variant / modifier DTOs with no Guid in the serialized menu; menu →
  codes → resolve → validator end-to-end at the contract seam (unit price
  composed from variant + modifier deltas); republish-in-between refuses
  `catalog.order_code_stale` while the new version's codes resolve;
  malformed / out-of-range / cross-item codes refuse invalid; store-wide
  (branchless) codes resolve.
- Orders: `OrdersPublicOrderCodeTests` (6) — website placement entirely
  by codes (resolved Guids, variant and modifier snapshots on the placed
  order); QR dine-in placement entirely by codes; stale code →
  `orders.price_changed` on the website plane (nothing created) and
  passing through as `orders.price_changed` on the QR plane; Guid lines
  never touch the resolver; mixed Guid + code lines place as one order.
- WebHttp: `RoleTemplateCompositionTests` (3) — template-composition
  assertions against the REAL host catalog: each stock role holds every
  permission its PRD job's steps enforce (Manager: create → transition →
  assign → pay → close session; Waiter: create → add items → record cash;
  Cashier: view order → record payment).
