# D-127 — Expired-subscription policy, platform support reads, tenant subscription history, orders export, operations health (B-fix Round 5: B-16..B-20)

- **Status:** Implemented (B-fix program Round 5, 2026-12-09). Built on
  branch `bfix-work`, baseline `be86915`. Owner authorization: Waqas,
  2026-12-09 12:52 PKT — "solve the b".
- **Closes:** B-16, B-17, B-18, B-19, B-20 from the 2026-12-09
  missing-functionalities review.

## B-16 — the expired-subscription policy (headline ruling)

1. **The emergent behaviour is ADOPTED as policy; no behaviour change.**
   When a subscription lapses (status Expired, grace exhausted):
   - **Ordering and every entitlement-gated capability are OFF.** The
     entitlement reader already excludes Expired rows, so channel
     eligibility fails (`orders.channel_not_eligible`), branch creation
     reads limit 0, and every `ordering.*` / numeric-limit consumer fails
     closed exactly as it does for a tenant that never subscribed.
   - **The back office stays ON.** The tenant is NOT suspended: staff can
     still sign in, view their history (orders, invoices, payments — and,
     from this round, their subscription audit and past episodes, B-18),
     and SETTLE EXISTING BUSINESS — recording payments and refunds on
     existing orders, and submitting payment against an existing
     subscription invoice. Money owed on work already done is never held
     hostage to a lapsed plan.
   - **Data is retained.** Nothing is deleted, anonymised or hidden from
     the tenant on lapse; retention/deletion controls are B-21's separate
     question, not a lapse side effect.
   Any stricter mode (e.g. full read-only on lapse) is an owner ruling,
   not a fix, and is NOT adopted. The policy is pinned by integration
   tests per leg (Subscription: entitlement off + payment submission on
   an existing invoice still succeeds; Orders: placement fails
   `channel_not_eligible` once eligibility drops while payment + refund
   recording on the existing order still succeed).
   `/subscription/current` already exposes status/grace while a current
   subscription exists; after the sweep stamps Expired, the episode
   remains visible on the B-18 history surface — no new endpoint.

## B-17 — platform support reads (read-only; impersonation is a non-goal)

2. **New platform surface, PlatformBearer-only, host-gated like every
   /platform route, all access audited** by the existing platform
   request-audit middleware (every /platform request is logged with
   actor, method, path and status):
   - `GET /platform/tenants/{id}` — composed detail: the tenant record
     (Tenant's `ITenantService.GetAsync`), the most recent subscription
     episode (Subscription's platform list, newest-first), and the store
     summary with branches (Store's cross-module resolvers). A leg the
     tenant does not have composes as null.
   - `GET /platform/tenants/{id}/store` — the same store composition on
     its own route; no store ⇒ `store.not_found`.
   - `GET /platform/tenants/{id}/orders` and
     `GET /platform/tenants/{id}/orders/{orderId}` — Orders'
     `IPlatformOrderReadService`: the tenant plane's own list filters and
     detail projection, tenant id explicit (the Subscription platform
     precedent), `IgnoreQueryFilters` + explicit tenant predicate, and an
     order that is not the named tenant's answers `orders.not_found`.
3. **New permission `platform.support.read`** — PlatformOnly, granted
   only through the platform-administrator template (the platform.*
   declaration shape). The endpoints gate on it; the Orders service
   re-checks it in-layer through the platform permission check. The
   composed legs reuse contracts that carry their own platform guards
   (Tenant read, Subscription platform list), which the platform-admin
   template also holds — support.read is the surface's gate, not a way
   to assemble a partial-privilege operator.
4. **READ-ONLY FOREVER in this scope; NO IMPERSONATION — a deliberate
   non-goal, recorded.** Only GET routes are mapped; there is no write
   route and no "act as tenant" token anywhere in this surface. Support
   can see a tenant's store and orders to answer questions; acting on
   them stays with the tenant's own staff under their own credentials.
   Adding either capability requires a new owner decision.

## B-18 — tenant subscription audit + episode history

5. `GET /subscription/audit` — the tenant's OWN audit entries, paged,
   newest first, under `subscription.view`. Projection is the platform
   audit DTO minus platform-internal fields: TenantId (redundant on an
   own-tenant surface) and ActorId (the platform operator's identity is
   platform-internal) are dropped; operation, entity, reason and time are
   kept. Scope is the resolved tenant in the service — the route takes no
   tenant id, so there is nothing to tamper with.
6. `GET /subscription/history` — every subscription episode the tenant
   has ever held (current and past), newest first, paged, same gate.
   This is what makes the B-16 data-retention leg visible after a lapse:
   the expired episode stays readable here even though it is no longer
   the "current" subscription.

## B-19 — orders CSV export

7. `GET /orders/export.csv` runs over the existing `OrderListQuery`
   (same filters, applied by the ONE shared filter application the list
   itself uses), gated by `orders.view` at the endpoint and in-layer.
   The writer follows the Catalog export (CAT-13/14) exactly: UTF-8 BOM,
   invariant money/date formatting, and spreadsheet formula-injection
   neutralization on every text cell.
8. **Cap: 10,000 rows.** A filter set matching more fails with
   `orders.export_limit_exceeded` (400) and exports nothing — a silently
   truncated file that looks complete is worse than a clear refusal.
   CSV only; report-level exports ride A-04 when reporting is built.

## B-20 — operations health

9. `GET /platform/operations/health` (PlatformBearer, host-gated,
   `platform.support.read`) aggregates, per outbox-owning module
   (identity, tenant): pending (undelivered, including leased/retrying)
   and failed (dead-lettered) counts; plus the SubscriptionLifecycleWorker
   last-sweep record — finish time, processed count, success flag, and on
   failure the exception TYPE NAME only. **Counts and timestamps only:
   no payloads, no error messages, no row identities** (PII discipline).
   The sweep record is an in-memory singleton written by the worker after
   every pass; a host restart resets it to "no sweep yet", which is the
   honest answer for a fresh process. The aggregation lives in the Web
   composition — the /health/ready precedent: only the host aggregates
   across module contexts.

## Tests

- `CoreKit.Subscription.Tests/ExpiredSubscriptionPolicyTests.cs` (new,
  B-16): expired ⇒ entitlement unconfigured / HasFeature false / numeric
  limit null; expired tenant still submits payment on an existing invoice;
  invoice + payment history still list (data retained/readable).
- `CoreKit.Subscription.Tests/TenantSubscriptionHistoryTests.cs` (new,
  B-18): own audit listed without ActorId/TenantId fields on the
  projection; another tenant's audit rows never appear; history lists
  current + expired episodes, own tenant only; guard failure ⇒ empty page.
- `CoreKit.Orders.Tests/OrdersPlatformReadTests.cs` (new, B-17):
  platform list/detail for the named tenant; another tenant's order ⇒
  not_found and absent from the list; without the platform permission ⇒
  empty page / 403.
- `CoreKit.Orders.Tests/OrdersExportTests.cs` (new, B-19): filters
  honoured; formula-injection cells neutralized; cap refusal beyond
  10,000 rows; permission guard.
- `CoreKit.Orders.Tests/OrdersExpiredPolicyTests.cs` (new, B-16):
  eligibility drop ⇒ placement `channel_not_eligible`; payment and
  refund on the existing order still succeed.
- `Dastarkhwan.WebHttp.Tests/PlatformSupportHttpTests.cs` (new,
  B-17/B-19/B-20): platform token reads tenant detail/store/orders and
  operations health (with seeded stuck outbox rows counted, payloads
  absent); tenant token refused on every platform support route;
  POST/PUT/DELETE on the support routes answer 404/405 (no mutation
  routes exist); anonymous refused; tenant export.csv answers CSV under
  the tenant token and refuses anonymous.
