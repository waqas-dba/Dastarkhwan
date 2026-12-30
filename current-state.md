# Current State — Dastarkhwan / CoreKit

> **⚠ STALENESS BANNER (added 2026-12-17, MVP-22/OB-12 reconciliation):**
> the snapshot recorded below is **2026-12-13 (`e12269f` / `bedd690`)** and
> is **not current**. The tree this banner was added on stood at `9ef7cf7`
> (2026-12-17) before parallel lanes' uncommitted work, and substantial
> owner-approved work landed after the snapshot — including the Dec 13–17
> rulings indexed in `docs/decisions/D-160-dec-13-17-rulings-retrospective-index.md`
> (deals, permanent deletion, zones/boundary, mandatory city+branch,
> scan-and-order default, D-155–D-159). Treat everything below as a dated
> historical snapshot: verify any status claim against the code and the
> decision records before citing it, and refresh this file's snapshot table
> in the next docs pass rather than trusting the dates below.

## Pay Bill workflow — 2026-12-30 (D-178, local stack, not pushed at recording)

Manual-payment submissions now require sender name + Pakistani sender mobile
(stored normalized; migration `20261230041203_AddManualPaymentSender` authored,
owner applies — never auto-applied), carry a stable derived `PAY-…` submission
reference, and expose verified-by/when to platform surfaces only. Pending =
under review is one backend state, labelled honestly. Evidence at recording:
full solution build 0 errors; scoped subscription tests executed via a local
harness (vstest discovery hangs in the sandbox — CI is the test leg). Not
production-ready; deploy FE+BE together after the migration.

## Purpose and evidence rules

This file records implementation facts, not aspirations. Architecture and decisions documents describe the target unless code evidence confirms implementation.

Use these evidence labels consistently:

- **Verified at current snapshot:** directly inspected files or verified build/test runs at the recorded snapshot HEAD and working tree.
- **Reported complete (not independently verified):** reported by an agent, but not independently confirmed against the relevant implementation or artifact.
- **In progress:** implementation or documentation work has started but its acceptance criteria are not yet met.
- **Pending:** work has not started or awaits an approval, decision, or required action.
- **Under review:** an implementation or artifact exists and requires independent review or acceptance.
- **Blocked:** work cannot safely proceed until a stated dependency or decision is resolved.
- **Unknown:** not inspected or insufficient evidence.

A status must describe the evidence available, not the intended architecture or an agent's confidence.

## Truth reset — 2026-12-17 (E-16, read this first)

Everything below the historical sections is dated evidence, not current fact. This section is the current snapshot; where it disagrees with older text below, this section wins.

**Heads.** Pushed and remote-verified 2026-12-17: backend master `9ef7cf7`, frontend main `837270b` (management B3/B6/B9). Local implementation trees are ahead of the pushed heads and move during parallel rounds — always re-verify HEAD and working-tree state before quoting a head. Not production-ready: production RLS activation, secrets rotation, launch plan data/prices, support contacts and legal review remain owner acts; no legal/support/plan values are recorded here because none have been supplied.

**Built and pushed by 2026-12-17:** CoreKit Identity/Tenant/Access (branch-scoped RBAC D-153, manager-created employees D-154), Subscription + Plan & Bills, Store, Catalog, Orders (dine-in QR, delivery charges/discounts/tax, receipts), Delivery module (D-148), Payments COD module (D-149), custom-domain serving (D-150), public storefront + ordering with persist-first WhatsApp handoff, Complete Menu Builder, real Deals, delivery zones + store boundary + map editor, table ordering, platform portal, mandatory city+branch location gate, category-mandatory foods, permanent product deletion (D-155…D-162). Management roadmap A1–A7 + B1–B4/B6/B8/B9 landed in the pushed heads above; remaining B-items were in flight in parallel trees at recording time.

**Storefront plan (owner-approved 2026-12-17, S+E+Q) status at recording:**

| Task | Status |
|---|---|
| S-01 public order access token (P0) | **Pushed** (BE `304554f`, FE in `837270b` ancestry) |
| S-02 anti-spam, S-05 coordinate retention, S-06 validation edges | **Pushed** (BE `9ef7cf7`) |
| E-01 scan-and-order default, E-02 guest identity, E-11 no-dead-ends | **Local, push-ready, not yet pushed** at recording time |
| E-03…E-15, E-17, E-18, S-03, S-04, Q-01…Q-17 | In progress in parallel local trees / not started — do not read as landed until a pushed head is recorded here |
| E-16 documentation truth reset | This change (local, unpushed at writing) |

**Binding wording:** delivery zones per branch are a plan entitlement (`delivery.max_zones_per_branch`); a polygon has at most **100 vertices** (D-160) — "100 configurable delivery polygons" is superseded. Scan-and-order is the table default, waiter activation optional per branch (D-161). Public receipt/status/cancel need the unguessable per-order token, never order-number+phone (D-164).

## Update — 2026-12-19/20 (printer MVP, push-ready)

**Heads at recording:** backend master `da015f7` (P1 round, CI green) with the printer-MVP contract implemented locally on top (`1fa1af1` + this docs change, push-ready, not yet pushed at writing); frontend main `0d12c88` at stack base, then owner commits `99b85f9` + `c64e765` (storefront) landed on main — the local FE stack (`1a96f20` CI-fix for the IA/shell redesign, `9911d1f` printer MVP, `d7fc090` review fixes) must reconcile onto `c64e765`, never overwrite the owner commits.

**Printer MVP (D-172):** browser printing of the customer thermal receipt + kitchen ticket (58mm/80mm device widths). Backend: branch print-policy columns + dedicated print-settings operation + receipt identity projection; additive migration `20261219181624_AddBranchPrintSettings` is **owner-applied** (in-repo only, not applied by tooling). Frontend: print actions, templates, branch/device settings, test print. **Physical bench pending:** no real thermal printer has been tested yet — paper feed/cut, driver margins and auto-print behaviour are unverified on hardware. Production remains NOT READY for the owner gates already recorded above.

## Update — 2026-12-20 (MVP readiness round MVP-01…08, local at writing)

**Baseline:** backend master `32d6ecb`, frontend main `e67931c`
(remote-verified 2026-12-20; CI badges passing, job-by-job detail
rate-limited at check time). This round is implemented locally on top
of those heads and is **not pushed at writing** — re-verify heads
before quoting; the push report supersedes this note.

**Landed in this round (code + scoped tests, sandbox evidence):**
build identity (`/version`, health + ops build stamp, FE build SHA,
Dockerfile informational version); EXIF/GPS stripping on public media
originals (private proofs untouched); per-tenant media quota
(default 500 MB, `Media__TenantQuotaBytes`, no unlimited value) +
usage visibility + ops-health disk totals; entitlement cache bound
(answers expire at the subscription's own time bound, 60-second
cross-instance TTL backstop); platform overview stock counts +
invoiced/collected/outstanding by currency (no MRR, suspended
definitions labelled); orders `(TenantId, CreatedAtUtc)` index
migration `20261220084117_AddOrdersTenantCreatedIndex` (additive,
owner-applied) + slow-query logging config (`log_min_duration_statement`,
default 1000 ms); JWT algorithm pin (HS256), NuGet lock files
(`Directory.Build.props` + per-project `packages.lock.json`), alerts
badge 99+ cap (frontend), entitlement registry reconciled at exactly
10 keys, D-172/D-173 decision files. Entitlement P2 folds: employee
seat usage wired into the downgrade guard (was always unknown/-1),
same-plan re-snapshot held when the newest version cuts below current
usage (lifecycle + settlement + credit-settled), entitlement reader
enters the explicit tenant's RLS scope (public WhatsApp handoff no
longer 404s under RLS). GAP-1/GAP-2 proof is scoped sandbox test
evidence only (QR/dine-in, checkout, import, delivery, reports
suites) — owner live click-through + physical printing remain open.
PG18: no local PG18 container in the sandbox; smoke evidence is the
CI `postgres:18` service jobs + the owner restore drill (DEPLOYMENT
appendix). Production remains **NOT READY** on the recorded
owner gates (REL-1 monitoring wiring, RLS ceremony, launch data,
live retest, physical printer bench).

## Update — 2026-12-20 (Printing module extraction, D-173)

**Heads at recording:** backend master `c6ebb69` (CI 16/16 green) and frontend main `a19d2ec` (green) are the baselines; the extraction is implemented locally on top of each, committed locally, **not pushed** at writing — re-verify heads before quoting.

**Printing module (D-173, superseding D-172's no-new-module leg):** `CoreKit.Printing` (+ Contracts) owns branch print policy (`printing.PRN_BranchPrintSettings`, no row = defaults; audit `printing.PRN_PrintingAuditLogs` preserving `branch.print_settings_updated`) and the receipt/kitchen print documents. Endpoints `GET|PUT /printing/branches/{id}/settings`, `GET /printing/orders/{id}/receipt-document` (orders.view), `GET /printing/orders/{id}/kitchen-document` (kitchen.view|orders.view, own-branch; kitchen DTO structurally has no phone/address/money, customer DTO no prep notes/discount reason). Store print columns/operation/DTO fields removed; staff `GET /orders/{id}/receipt` and public token receipt unchanged. FE print actions render from the Printing documents; templates/58/80mm/device prefs/test print preserved. **Migration sequence (owner-applied, in this order):** Printing `20261220063417_InitialPrintingModule` (guarded backfill of non-default policy) THEN Store `20261220063520_RemoveBranchPrintSettingsColumns` (DROP COLUMN IF EXISTS ×4); `20261219181624_AddBranchPrintSettings` preserved but superseded — do not apply it alone. Policied tables 75 → 77, ten module schemas. **Physical bench pending** (unchanged); production remains NOT READY for the owner gates already recorded.

## Update — 2026-12-20 (Feature Flag registry and admin workflow)

**Code heads:** backend master `52926ff` (Feature Flag registry, service, startup synchronization and paged override endpoint); frontend main `6ecb4ed` (registry-driven platform UI, lifecycle choices, override search and paging). This documentation follow-up is included in the backend push after its code commit. No migration was added.

**Architecture and inventory:** `KnownFeatureFlags` is the code-owned Feature Flag registry; startup synchronizes registered definitions idempotently, creates safe Proposed/off rows, and updates developer-owned metadata without overwriting operational settings. The production registry intentionally has zero definitions because no currently implemented feature was confirmed to require a Feature Flag. `reports.advanced` and `catalog.deals` remain subscription entitlement keys, not registered Feature Flags. Administrators cannot create arbitrary flag keys.

**Enforcement and administration:** unknown/unregistered keys fail closed; lifecycle transitions are stepwise; tenant Allow cannot expose Proposed/InDevelopment functionality; environment restrictions and required subscription entitlements remain independent gates. Feature Flag list summaries use aggregate counts; business overrides are paged and can be filtered by selected tenant. Audit remains append-only. No distributed invalidation dependency was added: the existing process-local cache/time-based refresh remains, so instantaneous cross-instance emergency-stop propagation is not claimed.

**Verification evidence:** `CoreKit.FeatureFlags.Tests` passed `36/36`; `Dastarkhwan.Integration` built with 0 warnings and 0 errors; frontend typecheck passed and focused Feature Flag frontend tests passed `17/17`; both diffs passed `git diff --check`. Full backend solution testing was interrupted before completion. Full frontend `npm run ci` failed with 380 tests across 29 files, including localStorage setup failures and other suite assertions. No authenticated browser journey or live database was available. Independent review found no P0 and confirmed the override count/search fixes. It retained a conditional rollout P1: if production contains manually configured keys absent from the empty registry, those rows remain stored and visible but evaluate off. Production data was not inspected; disposition is needed before rollout.

## Historical M0 baseline

| Field | Value |
|---|---|
| Baseline commit | `9555b8c` |
| Commit date in M0 report | 2026-10-23 |
| M0 status | Reported complete (not independently verified) |
| Evidence source | User-provided M0 inspection report |
| Scope | Historical, inspection-only baseline |

`9555b8c` is a historical baseline, not the current repository HEAD. Its findings must not be presented as current implementation facts without checking later changes.

## Current repository snapshot

| Field | Value |
|---|---|
| Latest inspected commit | HISTORICAL: `e12269f` (2026-12-13). Current heads are in the Truth reset section at the top of this file. |
| Commit date | 2026-12-13 |
| Repository evidence | Store ST-01..ST-09, Catalog (`D-076`..`D-078`), and the RLS gate package (`D-079`..`D-087`, including `CoreKit.PostgresSecurity.Tests`) are merged on `master` through `bedd690`. The Phase 2 held `.github/workflows/ci.yml` (web-editor landing pending; workflow files cannot be pushed by tooling) defines 13 test suites with floors totaling `3,032`, re-based 2026-12-13 to executed counts. Subsequent working-tree fixes address the `bbbeb39` `TenantScopeEndpointExtensions` platform-admin regression, `/catalog/import` 6 MB body limit, XLSX formula neutralization, `PlatformAuthService.ResetMfaAsync` guarded update + `secver` cache eviction, Subscription lifecycle per-row transaction isolation, advisory locks on trial/grace extension, member add, and role creation, `ConfirmImportAsync` hoisted scope checks, outbox recovery (`RetryLater` / `SkipDeadLetterAsync` / `RequeueDeadLetterAsync`), `HashGen` masked/stdin input, `StoreSystemCall`/`CatalogSystemCall` fail-closed guards, `/onboarding/business` token re-issue + `POST /identity/auth/switch-tenant`, and `ForwardedHeadersStartupCheck` / opt-in RLS DB-role startup checks. |
| Local HEAD | `bedd690` (`master`) |
| Local working-tree status | Modified in working tree (pending test execution outside sandbox and independent review before commit/push). |
| Source inspection baseline | `bedd690` |
| Documentation snapshot | 2026-12-07 |
| Scope | All nine modules (Identity, Access, Tenant, Subscription, Store, Catalog, Orders, Delivery, Payments), `Dastarkhwan.Integration`, `Dastarkhwan.Web`, the Dastarkhwan-Web SPA, `HashGen`, and repository documentation. Rows below the snapshot table are dated historical evidence; the 2026-12-07 snapshot text that follows is retained as history, not current fact. |

Historical baselines preserved: `fc4a08976b737d47464365477944e9c5cd328b42` (2026-11-28, `chore: update ports to 5000/5001 in launchSettings and Postman files`), `3c562cf` (2026-11-24, P0 refactoring baseline), `d641921` / `1eef3be` (2026-11-22, P5 atomic refresh rotation), `7ed4c61fca8b06f35a0e2f1ce5f806ae22ad0043` (2026-11-13, `docs(governance): accept D-017 automation and align agent guidance`), `c9dbbe12e4611883ad4374f84067efc99b03ff29` (2026-11-15, `update the current sate and road map`), `7115b14b9d90da5617e55836283e8d5dd00810db` (2026-11-15, `docs(governance): synchronize core documents with baseline 1c832de`), and `1c832de9710630fc9f0e8bbffd43ca08fe382c2d` (2026-11-15, `Fix Tenant membership revocation -> Access cache consistency`).

## Earlier baseline verification (before M6, 2026-12-03)

The results below are retained as historical evidence for baseline `4832a31b14806c2ff273261e9ba9f05ab1010b44`; they do not describe the current M6 working tree.

| Project | Command | Outcome | Notes |
|---|---|---|---|
| Solution build | `dotnet build Dastarkhwan.slnx --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=C:\Users\hp\AppData\Local\Temp\DastarkhwanReviewBuild\` | Succeeded (`0` warnings, `0` errors) | All solution projects built; output was isolated from locked repository `bin` files. |
| All test projects | `dotnet test Dastarkhwan.slnx --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=C:\Users\hp\AppData\Local\Temp\DastarkhwanReviewBuild\ -e COREKIT_SOLUTION_DIR=D:\waqas-dba\Dastarkhwan` | Passed `806/806` (`0` failed, `0` skipped) | Access `243`, Architecture `85`, Identity `162`, Tenant `304`, Integration `12`; serial run. |
| Focused test additions | Included in full solution run above | Passed | Seven platform ingress middleware tests and one tenant slug migration downgrade SQL-generation test. |

> **Note:** No live PostgreSQL database was used. PostgreSQL RLS policies are not present in the repository, `Access:Rls:Enabled` remains false, and migration SQL was generated but not applied. Passing unit tests do not verify PostgreSQL advisory locks, RLS enforcement, or production migration behavior.

## Current M6 verification (2026-12-03) — superseded 2026-12-04

> **Superseded (2026-12-04):** the paragraph below describes the pre-commit working-tree state at `f2f2b65` and is retained as historical evidence only. Current facts: Subscription is committed and pushed to master through the D-030…D-034 rounds (master `90ab289`); the Subscription suite stands at ~31 tests; CI run #144 was fully green at `848/848` tests, and a new CI verdict on `90ab289` is pending. The multi-role Deep Review of `90ab289` (2026-12-04) found no P0/P1 issues; its fix-now bundle is D-035.

Baseline HEAD: `f2f2b652d4c92baca71a57b97e5b4d3628117f64`. The complete solution build succeeded with `0` warnings and `0` errors. `dotnet test Dastarkhwan.slnx --no-build --no-restore --verbosity minimal -m:1 -nr:false -e COREKIT_SOLUTION_DIR=D:\waqas-dba\Dastarkhwan` passed `832/832` tests: Access `243`, Architecture `98`, Identity `162`, Subscription `10`, Tenant `307`, Integration `12`.

Subscription EF checks report no pending model changes. A PostgreSQL migration script was generated using a placeholder design-time connection value; it was inspected for Subscription schema/history, concurrency fields, and tenant/plan consistency foreign keys. It was not applied. No live PostgreSQL database was used.

## Findings at the current snapshot

| Area | Status | Evidence and limitations |
|---|---|---|
| Architecture tests | **Verified at current snapshot** | `CoreKit.Architecture.Tests` passes `148/148` (CI #189). Subscription references only `Subscription.Contracts` and the trusted tenant context contract; `Dastarkhwan.Integration` composes the six modules and their public contracts; `Dastarkhwan.Web` remains the single host. |
| Access implementation | **Verified at current snapshot** | Services, endpoints (`AccessWritePolicy` rate-limited `20/min`), audit, background execution context (`AccessBackgroundContext`), and `RlsContext` exist. `AccessMembership` resolves membership via `IScopeMembershipProvider` (`PlatformScopeMembershipProvider` built in; `TenantScopeMembershipProvider` registered by Integration per D-020). Permission definitions declare tenant/platform/shared scope and are filtered during role validation and access resolution. Last verified `CoreKit.Access.Tests`: `243/243`. |
| Access migrations | **Under review** | Committed migrations under `CoreKit.Access/Migrations/` (including `20261129131723_AddAccessCacheInvalidations` and retained projection history `20261115151925_AddAccessMembershipProjection`, `20261116043029_AddAccessMembershipStreamAndFreshness`). Snapshot consistency tests pass; live PostgreSQL migration execution not re-run in this pass. |
| Identity | **Verified at current snapshot** | Uses thread-safe `JsonWebTokenHandler`, `secver` JWT claim validation (30s cache), atomic refresh-token rotation + family replay revocation, 5-attempt / 15-minute lockout returning `InvalidCredentials` during lockout (`F-04`), `AdministratorGuard` PostgreSQL advisory lock on user deactivation/deletion, PII-safe email logging, and bulk outbox dispatch claiming. Last verified `CoreKit.Identity.Tests`: `162/162`. |
| Identity registration validation and transactional email templates | **In progress** | On baseline `65225bdd503bdb500e8ce9489e0a4cb483559616`, public registration now uses a registered FluentValidation validator while preserving the service result contract and password policy. Verification and password-reset HTML is rendered from compiled Razor views in `Dastarkhwan.EmailTemplates`; the existing provider adapters consume the rendered body. Web and Architecture project builds succeeded (0 warnings, 0 errors each). Automated tests and independent review have not been run. |
| Identity migrations & RBAC removal | **Under review** | `RemoveIdentityRbacTables` drops legacy Identity RBAC tables; Identity no longer references Access or exposes RBAC endpoints. Snapshot/model build passes; live DB verification separate. |
| Tenant | **Verified at current snapshot** | `CoreKit.Tenant.csproj` references only `CoreKit.Tenant.Contracts`. Tenant resolution validates membership server-side. Tenant slug was removed by `20261203051846_RemoveTenantSlug`. `TenantService` uses case-insensitive duplicate-name checks on create and rename (HEAD `f2f2b65`), but the database has no unique normalized-name constraint, so concurrent writes can still race; tenant GUID remains the stable identity. `CoreKit.Tenant.Tests` passes `307/307`. |
| Tenant–Access integration | **Verified at current snapshot** | D-020 direct queries implemented via `IScopeMembershipProvider` (`TenantScopeMembershipProvider` -> `ITenantMembershipReader`). `TenantCreatedToAccessProvision` provisions default/Owner roles, role reconciliation batches missing scope templates, and tenant write limits partition by user or client IP. Integration tests pass `12/12`. |
| Platform authorization | **Under review** | `/platform/*` is mapped only for configured platform hosts and requires `PlatformBearer` (audience `Identity:Jwt:PlatformAudience`); `/platform/auth` uses password + TOTP and issues 10-minute access-only tokens. In non-Development environments, platform requests now require a configured trusted proxy and `X-Forwarded-Host`; `RequireHost` matches the forwarded host. The proxy must replace client-supplied host-forwarding values. The complete integration test project passes `12/12`, including focused middleware coverage; end-to-end ingress behavior still needs deployment verification. Independent review and manual admin-host/MFA verification remain. |
| Tenant isolation & RLS | **Verified at current snapshot** (app-layer isolation); RLS package **complete, activation Pending** by decision (D-033 go-live gate) | App-layer isolation is uniform and fail-closed, by module shape: Tenant resolution validates membership server-side; Subscription, Store and Catalog carry the D-030 fail-closed tenant query filters plus service-layer permission guards; Tenant — a platform-level registry whose services authorize by explicit tenant id through `TenantAccessGuard` — carried service/guard isolation only until this round, and gained the same fail-closed EF filters on its four tenant-owned sets in D-081 (its guard-authorized repository/outbox primitives bypass them explicitly with named predicates); payment-reference uniqueness is database-enforced (D-031). Accuracy correction (audit F-05): no production DbContext derives from `TenantAwareDbContext` — it is a test-support base only; do not cite it as a production enforcement layer. The RLS gate package was completed by D-079..D-087: all 56 model tables classified in `docs/database/RLS-IMPLEMENTATION-PLAN.md` §2.3, six `AddRowLevelSecurityPolicies` migrations written (45 policies, unapplied), the role script (`docs/database/sql/create-app-role.sql`) covering seven schemas at least privilege, interceptors registered on all seven contexts. `Access:Rls:Enabled` still defaults to `false` in shipped configuration and no database has the policies applied — activation is the owner's §9 checklist act, and the interceptor alone is still not row-level protection until then (when `Access:Rls:Enabled` is `true` in non-Development, startup verifies the DB role has neither `rolsuper` nor `rolbypassrls`, and `Access:Rls:RequireInProduction` enables hard startup enforcement). |
| Subscription (M6) | **Verified at current snapshot** | `CoreKit.Subscription` and `.Contracts` own plan/version management, fixed monthly/annual pricing, typed entitlements and tenant overrides, trial/lifecycle, invoices/manual payment review, audit, tenant/platform APIs, entitlement reader, and retry-safe lifecycle processing. Executed-verified in CI (suite 101/101 within run #189's 1,433/1,433). No secure file-storage contract exists, so payment-proof uploads are deferred (owner deferral). |
| Store (M8) + Catalog | **Verified at current snapshot** | Store ST-01..ST-09 complete (one store per tenant, branches, hours, channels, sections/tables/QR, public API at `/s/{slug}`), executed-verified at CI #178 (1,317/1,317). Catalog complete (products/menus/publishing snapshot, Excel import/export, public menu + order validator), independent review findings F-1..F-5 closed by D-078, executed-verified at CI #188/#189 (Catalog 86/86). |
| Later product modules (M7, M9–M14) | **Built (2026-12-13)** | Custom-domain serving (D-150), guest checkout, Orders, Delivery module (D-148), COD-only Payments (D-149), dine-in QR, public storefront, tenant workspace and platform portal are built and pushed (backend `e12269f`). Marketplace is not part of the product. Remaining gates are owner/deployment items (RLS activation, secrets, production migrations, plan data/prices) — see the Phase 2 owner-action register. |
| Committed-secret follow-up | **Unknown** | Historical M0 finding carried forward. No new evidence of secret rotation or Git history remediation recorded. |

## Completed audit and architecture items

| Item | Status | Evidence |
|---|---|---|
| B1–B6, M1, M3, M5, M7, REV-01..REV-30, C-01..C-05 | **Verified at current snapshot** | Consolidated fixes verified in source: Development-only `DevEmailInbox`, shared `IMemoryCache` without `SizeLimit`, idempotent `AccessBootstrap`, Identity/Tenant outbox durability with single registrations and bulk claim dispatch, `AdministratorGuard` + `PlatformMembershipService` + `TenantMembershipService` advisory locks, `Tenant:Resolution:ExcludedPathPrefixes` (`/identity`, `/access`, `/tenants`, `/onboarding`, `/platform`, `/health`), ProblemDetails factory + middleware fallback, `secver` JWT validation + `JsonWebTokenHandler`, `TryRotateAsync` atomic refresh rotation, placeholder JWT key rejection, `TenantMemberOwnershipChangedToAccessMaintenance` cache invalidation |
| D-03 — JWT revocation / `secver` | **Implemented (policy choice closed at `secver`)** | `TokenService` emits `secver`; JWT bearer validates it (30s cache). Access JWTs remain valid up to expiry unless `SecurityVersion` changes; Owner may decide later if explicit per-JTI logout blocklisting is desired |
| D-18 — Rate limiting on tenant and access write endpoints | **Implemented (single process)** | `AccessWritePolicy`, `TenantWritePolicy`, and platform policies use in-process fixed-window limiters. Limits are per application instance; a multi-instance deployment needs a shared limiter or edge enforcement before treating them as global quotas. |
| P1A–P1C / D-019->D-020 / `a531249` refactoring | **Verified at current snapshot** | `CoreKit.Identity`, `CoreKit.Access`, `CoreKit.Tenant` each reference only their own `*.Contracts`; no projection runtime code remains; `Dastarkhwan.Web` is the sole composition host (`CoreKit.SampleHost` removed) |

## Milestone status

| Milestone | Status | Notes |
|---|---|---|
| M0 — Repository baseline | Reported complete (not independently verified) | Historical inspection report at `9555b8c`. |
| M1 — Essential architecture decisions | In progress | Accepted decisions in `decisions.md`; docs refreshed on 2026-12-03 against HEAD `f2f2b652d4c92baca71a57b97e5b4d3628117f64` plus the current working-tree changes. |
| M2 — Module foundation | Verified at current snapshot (local suite) | Module implementation boundaries are enforced by `CoreKit.Architecture.Tests` (`98/98` passed); Subscription consumes Tenant only through its public context contract. |
| M3 — Identity | Verified at current snapshot (local suite) | Last baseline run: `CoreKit.Identity.Tests` `162/162`; PostgreSQL advisory lock & production email provider runtime checks remain unverified. |
| M4 — Access | Verified at current snapshot (local suite) | Last baseline run: `CoreKit.Access.Tests` `243/243`; legacy projection migrations remain in history with no runtime projection code. |
| M5 — Tenant and Store | **Verified at current snapshot** | Tenant executed-verified in CI throughout; Store ST-01..ST-09 complete and executed-verified at CI #178 (1,317/1,317). |
| M6 — SaaS Subscription (`CoreKit.Subscription`) | **Verified at current snapshot** | Executed-verified in CI (most recently within run #189, 1,433/1,433). |
| M8 — Store + Catalog | **Verified at current snapshot** | Store complete (above); Catalog complete, D-078 review fixes landed, CI #188/#189 green (Catalog 86/86). |
| M7, M9–M14 | Built (see Truth reset 2026-12-17) | Marketplace (M13) is not part of the product. The earlier "Pending / Not started" text contradicted the Built row above and is corrected. |

## Deferred decisions (reset 2026-12-17)

Decided and no longer deferred: one tenant → one store → one or more branches; COD-only payments, no online payment/provider (D-149); storefront stack locked (React+TS+Vite+Tailwind+shadcn SPA, no SSR/Next); custom-domain serving built (D-150); marketplace excluded. Still genuinely open (owner): production RLS activation, plan values/prices incl. `delivery.max_zones_per_branch` and per-branch employee limits, support contacts, legal text/review, production map tile provider, monitoring repo/hosting/SMTP/backup wiring, token-lifetime settings placement.

## Security follow-up — committed secrets

- M0 reported that `appsettings.Development.json` was present in an early commit before removal.
- Treat any credentials, signing keys, connection strings, or API keys ever committed as compromised; rotate active values and store them outside source control.
- Do not print secret values in reports.

## Current agent allocation

The current agreed operating allocation is defined in `ai-tasks.md` §1 and `AGENTS.md`:
- ChatGPT Account 1 (PM/Coordinator), OpenCode (default primary implementer), Kilo (alternative implementer), ChatGPT Account 2 (independent read-only reviewer), Kimi (architecture discussion/critique), DeepSeek Web (research/prep only), OpenHands (exploration/planning/isolated task when assigned), Claude (reserve), DeepSeek Harness (unavailable), User (Project Owner & final authority).

Only one agent may modify the shared working tree at a time. Routine implementation automation is governed by accepted decisions D-017, D-007, and D-008.

## Next proposed work

1. Finish and push the owner-approved storefront S+E+Q plan and remaining management B-items; record pushed heads in the Truth reset section as they land.
2. At go-live, execute the RLS Activation Checklist (`docs/database/RLS-IMPLEMENTATION-PLAN.md` §9) — owner act per D-033 — together with the remaining operational gates (secrets rotation, platform-host/MFA ceremony, backup/restore drill, and setting `Access:Rls:RequireInProduction=true`).
3. Owner launch data: plan values/prices, support contacts, legal review (values not invented in docs).

## Update log

| Date | Change | Evidence |
|---|---|---|
| 2026-12-20 | Feature Flag registry and administration workflow pushed (backend code `52926ff`, frontend `6ecb4ed`; this docs follow-up records the pushed heads) | Feature Flag tests `36/36`, Integration build 0 warnings/errors, focused FE tests `17/17`, FE typecheck; live DB/browser and full-suite evidence limitations recorded above |
| 2026-10-23 | M0 baseline inspection findings recorded | User-provided report for commit `9555b8c` |
| 2026-11-15 | `DK-DOCUMENTATION-SYNC-04` / `FINALIZE-05` / `FINALIZE-06` synchronized core docs around `1c832de`–`c9dbbe12`; removed SharedKernel | Git/source inspection |
| 2026-11-24 | P0–P9 refactoring baseline verified at `3c562cf` | Build/test run at `3c562cf` |
| 2026-12-03 | M6 Subscription backend added to local working tree | Full solution tests `832/832`; EF model has no pending changes; migration SQL generated and not applied |
| 2026-12-04 | Tenant isolation & RLS status corrected: Subscription query filters and service-layer guards (D-030) and DB-enforced payment-reference uniqueness (D-031) recorded as landed; RLS reclassified from "in progress" to a D-033 hard go-live gate with an implementation plan | Source inspection at master `aee902a`; decision records D-030, D-031, D-033; `docs/RLS-IMPLEMENTATION-PLAN.md` |
| 2026-12-04 | Subscription completion round (D-040): platform payments-due report added — `ListDuePaymentsAsync` + `GET /platform/subscriptions/payments/due` listing every unsettled invoice cross-tenant, most overdue first, with amount due and days overdue; subscription customizability confirmed as existing platform capability (plans/versions/prices/currency/trial days, features, per-tenant overrides, payment instructions) | Source inspection at master `319b248`; decision record D-040; 5 new Subscription tests (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | Platform grace-extension round (D-041): per-tenant (per-store) grace extension added — `ExtendGracePeriodAsync` + `POST /platform/subscriptions/{tenantId}/grace-extension`, accumulated `TenantSubscription.GraceExtensionDays` (migration `20261204150838_AddSubscriptionGraceExtension`), lifecycle adds the accumulated days wherever grace begins, an in-grace grant shifts the running grace end, and an Expired subscription is revived into PastDue with a fresh grace window of the granted days (owner's widening of the original rule); only Cancelled stays rejected. The accumulated extension is consumed by one grace episode and then resets to 0 (owner's consume-once decision after the independent review's P2): reset when a payment settles a PastDue subscription back to Active and when grace lapses into Expired, while a grant banked while Active survives ordinary renewals until its first episode | Decision record D-041; build 0/0; EF `has-pending-model-changes` clean; 11 new Subscription tests (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | Renewal-terms round (D-042): at renewal a subscriber moves to the plan's current terms — the newest published effective version's price and default grace — staying on the same plan. `ProcessDueAsync` resolves the newest published effective version of the current plan (through the existing `PublishedVersionAsync` purchasability resolution) and re-snapshots version/price/currency/grace before pricing the renewal invoice; no published effective version falls into the existing renewal-blocked outcome. `RenewAsync` prices from the same current terms (or fails plan-unavailable), and settlement of a renewal invoice applies the matching version move so paying before the worker runs no longer leaves the row on the old terms for an extra cycle. Platform custom agreements keep their negotiated `AgreedPrice` at renewal (recognised through the agreement fields — the stored price differing from the subscribed version's catalogue price) while version identity and default grace still move; `GraceExtensionDays` (D-041) is untouched by the move | Decision record D-042; build 0/0; no schema change (EF model unchanged); 7 new Subscription tests (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | Fixed-cycle & owner-alert round (D-043): billing cycles are now fixed-day through the module's single `AddCycle` computation — monthly 30 days, annual 365 — prospective only, periods still rolling contiguously from the activation anchor (no calendar drift: Jan 31 → Mar 2 → Apr 1). The lifecycle now decides two tenant-owner payment alerts — payment-due when a renewal leaves a paid subscription PastDue owing an invoice, and grace-ending when a PastDue grace window closes within `SubscriptionOptions.GraceReminderLeadDays` (default 2) — collects them during the sweep and dispatches them after the transaction commits through the new `ISubscriptionAlertSender` Contracts port, best-effort, deduped by alert-sent entries in the existing audit log (one per invoice / one per grace episode). The delivery bridge is deliberately NOT built: `Identity.Contracts` exposes no user-email contract (status-only `IUserStatusReader`) and the host email capability (`IIdentityEmailSender`) sends only verification/password-reset token messages, so no sender is registered and the mechanism is complete but inert until those Identity-side contracts land — no Subscription change will be needed then | Decision record D-043 (including the recorded bridge stop); build 0/0; no schema change (EF `has-pending-model-changes` clean); 8 new Subscription tests (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | Alerts-and-phone-login round (D-044): the owner's settled alert channels replace the D-043 email-bridge plan — alerts show **in the tenant portal** and WhatsApp is a **manual share** from the platform portal, automation deferred. Subscription gains the tenant alert inbox: `TenantAlert` → `SUB_TenantAlerts` (migration `20261204171235_AddTenantAlerts`, D-030 tenant query filter, composite FK to the invoice), persisted wherever the lifecycle collects a D-043 alert (payment-due inside the lifecycle transaction; grace-ending against the committed episode), deduped by the alert-sent audit entry OR the inbox row itself so it fills exactly once per episode with no sender registered; tenant surface `ListTenantAlertsAsync` / `GetUnreadAlertCountAsync` / `MarkAlertReadAsync` (cross-tenant id → not-found) at `GET /subscription/alerts`, `GET /subscription/alerts/unread-count`, `POST /subscription/alerts/{id}/read` under `subscription.view`. The platform dues response gains `OwnerWhatsAppUrl`, composed at the Integration endpoint layer (`DuePaymentShareEnricher`: tenant owner via Tenant.Contracts membership → phone via the new Identity.Contracts `IUserContactReader` → wa.me URL with the reminder prefilled from the dues row's fields; null when owner/phone unknown; owners resolved once per distinct tenant). Identity (first change of this sequence): `MobileValidator` now normalizes Pakistani mobiles to E.164 (`03…` / `923…` / `+923…` → one `+92…` stored form on every write path — registration, user create/update, seeder); signup keeps email + phone mandatory with **email-only verification**; **login accepts email OR mobile** (identifier resolved by shape, generic `auth.invalid_credentials` on every failure, risk gate keyed by the normalized identifier, password/lockout/confirmation gating unchanged). No Identity migration: the mobile columns and unique filtered index already existed, and EF reports no pending model changes for either context | Decision record D-044; full-solution build 0/0; EF `has-pending-model-changes` clean for Identity and Subscription; 19 new tests (24 cases) across Identity, Subscription and Integration plus the rewritten MobileValidator suite (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | Fix-first bundle (D-045), taken alone before Store ST-01 on the Project Owner's direction: (1) the cash recorder's unique-violation check now delegates to the module's single chain-walking `SubscriptionService.IsUniqueViolation` (its one-level copy and its false "mirrors SubscriptionService" comment are deleted), and the platform exception handler's constraint check walks the chain the same way, so a wrapped PostgreSQL 23505 on the cash path maps to the 409 `subscription.payment_pending` conflict instead of a 500; (2) the Web host's direct use of `SubscriptionDbContext` is now an explicit `CoreKit.Subscription` ProjectReference plus the matching `ModuleBoundaryMatrix` allowlist line (Architect F-2 — the reference previously existed only transitively through Integration); (3) the "Owner" role template has exactly one definition site — the Web host's `AddProductPermissions` now carries the full 19-permission owner set (business + Access + tenant-management + subscription), Integration declares permissions only, and Access.Tests' production-catalog mirror pins the single template and its exact set while Integration.Tests pins that Integration defines no templates (provision-once semantics unchanged: the composed catalog's Owner permission union and role name are identical, so already-provisioned tenants are untouched; only the description for future provisionings is now the Web host's text); (4) cheap test pins landed: the D-042 settle-guard rejecting branch (a stale-priced same-plan renewal invoice settles without moving the row), the D-044 shared per-account lockout across phone/email identifiers, `IsWithinLimitAsync` + Unlimited entitlement resolution, `ListAuditAsync` shape/scoping/paging, plus the two cash-path race tests (wrapped 23505 → 409; wrapped 23503 → surfaces). No pin was deferred | Decision record D-045; full-solution build 0/0; no schema or model change (no EF check required — no model touched); 8 new tests plus one rewritten (compile-verified locally — the sandbox cannot execute the test host; first executed verdict is CI or the owner's Windows run) |
| 2026-12-04 | CI fix (D-046): CI run #160 on master 442bebd gave the first executed verdict on D-041..D-045 — build 0/0, secret-scan passed, Identity suite 186 of 187 — and its single failure was a wrong expectation in the D-044 test Login_RequiresConfirmedEmail_ForBothIdentifiers, which asserted Validation + validation.failed for the unconfirmed-email login gate while the module's pre-existing documented contract is Forbidden (403) + auth.email_not_confirmed, returned identically on the shared post-resolution path both identifiers converge on. The two assertions are corrected to the real contract; production code is untouched. Because the Identity step failed, run #160's Access, Tenant, Subscription, Architecture and Integration suites and the composed smoke test did not execute; their executed verdict rides on the next run after this fix lands | Decision record D-046; CI run #160 (Actions run 47393586731) log read directly; test-only change — no production code, no schema, no EF model |
| 2026-12-04 | CI test corrections (D-047): CI run #161 on master 9d5956d executed Identity 187 of 187, Access 244 of 244, Tenant 307 of 307 and Subscription 74 of 80. The six Subscription failures were three test-defect classes, each traced in source: two D-041 grace tests still expected calendar-cycle dates after D-043's fixed 30-day cycle moved the period start one day earlier; three consume-once and banked-extension tests paid their renewal invoice reusing the activation payment's idempotency key and reference, correctly drawing subscription.idempotency_conflict; and the partial-balance dues fixture (Paid 400 of Total 1000) tripped CK_SUB_Invoices_Balance only because EF Core stores SQLite decimals as TEXT, making the harness check lexicographic (on PostgreSQL the columns are numeric and the fixture is valid). All six tests are corrected (D-043 dates, distinct renewal reference and key, Paid 100 fixture with the artifact commented); production code untouched. Architecture, Integration and the composed smoke test still await their first execution behind a fully green build-and-test job | Decision record D-047; CI run #161 (Actions run 47395620518) full failure blocks read; test-only change — no production code, no schema, no EF model |
| 2026-12-04 | Store foundation ST-01 (D-048) on local branch feature/store-st01-2026-12-04 (from ed9b903 = master 9da492a; not yet pushed): the FINAL model — one tenant owns exactly one store — is implemented as new CoreKit.Store + CoreKit.Store.Contracts + CoreKit.Store.Tests. Store carries TenantId with UNIQUE(TenantId) plus the repo's pg_advisory_xact_lock creation serialization (AccessUnitOfWork precedent), a full profile (public Phone + WhatsAppNumber, non-unique per the owner's contact-number model; logo/cover as URL fields), the validated lifecycle Draft → Active ⇄ Suspended → Closed with tenant-scoped audit, and a globally unique slug with permanent aliases for retired slugs. StoreDbContext follows Subscription's sealed pattern with D-030 fail-closed tenant filters; service guards mirror D-030 (fresh authority on writes); migration 20261204185314_InitialStore creates schema store (STO_Stores, STO_StoreSlugAliases, STO_StoreAuditLogs) with has-pending-model-changes clean. Store registers FIRST-CLASS in Web's ServiceComposition (AddStore; not hidden in Integration, which contributes only the permission bridge, catalog declarations and the /store endpoints); store.view/store.manage join the canonical Owner template (19 → 21, D-045 pin tests updated). The entitlement-fencing rule is recorded as binding for ST-02/ST-04 (branch creation consumes only GetEntitlementAsync for StoreFeatureKeys.MaxBranches = store.max_branches, absent = 0 fail closed, GetNumericLimitAsync banned in Store code); the platform must define the feature via its API — no code seeding precedent exists. Solution build 0 warnings / 0 errors; 24 Store tests added, compile-verified only — the executed verdict rides on the next CI run after push approval | Decision record D-048; assessment DK-STORE-REQUIREMENTS-AND-DEPENDENCY-ASSESSMENT-01 (ST-01 roadmap line); dotnet build Dastarkhwan.slnx 0/0; dotnet-ef migrations has-pending-model-changes: no changes |
| 2026-12-06 | Catalog module completed and executed-verified (D-076 build, D-077 CI fix, D-078 independent-review fix round): CoreKit.Catalog on master `6a66a8a` → `a1bc465`, CI #188/#189 fully green at 1,433/1,433 (Catalog 86/86) | Decision records D-076..D-078; CI runs #185–#189 |
| 2026-12-06 | PostgreSQL/RLS production security audit (read-only, baseline local `b210c62` with the `ci.yml` divergence recorded as a formal exception): verdict **Not Production Ready** — Critical 0 · High 3 (no RLS policies exist; Catalog omitted from the gate package; DEPLOYMENT §3 covers only 4 of 6 contexts) · Medium 5 · Low 7 · Info 4; reconciled inventory 50 model tables; 6 of 11 go-live gates failing | `~/workspace/Dastarkhwan-PG-RLS-Security-Audit-2026-12-06.md` |
| 2026-12-06 | RLS gate-completion Phase 1 (D-079, local branch `feature/rls-gate-completion-2026-12-06`): classification extended to all 50 tables; five `AddRowLevelSecurityPolicies` migrations written (39 policies, unapplied); role script covers six schemas with least-privilege tightening; savepoint-rollback invalidation + interceptor constructor fix; Development parity flag. Independent review SHIP. Shipped `Access:Rls:Enabled` remains `false` — activation is the owner's §9 act | Decision record D-079; build 0/0; EF `has-pending-model-changes` clean for all six contexts; tests compile-verified only |
| 2026-12-06 | RLS gate-completion Phase 2 (D-080): DEPLOYMENT.md migration procedure extended to all six DbContexts with the owner-role/F-17 note and the §7 drill table name corrected; the compose-vs-appsettings role story made coherent by documenting `appsettings.Production.json`'s `dastarkhwan_app` as the post-activation target (compose change itself remains activation-time); compose `.env.example` template added; this file refreshed from its stale 2026-12-04 snapshot | Decision record D-080 |
| 2026-12-06 | RLS gate-completion Phase 3 (D-081): Tenant gained fail-closed EF query filters on its four tenant-owned sets (Members combined with the soft-delete leg), with every guard-authorized repository/outbox query bypassing explicitly on named predicates (registry pattern); TenantDbContext registration unpooled so the scoped ICurrentTenant cannot be captured across scopes; the platform-scope item is now established only after the platform permission check passes (F-06), with the ClaimsAccessScopeContext comment corrected to the deliberate platform-first precedence its pinned test describes; the duplicated `"tenant_id"` item key is pinned equal across Tenant/Access (F-11) | Decision record D-081; build 0/0; EF `has-pending-model-changes` clean; 11 new tests compile-verified only |
| 2026-12-06 | RLS gate-completion Phase 4 (D-082): new `CoreKit.PostgresSecurity.Tests` project (31 facts) lands the plan §7 verification suite — per-class scratch databases built from the REAL migrations of all six contexts (never `EnsureCreated`), the app-role script applied per database, tenant scenarios executed AS `dastarkhwan_app`, covering audit §K scenarios 1–19 incl. the F-09 savepoint proof and the least-privilege grant pins; project added to the solution and the Architecture inventory; CI step + guard floor 31 prepared out-of-repo for the owner's web-editor pass | Decision record D-082; build 0/0; suite compile-verified only — first executed verdict comes from CI |
| 2026-11-28 | `DK-DOCUMENTATION-ARCHITECTURE-ALIGNMENT-01` reconciled docs against HEAD `fc4a089` (D-020 direct queries) | Source inspection at `fc4a089` |
| 2026-12-01 | Deep application review, bug/security/performance/architecture fixes across Identity, Access, Tenant, Integration, Web, and all 5 test projects against HEAD `a531249`; updated `architecture.md`, `decisions.md`, `roadmap.md`, and `current-state.md` to reflect `IScopeMembershipProvider` module isolation, `TenantMemberOwnershipChangedToAccessMaintenance` cache invalidation, `AccessWritePolicy`/`TenantWritePolicy` rate limiting, advisory locks, F-04 anti-enumeration lockout, and full green local verification | `Dastarkhwan.Web` build (`0` warnings, `0` errors); `CoreKit.Identity.Tests` `152/152`; `CoreKit.Access.Tests` `226/226`; `CoreKit.Tenant.Tests` `358/358`; `CoreKit.Architecture.Tests` `85/85`; `Dastarkhwan.Integration.Tests` `2/2` (`823/823` total) |
| 2026-12-07 | Multi-model review verification and remediation pass (`D-088`, baseline `bedd690`): fixed `bbbeb39` `TenantScopeEndpointExtensions` platform-admin scope regression, `/catalog/import` 6 MB body limit, XLSX formula neutralization, `PlatformAuthService.ResetMfaAsync` guarded update + `secver` cache eviction, `SubscriptionLifecycleOperations.ProcessDueAsync` per-row transaction isolation, advisory locks on `ExtendTrialAsync`/`ExtendGracePeriodAsync`/`AddMemberAsync`/`AccessRoleService.CreateAsync`, `ConfirmImportAsync` hoisted scope checks, `IdentityOutboxTransport` missing-handler `RetryLater`, `TenantOutboxDispatcher` `SkipDeadLetterAsync`/`RequeueDeadLetterAsync`, `TryStartTrialAsync` false-success fix, Catalog/Store `ListAuditAsync` `AsNoTracking()`, `HashGen` masked/stdin input, `StoreSystemCall`/`CatalogSystemCall` fail-closed guards, `/onboarding/business` token re-issue + `POST /identity/auth/switch-tenant`, `ForwardedHeadersStartupCheck` proxy gate + opt-in RLS DB-role verification, and synced `README.md`, `architecture.md`, `roadmap.md`, `decisions.md`, `current-state.md` | Decision record `D-088`; `dotnet build Dastarkhwan.slnx --no-restore` (`0` warnings, `0` errors); test execution pending outside sandbox (`testhost` blocked in sandbox) and independent review pending |

| 2026-12-12 | Delivery module extraction (D-148, baseline `f949fcc`, working tree): `CoreKit.Delivery(.Contracts/.Tests)` owns branch delivery settings, quotes, rider assignment, delivery fulfilment + history and board reads; Store/Orders delivery columns, operations and routes removed; migrations backfill then drop (Delivery migrates before Store/Orders); public DTO and placement error shapes unchanged | Decision record D-148; scoped reflection-runner totals in the handover report (sandbox testhost cannot connect); CI is the executed verdict |

| 2026-12-12 | Branch-scoped RBAC (D-153, baseline `d9b9140`): Platform+Tenant+Branch scopes (Store not a scope), closed branch-allowable permission set, per-branch Branch Manager/Cashier/Waiter/Kitchen templates, assignment=membership via Integration branch provider, `X-Branch-Id` selection + `IBranchAccessGuard` resource checks across Orders/Catalog/Store/Delivery/Payments, tenant-wide surfaces stay tenant-only, `/access/me` branches + my-branches/branch roles/staff API, member lookup + confirmed-email eligibility (`tenant.user_not_eligible`), A-09 switch/default rejects non-Active tenants, check-constraint migration `20261212082907_BranchScopeAccess` (in-repo only). RLS branch policy leg deferred as a production-activation gate (see D-153 §5) | Decision record D-153; full-solution build 0 errors; new Access/Tenant tests compile-verified (sandbox test host cannot connect); CI is the executed verdict |

## Update rules

- Before updating this file, verify actual HEAD and local working-tree state and inspect relevant code.
- Record commit hash, date and file paths or test names as evidence where possible.
- Distinguish target design, accepted decision and implemented behavior.
- Do not mark tests, builds, migrations or database operations complete unless the result was observed.
- Never include passwords, tokens, signing keys, connection strings or secret values.
- Keep this file concise. Detailed architectural rules belong in `architecture.md`, decisions in `decisions.md`, and work queues in `roadmap.md` and `ai-tasks.md`.
