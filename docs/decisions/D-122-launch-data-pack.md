# D-122 — Launch data pack: plan catalogue seed, role-permission refresh, branch launch template

- **Status:** Prepared (2026-12-09). Pack delivered to the owner; **not yet
  applied to any database** (no production database exists in scope, and
  production DB changes require separate owner approval per AGENTS.md §4).
  Prepared on baseline master `dd93386`.
- **Context:** The MVP-features program (D-118..D-121) left three launch
  items, one of them data, not code: the platform catalogue was empty, and
  the code fails closed on empty data — a plan that never granted branches
  grants none. The owner ordered all three launch items on 2026-12-09 and
  asked for the launch data pack to be prepared.

## Decisions

1. **The catalogue is seeded, not coded.** The codebase deliberately has no
   code seeds for plans/features (`StoreFeatureKeys` doc: "the platform
   defines these features and sets them on plan versions through the
   existing Subscription administration (no code seeds them)"). The pack
   therefore ships as operator artefacts — one SQL seed whose rows are
   byte-for-byte the shape the platform API would create, plus the API
   sequence as the equivalent in-product route — not as an EF migration or
   a startup seeder.
2. **Three tiers, explicit values, never Unlimited for branches.**
   STARTER (1 branch, takeaway + WhatsApp, digital menu), GROWTH
   (3 branches, all four channels, digital menu), PRO (10 branches, all
   four channels, digital menu). Every entitlement row is Configured with
   an explicit value; `store.max_branches` is never seeded `Unlimited`,
   because the reader trap (null = unconfigured *and* unlimited in
   `GetNumericLimitAsync`) makes explicitness the house rule (D-048).
   Prices in the seed are **placeholders** pending the owner's pricing
   decision; trial 14 days and grace 7 days (10 on Pro) follow the owner's
   grace-inside-the-period ruling (2026-12-04).
3. **Role refresh is a one-time additive data run, because provisioning
   cannot do it.** Provisioning is provision-once by design (Access
   review R6): existing roles' permission sets belong to the tenant, and
   reconciliation never tops them up. The launch refresh therefore adds
   `orders.create`, `orders.update`, `orders.discount` to existing
   tenant-scope **Manager** roles only — additively, idempotently, once.
   The accepted trade-off (a deliberately-removed Manager discount grant
   is re-added) is recorded here and in the script header.
4. **The Manager template gap is a code item, recorded not hidden.** The
   current template in `ServiceComposition.AddProductPermissions` gives
   Manager `orders.view` + `orders.discount` but not `orders.create` /
   `orders.update`, so *future* tenants provisioned from the template
   inherit the same gap the refresh fixes in data for existing tenants.
   Closing it in the template is a one-line code change for the next
   backend round; it is **not** silently folded into this data pack.
5. **Branch launch settings ship as a template, not defaults.** Delivery
   fee, radius and tax are the tenant's own business figures; the pack
   gives a filled example and a blank per-branch template with the
   fail-closed consequence of every skip (radius set without a marker
   rejects every delivery order — D-120 semantics), instead of inventing
   platform-wide defaults for them.

## Consequences

- With artefacts 1–2 applied and one branch set up per the template, a new
  tenant can sign up, take a plan, create branches up to the tier limit,
  enable entitled channels, and take orders with correct money
  (fee + tax − discount) from day one.
- Still owner-only after this pack: real PKR plan prices, applying the
  artefacts to a production database, and the template code fix in §4.
