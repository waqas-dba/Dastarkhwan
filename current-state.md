# Current State — Dastarkhwan / CoreKit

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
| Latest inspected commit | `90ab289` (master) |
| Commit date | 2026-12-04 |
| Repository evidence | Subscription is committed and pushed to master through the D-030…D-034 rounds (isolation/guards, payment-reference index, design pass, RLS gate record, platform-admin claims registration); master HEAD is `90ab289`. CI run #144 was fully green at `848/848`; a CI verdict on `90ab289` is pending. |
| Local HEAD | `90ab289` (master; content-identical local tree) |
| Local working-tree status | Clean at the snapshot; everything described here is committed. The 2026-12-04 multi-role Deep Review of this HEAD is complete (no P0/P1 findings); its fix-now bundle is recorded as D-035. |
| Source inspection baseline | `90ab289` |
| Documentation snapshot | 2026-12-04 |
| Scope | M6 Subscription backend as committed on master, plus the D-030…D-034 hardening/design rounds and the D-035 fix-now bundle. |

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
| Architecture tests | **Verified at current snapshot** | `CoreKit.Architecture.Tests` passes `98/98`. Subscription references only `Subscription.Contracts` and the trusted tenant context contract; `Dastarkhwan.Integration` composes the four modules and their public contracts; `Dastarkhwan.Web` remains the single host. |
| Access implementation | **Verified at current snapshot** | Services, endpoints (`AccessWritePolicy` rate-limited `20/min`), audit, background execution context (`AccessBackgroundContext`), and `RlsContext` exist. `AccessMembership` resolves membership via `IScopeMembershipProvider` (`PlatformScopeMembershipProvider` built in; `TenantScopeMembershipProvider` registered by Integration per D-020). Permission definitions declare tenant/platform/shared scope and are filtered during role validation and access resolution. Last verified `CoreKit.Access.Tests`: `243/243`. |
| Access migrations | **Under review** | Committed migrations under `CoreKit.Access/Migrations/` (including `20261129131723_AddAccessCacheInvalidations` and retained projection history `20261115151925_AddAccessMembershipProjection`, `20261116043029_AddAccessMembershipStreamAndFreshness`). Snapshot consistency tests pass; live PostgreSQL migration execution not re-run in this pass. |
| Identity | **Verified at current snapshot** | Uses thread-safe `JsonWebTokenHandler`, `secver` JWT claim validation (30s cache), atomic refresh-token rotation + family replay revocation, 5-attempt / 15-minute lockout returning `InvalidCredentials` during lockout (`F-04`), `AdministratorGuard` PostgreSQL advisory lock on user deactivation/deletion, PII-safe email logging, and bulk outbox dispatch claiming. Last verified `CoreKit.Identity.Tests`: `162/162`. |
| Identity migrations & RBAC removal | **Under review** | `RemoveIdentityRbacTables` drops legacy Identity RBAC tables; Identity no longer references Access or exposes RBAC endpoints. Snapshot/model build passes; live DB verification separate. |
| Tenant | **Verified at current snapshot** | `CoreKit.Tenant.csproj` references only `CoreKit.Tenant.Contracts`. Tenant resolution validates membership server-side. Tenant slug was removed by `20261203051846_RemoveTenantSlug`. `TenantService` uses case-insensitive duplicate-name checks on create and rename (HEAD `f2f2b65`), but the database has no unique normalized-name constraint, so concurrent writes can still race; tenant GUID remains the stable identity. `CoreKit.Tenant.Tests` passes `307/307`. |
| Tenant–Access integration | **Verified at current snapshot** | D-020 direct queries implemented via `IScopeMembershipProvider` (`TenantScopeMembershipProvider` -> `ITenantMembershipReader`). `TenantCreatedToAccessProvision` provisions default/Owner roles, role reconciliation batches missing scope templates, and tenant write limits partition by user or client IP. Integration tests pass `12/12`. |
| Platform authorization | **Under review** | `/platform/*` is mapped only for configured platform hosts and requires `PlatformBearer` (audience `Identity:Jwt:PlatformAudience`); `/platform/auth` uses password + TOTP and issues 10-minute access-only tokens. In non-Development environments, platform requests now require a configured trusted proxy and `X-Forwarded-Host`; `RequireHost` matches the forwarded host. The proxy must replace client-supplied host-forwarding values. The complete integration test project passes `12/12`, including focused middleware coverage; end-to-end ingress behavior still needs deployment verification. Independent review and manual admin-host/MFA verification remain. |
| Tenant isolation & RLS | **Verified at current snapshot** (app-layer isolation); RLS **Pending** by decision (D-033 go-live gate) | App-layer isolation is uniform and fail-closed: Tenant resolution validates membership server-side, `TenantAwareDbContext` applies tenant query filters, Subscription carries the same strict query filters plus service-layer permission guards (D-030), and payment-reference uniqueness is database-enforced (D-031). `AddAccessRls` still only propagates session context; no PostgreSQL `CREATE POLICY`/`ENABLE ROW LEVEL SECURITY` migrations exist, and `Access:Rls:Enabled` defaults to `false`. Do not treat the interceptor as row-level protection. Per D-033 (2026-12-04) RLS is a hard go-live gate — implemented and verified per `docs/RLS-IMPLEMENTATION-PLAN.md` before the first production deployment with real tenant data — not work in progress. |
| Subscription (M6) | **Under review** | `CoreKit.Subscription` and `.Contracts` own plan/version management, fixed monthly/annual pricing, typed entitlements and tenant overrides, trial/lifecycle, invoices/manual payment review, audit, tenant/platform APIs, entitlement reader, and retry-safe lifecycle processing. Full solution tests pass `832/832`; independent review and Owner acceptance remain. No secure file-storage contract exists, so payment-proof uploads are deferred. |
| Later product modules (M7–M14) | **Pending** | Domain routing (M7), Store/Catalog (M8), Cart/Checkout (M9), Orders/Payments (M10), Fulfillment (M11), Frontend (M12), and Marketplace (M13) remain pending. Store-level slug belongs with Store/Domain routing; there is no Store entity or public store URL yet. |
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
| M5 — Tenant and Store | **Tenant verified locally; Store pending** | Current working-tree run: Tenant `307/307`, Integration `12/12`; Tenant has no slug. Store module and store-level slug remain pending (`M8`). |
| M6 — SaaS Subscription (`CoreKit.Subscription`) | Under review | Local implementation and full solution verification (`832/832`) are complete; independent review and Project Owner acceptance remain pending. |
| M7–M14 | Pending | Not started. |

## Deferred decisions

Do not resolve these prematurely. Decide only when the dependent milestone needs them:

- Single-store vs multi-store checkout.
- Parcel pickup initiation and lifecycle details.
- Payment methods, COD behavior and payment provider.
- Detailed country, currency and tax behavior.
- Storefront and website technology.
- Custom-domain verification and HTTPS operations.
- Marketplace behavior.

## Security follow-up — committed secrets

- M0 reported that `appsettings.Development.json` was present in an early commit before removal.
- Treat any credentials, signing keys, connection strings, or API keys ever committed as compromised; rotate active values and store them outside source control.
- Do not print secret values in reports.

## Current agent allocation

The current agreed operating allocation is defined in `ai-tasks.md` §1 and `AGENTS.md`:
- ChatGPT Account 1 (PM/Coordinator), OpenCode (default primary implementer), Kilo (alternative implementer), ChatGPT Account 2 (independent read-only reviewer), Kimi (architecture discussion/critique), DeepSeek Web (research/prep only), OpenHands (exploration/planning/isolated task when assigned), Claude (reserve), DeepSeek Harness (unavailable), User (Project Owner & final authority).

Only one agent may modify the shared working tree at a time. Routine implementation automation is governed by accepted decisions D-017, D-007, and D-008.

## Next proposed work

1. Independent read-only architecture/security review and Project Owner acceptance of M6.
2. Apply and verify the reviewed migrations only against a positively identified development database when explicitly included in an approved task.
3. Start the next approved product milestone after M6 acceptance; Store-level slug remains with M7/M8.

## Update log

| Date | Change | Evidence |
|---|---|---|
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
| 2026-11-28 | `DK-DOCUMENTATION-ARCHITECTURE-ALIGNMENT-01` reconciled docs against HEAD `fc4a089` (D-020 direct queries) | Source inspection at `fc4a089` |
| 2026-12-01 | Deep application review, bug/security/performance/architecture fixes across Identity, Access, Tenant, Integration, Web, and all 5 test projects against HEAD `a531249`; updated `architecture.md`, `decisions.md`, `roadmap.md`, and `current-state.md` to reflect `IScopeMembershipProvider` module isolation, `TenantMemberOwnershipChangedToAccessMaintenance` cache invalidation, `AccessWritePolicy`/`TenantWritePolicy` rate limiting, advisory locks, F-04 anti-enumeration lockout, and full green local verification | `Dastarkhwan.Web` build (`0` warnings, `0` errors); `CoreKit.Identity.Tests` `152/152`; `CoreKit.Access.Tests` `226/226`; `CoreKit.Tenant.Tests` `358/358`; `CoreKit.Architecture.Tests` `85/85`; `Dastarkhwan.Integration.Tests` `2/2` (`823/823` total) |

## Update rules

- Before updating this file, verify actual HEAD and local working-tree state and inspect relevant code.
- Record commit hash, date and file paths or test names as evidence where possible.
- Distinguish target design, accepted decision and implemented behavior.
- Do not mark tests, builds, migrations or database operations complete unless the result was observed.
- Never include passwords, tokens, signing keys, connection strings or secret values.
- Keep this file concise. Detailed architectural rules belong in `architecture.md`, decisions in `decisions.md`, and work queues in `roadmap.md` and `ai-tasks.md`.
