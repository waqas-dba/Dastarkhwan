# D-146F — Plan selection during store creation; no plan, no operations

**Status:** Implemented (lane F, unpushed at authoring time)
**Date:** 2026-12-10
**Owner directive (2026-12-10 21:53):** "during store creation must select the
subscription plan, because without plan select, start menu and other
operation, which is not admissible, disable it which are required
subscription related, make sure according to backend ui and workflow and
validations, scope."

## Decision

1. **Plan selection is explicit and required during onboarding.** This
   supersedes D-026 (automatic recommended-plan trial at signup, "the owner
   is never asked to pick a plan") and its UI copy ("You do not choose a plan
   now"). Business creation (`POST /onboarding/business`) now starts **no**
   subscription; `subscriptionStarted`/`planName` stay on the contract as
   `false`/`null` for compatibility.
2. **Sequence is business → store → contacts → plan → branch → hours →
   channels → first item → open.** The plan step sits before branch creation
   because the backend refuses the first branch without the plan's
   `store.max_branches` entitlement (absent = limit 0, fail closed). The
   wizard is re-enterable and validate-first as before; resume derives the
   step from API state, and a store without an entitled plan resumes at the
   plan step. Continue from the plan step requires an **entitled** plan.
3. **Mechanics are the backend's, unchanged:** choosing a plan calls
   `POST /subscription/plans` (`RequestPlanAsync`, public published version
   only). Trial days > 0 → `Trialing` immediately, no payment now, first
   bill at trial end. No trial → `Pending` + initial invoice; operations
   stay paused until the manual payment (bank/JazzCash/Easypaisa, D-029) is
   submitted and verified. No online payment is invented. A tenant who
   already has an entitled subscription (e.g. a pre-D-146F auto-trial) keeps
   it; picking another plan schedules the change at next renewal
   (`RequestChangeAsync`), never mid-period. One plan-default trial per
   tenant, ever (existing rule).
4. **No-plan gating scope = exactly the backend entitlements.** The reader
   grants features only for Trialing / Active / PastDue-in-grace; Pending,
   Suspended, Expired, Cancelled and no-subscription grant nothing.
   Server-side refusals (fail closed): branch creation
   (`store.max_branches`), ordering-channel enables (`ordering.*`), public
   digital menu + ordering eligibility (`store.digital_menu`, `ordering.*`),
   storefront customization (`storefront.customization`) — and, newly wired
   by this decision, **menu write operations**: every `catalog.manage`
   surface (products, menus, items, variants/modifiers, publish, import,
   branch overrides, bulk) now requires `store.digital_menu` via
   `CatalogService.EnsureEntitlementAsync` (previously a dead helper that
   checked `Configured` only; now value-checked and called from
   `ResolveScopeAsync`). Reads (`catalog.view`), menu CSV export (owner's
   own data) and discarding a staged import stay open without a plan.
   Store/branch activation itself carries no entitlement key in the backend
   and none was invented: effective opening is already refused through the
   branch/channel/menu/ordering legs, and the UI disables opening without
   an entitled plan.
5. **UI mirrors the scope:** plan cards come from the public catalogue
   (price per cycle, trial days, plain-word entitlements); a shell-wide
   banner in the tenant workspace states plainly which operations are
   paused and links to Plan & bills; viewing stays open everywhere.

## Consequences

- New signups who abandon setup before choosing a plan have a business and
  store but cannot create a branch, build a menu, open, or take orders —
  by design. Existing auto-trial tenants are unaffected until their trial
  ends; renewal then follows the normal invoice/grace path.
- A plan without `store.digital_menu` cannot build a menu (all launch plans
  include it). Catalog tests construct the service with an allowing
  entitlement fake; the gate has dedicated facts
  (`CatalogEntitlementGateTests`).
- Overlaps flagged for integration: CatalogService.cs /
  CatalogService.ImportExport.cs (lane B concurrency/import hunks preserved
  unstaged), subscription DTO/UI lanes (gate reads `current`/`plans` as-is).
