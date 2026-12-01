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
| Latest inspected commit | `a5312492215c7e64603590d3ca88e339b218c102` |
| Commit date | 2026-12-01T16:38:48+05:00 (`refactor: module-owned cross-module contracts and scope membership providers`) |
| Repository evidence | Local source inspection, Web build verification (`0` warnings / `0` errors), and sequential test runs across all 5 test projects (`823/823` passed locally) |
| Local HEAD | `a5312492215c7e64603590d3ca88e339b218c102` |
| Local working-tree status | Modified tracked source, test, solution, and documentation files (review/remediation pass awaiting Owner review/commit) |
| Source inspection baseline | `a5312492215c7e64603590d3ca88e339b218c102` + uncommitted working tree |
| Documentation snapshot | 2026-12-01 (`architecture.md`, `decisions.md`, `roadmap.md`, `current-state.md`) |
| Scope | CoreKit Identity, Access, Tenant, Contracts, Integration, Web, and all 5 test projects; database migrations reviewed at snapshot level (no live production DB migrations applied here) |

Historical baselines preserved: `fc4a08976b737d47464365477944e9c5cd328b42` (2026-11-28, `chore: update ports to 5000/5001 in launchSettings and Postman files`), `3c562cf` (2026-11-24, P0 refactoring baseline), `d641921` / `1eef3be` (2026-11-22, P5 atomic refresh rotation), `7ed4c61fca8b06f35a0e2f1ce5f806ae22ad0043` (2026-11-13, `docs(governance): accept D-017 automation and align agent guidance`), `c9dbbe12e4611883ad4374f84067efc99b03ff29` (2026-11-15, `update the current sate and road map`), `7115b14b9d90da5617e55836283e8d5dd00810db` (2026-11-15, `docs(governance): synchronize core documents with baseline 1c832de`), and `1c832de9710630fc9f0e8bbffd43ca08fe382c2d` (2026-11-15, `Fix Tenant membership revocation -> Access cache consistency`).

## Verified local build and test evidence (2026-12-01)

Executed against `a5312492215c7e64603590d3ca88e339b218c102` plus current working-tree fixes:

| Project | Command | Outcome | Notes |
|---|---|---|---|
| `Dastarkhwan.Web` | `dotnet build Dastarkhwan.Web/Dastarkhwan.Web.csproj --no-restore --verbosity minimal` | Succeeded (`0` warnings, `0` errors) | Added missing `CoreKit.Identity.Outbox` / `CoreKit.Identity.Services` imports, removed duplicate `IIdentityAdminAuthorizer`, added `/tenants` & `/onboarding` exclusions, cached concurrent `/health/ready` (`503` fail-closed), shared `EmailTemplateBuilder` without PII email logging |
| `CoreKit.Identity.Tests` | `dotnet test CoreKit.Identity.Tests/CoreKit.Identity.Tests.csproj --no-build --blame-hang --blame-hang-timeout 15s --verbosity minimal -- xunit.parallelizeTestCollections=false` | Passed `152/152` (`0` failed, `0` skipped) | Uses `JsonWebTokenHandler`, conditional `ExecuteInTransactionAsync` in `UserService.UpdateAsync`, atomic bulk outbox dispatch claiming, fixed `CredentialVersionTests` stale test wiring/SQLite shared-context usage |
| `CoreKit.Access.Tests` | `dotnet test CoreKit.Access.Tests/CoreKit.Access.Tests.csproj --no-restore --verbosity minimal` | Passed `226/226` (`0` failed, `0` skipped) | Added `CrossInstanceInvalidationCheckSeconds` (`5s` default) warm throttling, `ProvisionMissingScopesAsync` bulk startup provisioning, SQLite provider guard on advisory lock, `RlsContext.EnterSystem()` in cache invalidation retention, and unit tests for both new features |
| `CoreKit.Tenant.Tests` | `dotnet test CoreKit.Tenant.Tests/CoreKit.Tenant.Tests.csproj --no-restore --verbosity minimal` | Passed `358/358` (`0` failed, `0` skipped) | Serialized last-owner invariants under `tenant.ownership:{tenantId:N}` advisory lock, RFC 9457 ProblemDetails serialization fallback in `TenantResolutionMiddleware`, restored `HasQueryFilter` on `TenantMember` in model snapshot, SQLite constraint-conflict parity, removed dead `CreateTenantForOnboardingAsync`, bulk outbox claim |
| `CoreKit.Architecture.Tests` | `dotnet test CoreKit.Architecture.Tests/CoreKit.Architecture.Tests.csproj --no-build --logger "console;verbosity=normal"` | Passed `85/85` (`0` failed, `0` skipped) | Added `CoreKit.Identity.Contracts` to `Dastarkhwan.slnx`, removed deleted `CoreKit.SampleHost`, registered `Dastarkhwan.Web`, and updated `ModuleBoundaryMatrix` allowlists for all three `*.Contracts` assemblies |
| `Dastarkhwan.Integration.Tests` | `dotnet test Dastarkhwan.Integration.Tests/Dastarkhwan.Integration.Tests.csproj --no-restore --verbosity minimal` | Passed `2/2` (`0` failed, `0` skipped) | Fixed `TenantWritePolicy` rate-limit key (`user:{userId}` / `ip:{remoteIp}`), switched `TenantRoleReconciliation` to bulk `ProvisionMissingScopesAsync`, updated integration DI registration tests |

> **Note:** All database behavior in the automated test suites ran against in-memory / file-backed SQLite (`TestEnv`). PostgreSQL advisory locks (`pg_advisory_xact_lock`), PostgreSQL RLS enforcement (`Access:Rls:Enabled`), and live DB migrations were verified at source/unit level and were not executed against a PostgreSQL instance in this pass.

## Findings at the current snapshot

| Area | Status | Evidence and limitations |
|---|---|---|
| Architecture tests | **Verified at current snapshot** | `CoreKit.Architecture.Tests` passes `85/85`. Every CoreKit module (`CoreKit.Identity`, `CoreKit.Access`, `CoreKit.Tenant`) references only its own `*.Contracts` assembly; `Dastarkhwan.Integration` composes all three modules and all three `*.Contracts` assemblies; `Dastarkhwan.Web` is the single host (`CoreKit.SampleHost` removed; `CoreKit.SharedKernel` empty/unreferenced). |
| Access implementation | **Verified at current snapshot** | Services, endpoints (`AccessWritePolicy` rate-limited `20/min`), audit, background execution context (`AccessBackgroundContext`), and `RlsContext` exist. `AccessMembership` resolves membership via `IScopeMembershipProvider` (`PlatformScopeMembershipProvider` built in; `TenantScopeMembershipProvider` registered by Integration per D-020). Warm cache hits throttle cross-node invalidation queries via `AccessOptions.CrossInstanceInvalidationCheckSeconds` (`5s` default). `CoreKit.Access.Tests` passes `226/226`. |
| Access migrations | **Under review** | Committed migrations under `CoreKit.Access/Migrations/` (including `20261129131723_AddAccessCacheInvalidations` and retained projection history `20261115151925_AddAccessMembershipProjection`, `20261116043029_AddAccessMembershipStreamAndFreshness`). Snapshot consistency tests pass; live PostgreSQL migration execution not re-run in this pass. |
| Identity | **Verified at current snapshot** | Uses thread-safe `JsonWebTokenHandler`, `secver` JWT claim validation (30s cache), atomic refresh-token rotation + family replay revocation, 5-attempt / 15-minute lockout returning `InvalidCredentials` during lockout (`F-04`), `AdministratorGuard` PostgreSQL advisory lock on user deactivation/deletion, PII-safe email logging, and bulk outbox dispatch claiming. `CoreKit.Identity.Tests` passes `152/152`. |
| Identity migrations & RBAC removal | **Under review** | `RemoveIdentityRbacTables` drops legacy Identity RBAC tables; Identity no longer references Access or exposes RBAC endpoints. Snapshot/model build passes; live DB verification separate. |
| Tenant | **Verified at current snapshot** | `CoreKit.Tenant.csproj` references only `CoreKit.Tenant.Contracts`. `TenantActor` consumes `ITenantCurrentUser`/`ITenantPermissionChecker`. `TenantResolutionMiddleware` exempts `/identity`, `/access`, `/tenants`, `/onboarding`, `/health` (and `/dev` in Development). `TenantMembershipService.RemoveMemberAsync` and `SetOwnerAsync` serialize owner invariants under per-tenant advisory lock `tenant.ownership:{tenantId:N}`. `TenantDbContextModelSnapshot` preserves `TenantMember` soft-delete `HasQueryFilter`. `CoreKit.Tenant.Tests` passes `358/358`. |
| Tenant–Access integration | **Verified at current snapshot** | D-020 direct queries implemented via `IScopeMembershipProvider` (`TenantScopeMembershipProvider` -> `ITenantMembershipReader`). Both `TenantMemberRemovedToAccessMaintenance` and `TenantMemberOwnershipChangedToAccessMaintenance` invalidate Access cache and stage durable invalidation rows. `TenantCreatedToAccessProvision` provisions default/Owner roles, `TenantRoleReconciliation` batch-provisions missing scope templates at startup, and `TenantWritePolicy` partitions rate limits by authenticated `user:{userId}` or `ip:{remoteIp}`. `Dastarkhwan.Integration.Tests` passes `2/2`. |
| Platform authorization | **Verified at current snapshot** | `ClaimsAccessScopeContext` enters `Platform` scope only when authenticated with `CoreKitClaimTypes.PlatformAdmin = "true"` and no tenant item is set. `PlatformMembershipService.RevokeMemberAsync` enforces `AccessPlatformInvariants.IsSoleAdministratorAsync` inside `AccessUnitOfWork.SaveWithAdvisoryLockAsync(AccessPlatformInvariants.AdministratorsLockKey, ...)` (PostgreSQL advisory lock). `PlatformSensitiveAuthorityContributor` requires fresh authority on sensitive platform operations. |
| Tenant isolation & RLS | **In progress** | `TenantAwareDbContext` applies tenant query filters and `TenantMember` soft-delete filters; `TenantResolutionMiddleware` validates membership server-side. `AddAccessRls` hooks `IdentityDbContext`, `TenantDbContext`, and `AccessDbContext` (`Access:Rls:Enabled`, default `false`); background `AccessCacheInvalidationRetentionService` uses `RlsContext.EnterSystem()`. Live PostgreSQL RLS runtime testing remains an operational verification item. |
| Store and later product modules (M6–M14) | **Pending** | No implementation started for Subscription (`CoreKit.Subscription`), Domain routing (`M7`), Store/Catalog (`M8`), Cart/Checkout (`M9`), Orders/Payments (`M10`), Fulfillment (`M11`), Frontend (`M12`), or Marketplace (`M13`). |
| Committed-secret follow-up | **Unknown** | Historical M0 finding carried forward. No new evidence of secret rotation or Git history remediation recorded. |

## Completed audit and architecture items

| Item | Status | Evidence |
|---|---|---|
| B1–B6, M1, M3, M5, M7, REV-01..REV-30, C-01..C-05 | **Verified at current snapshot** | Consolidated fixes verified in source: Development-only `DevEmailInbox`, shared `IMemoryCache` without `SizeLimit`, idempotent `AccessBootstrap`, Identity/Tenant outbox durability with single registrations and bulk claim dispatch, `AdministratorGuard` + `PlatformMembershipService` + `TenantMembershipService` advisory locks, `Tenant:Resolution:ExcludedPathPrefixes` (`/identity`, `/access`, `/tenants`, `/onboarding`, `/health`), ProblemDetails factory + middleware fallback, `secver` JWT validation + `JsonWebTokenHandler`, `TryRotateAsync` atomic refresh rotation, placeholder JWT key rejection, `TenantMemberOwnershipChangedToAccessMaintenance` cache invalidation |
| D-03 — JWT revocation / `secver` | **Implemented (policy choice closed at `secver`)** | `TokenService` emits `secver`; JWT bearer validates it (30s cache). Access JWTs remain valid up to expiry unless `SecurityVersion` changes; Owner may decide later if explicit per-JTI logout blocklisting is desired |
| D-18 — Rate limiting on tenant and access write endpoints | **Implemented** | `AccessEndpointExtensions` applies `AccessWritePolicy` (`20/min`) and `TenantEndpointExtensions` applies `TenantWritePolicy`, both keyed on authenticated `user:{userId}` (or `ip:{remoteIp}`), running via `UseRateLimiter()` after `UseIdentity()` and before `UseTenant()` |
| P1A–P1C / D-019->D-020 / `a531249` refactoring | **Verified at current snapshot** | `CoreKit.Identity`, `CoreKit.Access`, `CoreKit.Tenant` each reference only their own `*.Contracts`; no projection runtime code remains; `Dastarkhwan.Web` is the sole composition host (`CoreKit.SampleHost` removed) |

## Milestone status

| Milestone | Status | Notes |
|---|---|---|
| M0 — Repository baseline | Reported complete (not independently verified) | Historical inspection report at `9555b8c`. |
| M1 — Essential architecture decisions | In progress | Accepted decisions in `decisions.md`; architecture & status docs synchronized on 2026-12-01 against `a531249` + current working-tree fixes. |
| M2 — Module foundation | Verified at current snapshot (local suite) | Strict per-module `*.Contracts` isolation enforced by `CoreKit.Architecture.Tests` (`85/85` passed). |
| M3 — Identity | Verified at current snapshot (local suite) | `CoreKit.Identity.Tests` passes `152/152`; PostgreSQL advisory lock & production SMTP/SendGrid/Mailgun runtime checks remain deployment/manual checks. |
| M4 — Access | Verified at current snapshot (local suite) | `CoreKit.Access.Tests` passes `226/226`; legacy projection migrations remain in history with no runtime projection code. |
| M5 — Tenant and Store | **Tenant verified locally; Store pending** | `CoreKit.Tenant.Tests` passes `358/358`, `Dastarkhwan.Integration.Tests` passes `2/2`, `Dastarkhwan.Web` builds with `0` warnings/errors. Store module implementation pending (`M8`). |
| M6 — SaaS Subscription (`CoreKit.Subscription`) | Pending | Not started. |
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

1. Independent read-only review & Project Owner acceptance of the `a531249` working-tree review/remediation diff (`Dastarkhwan.Web`, `Dastarkhwan.Integration`, `CoreKit.*`, tests, and updated `.md` documentation) prior to committing.
2. Live PostgreSQL integration check (optional pre-staging smoke check): verify migrations, `pg_advisory_xact_lock` paths, and `Access:Rls:Enabled=true` queries against a positively identified development PostgreSQL database (separate explicit Owner approval required for DB operations).
3. Proceed to the next approved product milestone (`M6 — CoreKit.Subscription` or `M8 — Store`, per Owner prioritization).

## Update log

| Date | Change | Evidence |
|---|---|---|
| 2026-10-23 | M0 baseline inspection findings recorded | User-provided report for commit `9555b8c` |
| 2026-11-15 | `DK-DOCUMENTATION-SYNC-04` / `FINALIZE-05` / `FINALIZE-06` synchronized core docs around `1c832de`–`c9dbbe12`; removed SharedKernel | Git/source inspection |
| 2026-11-24 | P0–P9 refactoring baseline verified at `3c562cf` | Build/test run at `3c562cf` |
| 2026-11-28 | `DK-DOCUMENTATION-ARCHITECTURE-ALIGNMENT-01` reconciled docs against HEAD `fc4a089` (D-020 direct queries) | Source inspection at `fc4a089` |
| 2026-12-01 | Deep application review, bug/security/performance/architecture fixes across Identity, Access, Tenant, Integration, Web, and all 5 test projects against HEAD `a531249`; updated `architecture.md`, `decisions.md`, `roadmap.md`, and `current-state.md` to reflect `IScopeMembershipProvider` module isolation, `TenantMemberOwnershipChangedToAccessMaintenance` cache invalidation, `AccessWritePolicy`/`TenantWritePolicy` rate limiting, advisory locks, F-04 anti-enumeration lockout, and full green local verification | `Dastarkhwan.Web` build (`0` warnings, `0` errors); `CoreKit.Identity.Tests` `152/152`; `CoreKit.Access.Tests` `226/226`; `CoreKit.Tenant.Tests` `358/358`; `CoreKit.Architecture.Tests` `85/85`; `Dastarkhwan.Integration.Tests` `2/2` (`823/823` total) |

## Update rules

- Before updating this file, verify actual HEAD and local working-tree state and inspect relevant code.
- Record commit hash, date and file paths or test names as evidence where possible.
- Distinguish target design, accepted decision and implemented behavior.
- Do not mark tests, builds, migrations or database operations complete unless the result was observed.
- Never include passwords, tokens, signing keys, connection strings or secret values.
- Keep this file concise. Detailed architectural rules belong in `architecture.md`, decisions in `decisions.md`, and work queues in `roadmap.md` and `ai-tasks.md`.
