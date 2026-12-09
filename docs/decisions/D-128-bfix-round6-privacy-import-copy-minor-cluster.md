# D-128 — B-fix Round 6: privacy/erasure (B-21), import depth (B-22), Catalog copy (B-23), prep notes (B-24), Catalog/owner minor cluster (B-25), lifecycle mapping pins (B-26)

- **Status:** Implemented (B-fix program Round 6, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:52 PKT — "solve the b".
- **Baseline:** `be86915` (branch `bfix-work`). Closes B-21..B-26 of
  `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`. Format follows
  D-118..D-121.

## B-21(a) — Platform-triggered tenant data erasure (Orders)

1. **Surface.** `POST /platform/orders/data-erasure` (PlatformBearer group,
   `platform.orders.data_erasure`, PlatformOnly + platform-administrator
   grant, declared in Integration beside `platform.subscriptions.manage`),
   backed by `IOrderDataErasureService.EraseTenantCustomerDataAsync`. There
   is deliberately NO tenant-plane caller: a tenant cannot erase its own
   order history; the owner asks the platform, the platform executes.
2. **Semantics.** Irreversible-with-confirmation at the API level:
   `ConfirmIrreversible` must be true or the request fails with
   `orders.validation` and nothing is touched. The service re-checks the
   platform permission in-layer, fail closed (the D-030 pattern on the
   platform leg).
3. **What is anonymised.** On every order of the tenant: `CustomerName` →
   the fixed marker `"Erased customer"`, `CustomerPhone` → empty,
   `DeliveryAddress` / `DeliveryInstructions` / `Notes` → null, delivery
   coordinates → null. Dine-in table sessions of the tenant get the same
   name/phone treatment. **Financial records are preserved exactly** —
   subtotal, discount, tax, delivery charge, total, `AmountPaid`,
   `AmountRefunded`, payments and statuses are never written. The computed
   delivery DISTANCE stays: it is an operational aggregate (how far the
   rider travelled), not an identifier.
4. **Audit.** Every execution writes one `ORD_DataErasureLogs` row (tenant,
   actor, counts, reason, timestamp) in the SAME transaction as the
   anonymisation — an erasure without its audit row does not commit. The
   table is tenant-direct (classification (a)): fail-closed query filter and
   an RLS `tenant_isolation` policy in its migration; the PostgresSecurity
   counts move with it — the forced-RLS total 47 → 48 and, on the
   integrated tree (D-124's reads table already took pg_policies to 48),
   the policy-table count 48 → 49.
5. **Idempotency.** Already-erased orders (marker name + cleared phone) are
   recognised and not re-counted; a second erasure is a no-op that still
   writes its audit row.
6. **Explicitly OUT (recorded default from the review):** retention PERIODS,
   retention configuration, and any automated/scheduled erasure. Erasure is
   a manual platform act on an owner's request, nothing else.

## B-21(b) — User self-service account deactivation→deletion (Identity)

7. **Request leg.** `POST /identity/auth/account-deletion-request`
   (authenticated) files the CURRENT user's request and deactivates the
   account in the same operation, through the repository's guarded
   deactivation (security-version bump + refresh-token revocation — the
   request itself ends the user's sessions). Filing is idempotent: one
   Pending request per user, backstopped by the filtered unique index
   `UX_Identity_AccountDeletionRequests_PendingUser`. The request row
   (`Identity_AccountDeletionRequests`) carries no FK to the user — it is
   the execution record and survives the deletion.
8. **Execution leg.** `POST /platform/users/{id}/deletion/execute`
   (DeleteUsers) + `GET /platform/users/deletion-requests` (ReadUsers).
   Execution hard-deletes the user in one transaction with the request's
   flip to Executed, under the module's standing protections: the last
   active administrator cannot be deleted, and — the §9 rule — a user who
   is an owner of an active tenant cannot be deleted
   (`IUserDeletionGuard`) until ownership is transferred. Nobody executes
   their own deletion. `IdentityUserDeleted` is published exactly as the
   administrative delete publishes it, so Tenant/Access cleanup is shared.
   Both legs write SEC-4 audit events
   (`identity.account_deletion_requested` / `identity.account_deletion_executed`),
   best-effort per D-064.
9. **Last-owner protection is the deletion guard, not a new rule.** The
   request leg does NOT consult the tenant-owner guard: an owner may file
   and be deactivated; execution is where ownership must have moved. The
   last-ACTIVE-administrator protection applies on BOTH legs (the platform
   must never lock itself out).
10. **Explicitly OUT:** automated execution after a grace period, retention
    configuration, and a Cancelled state — a user who changes their mind
    before execution is reactivated by a platform administrator through the
    ordinary user update.

## B-22 — Import rows carry images, modifier groups and prep notes

11. **Contract.** `StageCatalogImportRowDto` gains three APPENDED optional
    fields — `ImageUrl`, `ModifierGroups`, `PrepNotes` — and
    `CatalogImportRowDto` / `UpdateCatalogImportRowRequest` mirror them, so
    rows without the new fields stage, review and confirm EXACTLY as before
    (the CSV path has no source columns for them and always stages null).
    The modifier spec is the product modifier contract's shape, simplified:
    `CatalogImportModifierGroupSpecDto` (name, Urdu name, IsRequired,
    Min/MaxSelections, DisplayOrder, modifiers) of
    `CatalogImportModifierSpecDto` (name, Urdu name, PriceDelta,
    DisplayOrder).
12. **Staging validation.** The richer fields validate WITH the row: image
    URL under the product rule (absolute http/https), prep notes under the
    product cap (1000), every group under the product selection rules and
    every modifier under the named-price/money rules — a bad spec is the
    row's review error and blocks confirm like any other row error, never a
    silent confirm-time loss. Staged rows persist the fields in their
    storable shape (strings clamped, spec as JSON — the
    VariantCandidatesJson pattern).
13. **Confirm mapping.** AddNew: image URL + prep notes land on the created
    product through the ordinary create path; the spec becomes the
    product's modifier groups/modifiers. UpdateMatched: the row's image
    URL / prep notes replace the product's when carried, keep the product's
    when not (the existing `??` discipline); groups apply best-effort per
    group like variant candidates — a name the product already has is
    skipped, never duplicated, never fatal. Groups are written as entities
    inside the confirm transaction (the group/modifier create operations
    carry their own guards and saves, which cannot nest inside the
    confirm's atomic apply); the confirm's own save persists them.
14. **Per-product tax is NOT carried** — see the B-24 deferral (point 18):
    the import contract gains no tax field because the product has none.

## B-23 — Copy/duplicate in Catalog

15. **Endpoints.** `POST /catalog/products/{id}/copy` →
    `CatalogProductDetailDto`; `POST /catalog/menus/{id}/copy` →
    `CatalogMenuDetailDto`. Both under `catalog.manage` (fresh in-layer).
16. **Product copy is deep:** profile, prep notes, variants, modifier
    groups + modifiers, and the product's menu placements WITH their
    per-branch overrides (the placements' branch data is the product's
    "branch assignments" in this model — products hold no direct branch
    assignment), recreated under new identities on the same menus/sections
    (archived menus skipped — they accept no edits). Name suffixed
    `" (Copy)"` (truncated to fit 160). **The copy starts INACTIVE** even
    when the source is live; per-row active states of variants/groups/
    modifiers are copied as they are. Nothing is shared: editing,
    deactivating or publishing around the copy never touches the source.
17. **Menu copy is deep:** sections, items, item branch overrides and the
    branch assignment under new identities, name suffixed. **The copy is an
    unpublished DRAFT** — no snapshot pointer, never the default — even
    when the source is live; publishing stays the explicit publish
    operation. An archived menu cannot be copied (409, the archived freeze).

## B-24 — Prep notes; per-product tax DEFERRED

18. **Prep notes built.** `PrepNotes` (≤ 1000 chars) on the product
    (create/update/DTO), frozen into the published snapshot
    (`CatalogPublishedItem.PrepNotes`, appended optional so pre-existing
    snapshots still deserialize), carried on the trusted published read
    (`CatalogPublishedMenuItemReadDto.PrepNotes`), and snapshotted onto the
    order line at placement (`ORD_OrderItems.PrepNotes`) merged with the
    line's own customer note. It projects through the one staff projection
    (`ProjectItem`) onto the staff detail, staff receipt and
    `KitchenOrderDto` items. **Staff/kitchen-visible only:** the public
    menu DTOs and the public receipt item DTO have no prep-notes member at
    all — the exclusion is structural, pinned by tests.
19. **Per-product tax DEFERRED (owner ruling recorded, not built).** The
    single store-wide tax rate (D-118) remains the MVP model. Per-product
    tax rates would multiply the money composition (per-line rates,
    mixed-rate orders, receipt/report reconciliation) for a distinction no
    current tenant needs; it is deferred to a future owner ruling and is
    NOT built in this program. Consequently B-22's import contract carries
    no tax field either (point 14).

## B-25 — Minor cluster

20. **(a) Hard delete.** `DELETE /catalog/products/{id}` +
    `ICatalogService.DeleteProductAsync`: allowed only for a NEVER-ORDERED
    product. The guard asks Orders — through Catalog's own port
    `ICatalogOrderedProductChecker` (Orders' `IOrderPlacementReferenceChecker`
    behind the Integration bridge) — whether any order line references the
    product's placements (order lines name placements, not products). An
    ordered product answers `catalog.product_has_orders` (409) and
    deactivation remains its end-of-life path. The guard FAILS CLOSED: no
    checker wired, a throwing checker, or a bridge failure all refuse the
    delete. A permitted delete removes the product with its placements
    (branch overrides cascade), variants and modifier configuration, and
    bumps the affected menus' draft revisions.
21. **(b) Search.** `search` joins the Catalog menus list and the Store
    branches list (service + endpoint), the products/orders pattern: a
    contains over name + Urdu name (menus) / name + code (branches),
    appended optional on both service contracts so existing callers are
    untouched.
22. **(c) Public receipt refunded amount.** `PublicOrderReceiptDto` gains
    `AmountRefunded` (appended): it is the customer's own money record,
    carried by the staff receipt since D-119; withholding it had no
    need-to-know basis. The D-119 withholding of the discount REASON stays
    — the amount off is the customer's fact, why it was given is the
    merchant's.

## B-26 — Lifecycle mapping, pinned (no new states)

23. **Decision.** `OrderStatus` gains NO Draft and NO kitchen-accepted
    state. The mapping is recorded as the standing reading of PRD §4:
    - **Draft ≡ `PendingConfirmation`.** A saved-but-unconfirmed order and a
      draft are the same operational object for this MVP; staff-created
      orders are saved as `PendingConfirmation` and may sit there
      indefinitely until confirmed, rejected or cancelled.
    - **Kitchen acceptance ≡ the `Confirmed → Preparing` transition** on the
      kitchen route. The accepting user is the actor recorded on the
      transition's history row (B-05 history discipline), so acceptance is
      attributable, not implicit.
24. **Pins.** Two tests hold the mapping: (i) the Confirmed→Preparing
    history entry carries the accepting staff actor; (ii) no path reaches
    Preparing without Confirmed — a direct PendingConfirmation→Preparing
    transition fails with `orders.invalid_transition`, and the transition
    table has exactly one entry into Preparing.

## Migrations

25. Three migrations, one per touched context: Catalog
    (`CAT_Products.PrepNotes`, `CAT_ImportRows.ImageUrl/ModifierGroupsJson/PrepNotes`),
    Orders (`ORD_OrderItems.PrepNotes`, new `ORD_DataErasureLogs` + its RLS
    policy), Identity (`Identity_AccountDeletionRequests` + the filtered
    unique pending index). No other schema changes; B-23/B-25(b)(c)/B-26 are
    code-only.
