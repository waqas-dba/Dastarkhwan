# Dastarkhwan / CoreKit Roadmap

## Objective and scope

Build a secure, reusable modular SaaS platform for restaurant/food businesses in Pakistan/AJK. Future markets should use market configuration and replaceable integrations rather than duplicated core logic.

> **Status note (2026-12-17 truth reset, E-16):** Dec 14–17 binding rules are D-155…D-164 (`docs/decisions/`); current heads/status live in `current-state.md` Truth reset. The 2026-12-13 note follows.
>
> **Status note (2026-12-13):** milestones M7–M12 below (custom domains, checkout, Orders, Delivery, COD-only Payments, storefront, tenant/platform frontends) are built and pushed; their sections are retained as the acceptance record, not a forward plan. Binding corrections since they were written: NO online payment or provider adapters anywhere (D-149 — any "provider adapter / signature / callback" text below is superseded), Delivery is its own module (D-148), English only (D-151), branch-scoped RBAC + manager-created employees (D-153/D-154). Marketplace (M13) is not part of the product. Current forward work is the Phase 2 gap-closure / go-live gate list, not this milestone queue.

## Delivery rules

- Verify the actual latest commit and local working-tree status before each task. `9555b8c` is the historical M0 baseline, not the current HEAD.
- Inspect only relevant files. Do not assume a feature is missing without checking current code.
- Break work into small, independently reviewable micro-slices; one approved slice per request.
- Current agreed workflow: OpenCode is the default primary implementation agent and Kilo is the alternative primary implementation agent when assigned (same safeguards/workflow). ChatGPT Account 1 coordinates and recommends acceptance; ChatGPT Account 2 independently reviews read-only; the user approves scope/architecture and standing automation (D-017 accepted), controls separately required approvals, verifies manually, and makes final acceptance decisions.
- Only one agent modifies the shared working tree at a time. Every participating agent verifies and reports its own baseline SHA.
- `ENGINEERING-GUIDELINES.md`, `ai-tasks.md` and `AGENTS.md` state the current agent allocation and the mandatory task briefing standard (`ai-tasks.md` §13). Verify them before relying on role assignments.
- **Implementation tasks (D-017/D-007/D-008):** routine in-scope validation (builds/tests/formatting/static analysis), EF Core migration generation/review, confirmed development-DB migration application/verification when included, and scoped commit/push to the already-authorized branch are covered by standing authorization, subject to safeguards and mandatory stop conditions. Always report exact commands, results, failures, skipped tests, and migration/DB verification metadata (non-secret). **Documentation-only tasks:** no builds, tests, migrations, or scheduled checks unless specifically requested.
- **Database:** positively identify development databases before migration apply/verification; never assume by name or environment variable. Separate explicit Project Owner approval is always required for production DB changes, DB deletion/recreation/destructive reset, data deletion/irreversible transformations, unapproved rollback/downgrade, DB credential/infrastructure changes, and uncertain-target or destructive operations.
- **Git:** inspection commands are permitted without approval. Scoped stage/commit/push to the already-authorized branch is covered for approved implementation tasks after required validation/review (D-017/D-008), subject to safeguards. Separate explicit approval is always required for branch create/switch, pull, merge, rebase, force-push, reset, clean, amend, cherry-pick, revert, or history rewriting. The user retains final approval authority over repository history.
- **Future monitoring:** weekly migration-drift monitoring is planned as a read-only scheduled workflow (no auto-apply/modify/delete DB); configuration/scheduling handled separately after review.
- Update documentation only when facts, decisions or status change. Do not duplicate material across files.

## M0 — Repository baseline

**Status: Reported complete (not independently verified) at historical commit `9555b8c` (2026-10-23).**

The M0 report is recorded in `current-state.md`. It was an inspection-only milestone and does not mean later development work is complete. Verify current HEAD and relevant file changes before relying on historical findings.

**Done when:** solution/module structure, framework, persistence/migrations, Identity/Access, tenancy, tests and key gaps are recorded with evidence and a safe next task.

## M1 — Essential architecture decisions

**Status: In progress — accepted decisions are recorded in `decisions.md`; implementation is tracked in `current-state.md` and is not implied by acceptance. S1 documentation synchronization remains in progress until implementation and review finish.**

Decision statements live in `decisions.md` and are not repeated here. Deferred decisions are listed in `current-state.md`.

**Done when:** accepted decisions are recorded accurately in `decisions.md` and `current-state.md` distinguishes decisions from implementation status.

## Near-term execution queue (one micro-slice per request)

Slices are prepared/implemented by the assigned implementation owner (OpenCode default, Kilo alternative when assigned), independently reviewed by ChatGPT Account 2 (read-only), coordinated by ChatGPT Account 1, and approved by the user. Verify the actual repository and local working tree before each slice. Follow the approved permission model for implementation/state-changing actions (D-017/D-007/D-008), including safeguards and separately required approvals.

| Slice | Task | Status | Boundary / completion evidence |
|---|---|---|---|
| VER-02 | Standardize Feature Flags on a code-defined registry, fail-closed evaluation, subscription checks, and paged platform override management | Implemented locally; focused verification passed | Production registry intentionally contains no keys until an implemented gated feature is registered. Existing unregistered DB rows remain visible but evaluate off; production rows were not inspected. Feature Flag tests pass `36/36`; Integration builds with `0` warnings/errors. Frontend typecheck and focused tests pass; full `npm run ci` has unrelated suite failures (380 tests across 29 files). Browser/production DB verification pending. |
| S1 | Documentation only: synchronize `current-state.md` and `roadmap.md` with accepted decisions, current evidence and current agent allocation | Under review | Refreshed on 2026-12-03 against HEAD `f2f2b65` plus current Subscription implementation changes. Independent review and Project Owner acceptance remain pending. |
| S2.1 | Create a dedicated `CoreKit.Access.Tests` project | Completed verified (local suite) | `CoreKit.Access.Tests` exists with Access-focused suites (`AuthorityAndCacheTests`, `MaintenanceAndAuditTests`, `AccessBackgroundContextTests`, `CrossTenantAuthorizationTests`, `RoleAssignmentScopeConsistencyTests`, etc.). |
| S2.2 | Update architecture-test coverage and references for intended modules | Verified locally | Boundary rules cover Identity, Access, Tenant, Subscription, their module-owned contracts, Integration, and Web. Full architecture suite passes `98/98`. `CoreKit.SharedKernel` is empty and unreferenced. |
| S3 | Review the Access migration | Under review | Access migration files are committed under `CoreKit.Access/Migrations/` (including `AddAccessCacheInvalidations` and retained projection history). Database application requires separate explicit authorization. |
| S4.1 | Inventory Tenant-to-Identity references and classify each | Completed verified | Zero direct `CoreKit.Identity` references remain in `CoreKit.Tenant`; Identity user lookups and deletion guards cross modules only through `Dastarkhwan.Integration` adapters (`IdentityOwnerUserValidator`, `UserDeletionGuard`). |
| S4.2 | Tenant–Access foundation: establish public contract integration, tenant scope context, membership adapter, safe DI composition and fail-closed behavior | Implemented (D-020 + `a531249`) | Identity, Access, and Tenant use their own `*.Contracts`; Subscription references only its own contracts and Tenant's trusted context contract. No CoreKit module references another module implementation. `AccessMembership` resolves via `IScopeMembershipProvider` (`TenantScopeMembershipProvider` in Integration delegates to `ITenantMembershipReader`). Integration registers tenant/access event handlers, claims contributors, and tenant authorization bridges. Owner promotion/demotion invalidates Access cache via `TenantMemberOwnershipChangedToAccessMaintenance`. |
| S4.3 | Platform authorization: define and implement explicit Access-owned platform/cross-tenant authorization | Implemented (review pending acceptance) | `ClaimsAccessScopeContext` falls back to `Platform` scope only for authenticated users holding `CoreKitClaimTypes.PlatformAdmin = "true"`; `PlatformSensitiveAuthorityContributor` requires fresh authority for sensitive platform operations; `PlatformMembershipService.RevokeMemberAsync` enforces last-administrator protection under `AccessPlatformInvariants.AdministratorsLockKey` advisory lock on PostgreSQL. |
| S4.4 | Tenant permission enforcement: enforce named Access permissions across protected Tenant operations | In progress | `TenantMembershipService` enforces `MembersRead` / `MembersManage` (fresh authority) and `TenantSettingsService` enforces `SettingsRead` / `SettingsUpdate`, wrapped in `tenant.ownership:{tenantId:N}` advisory locks for owner/member mutations. Rate limiting (`TenantWritePolicy` & `AccessWritePolicy`) partitions by authenticated user ID or client IP. Product/store operations remain pending M8+. |
| S5.1 | Inspect current Identity login and failed-attempt flow | Completed verified | Verified login transition concurrency, F-04 anti-enumeration lockout response (`InvalidCredentials` returned during lockout), and `SecurityVersion` rehash/session-issuance guards. |
| S5.2 | Implement account lockout | Completed verified (local suite) | 5-failed-attempt / 15-minute lockout (`IdentityLockoutOptions`) with atomic failed-attempt transition (`RegisterFailedLoginAttemptAsync`) and anti-enumeration `InvalidCredentials` response implemented and tested. |
| S5.3 | Refresh-token atomic rotation, reuse detection, revocation | **Completed verified** | `CoreKit.Identity/Repositories/RefreshTokenRepository.cs:TryRotateAsync`, `CoreKit.Identity/Services/SessionIssuer.cs:RotateAsync`, `CoreKit.Identity/Services/AuthService.cs:RefreshAsync` — atomic rotation in single transaction with user-row guard; replay detection via `RotationResult.ReplayDetected`; revocation via `TryRevokeAsync` and `RevokeAllInFamilyAsync`. |
| S5.4 | JWT placeholder signing key rejection at startup | **Completed verified** | `CoreKit.Identity/Extensions/ServiceCollectionExtensions.cs:IsPlaceholderSigningKey()` validation on `Identity:Jwt:SigningKey` at startup, plus `JsonWebTokenHandler` token minting and `secver` validation. |
| S6.1 | Inventory role and permission ownership and dependencies | Completed verified | Identity no longer owns RBAC tables (`RemoveIdentityRbacTables`) and no longer references `CoreKit.Access` or `CoreKit.Access.Contracts`. |
| S6.2 | Move role ownership to Access | Implemented (DB verification pending) | Access exclusively owns roles, permissions, role templates, assignments, and authorization; Identity owns authentication, credentials, lockout, and sessions. Schema application on target DBs requires separate Owner verification. |

### Active blocked/planning items (not approved implementation)

| Task | Status | Notes |
|---|---|---|
| `DK-IDENTITY-BOUNDARY-01` | Historical (superseded by `a531249`) | `ICurrentUser` coupling was removed; `CoreKit.Tenant` now uses `ITenantCurrentUser`/`ITenantPermissionChecker` bridged by `Dastarkhwan.Integration`. |
| `DK-IDENTITY-BOUNDARY-01A–01E` | Historical (superseded) | Historical planning split superseded by module-owned `*.Contracts` separation at `a531249`. |

### Migration note

Committed migrations exist for Access (`CoreKit.Access/Migrations/`), Identity (`CoreKit.Identity/Migrations/`), and Tenant (`CoreKit.Tenant/Migrations/`). Their committed presence does not establish production database compatibility or deployment. Do not apply migrations to any database without separate explicit user authorization (or scoped dev-DB verification per `decisions.md` D-017).

## M2 — Module foundation

Align module registration, public contracts, persistence ownership, configuration, errors and test conventions. Remove circular dependencies and private cross-module database access.

Boundary tests cover Identity, Access, Tenant, Subscription, their public contracts, Integration, and Web (`CoreKit.SharedKernel` is empty and unreferenced; `CoreKit.SampleHost` removed). Modules do not reference another module implementation; Subscription references only its own contracts and `CoreKit.Tenant.Contracts` for tenant context. Access suites live in `CoreKit.Access.Tests`; boundary enforcement uses evaluated MSBuild project references.

**Done when:** module dependency rules and test organization accurately cover the intended modules, with no circular or private persistence access.

## M3 — Identity

Identity owns accounts, authentication, credentials, sessions/tokens, lockout and recovery. Reuse sound existing code; do not reimplement working flows unnecessarily.

**Implemented:**
- **S5.2** — 5-failed-attempt / 15-minute account lockout (`RegisterFailedLoginAttemptAsync`) with anti-enumeration `InvalidCredentials` responses during lockout (`F-04`)
- **S5.3** — Atomic refresh-token rotation with replay detection and revocation (`RefreshTokenRepository.TryRotateAsync`, `SessionIssuer.RotateAsync`, `AuthService.RefreshAsync`)
- **S5.4** — JWT placeholder signing key rejection at startup (`ServiceCollectionExtensions.IsPlaceholderSigningKey`), `JsonWebTokenHandler` token minting, and `secver` validation
- Security-version (`SecurityVersion`) guards on password change/rehash/deactivation, last-administrator guard (`AdministratorGuard`), bulk outbox dispatch claiming (`IdentityOutboxDispatcher`), and PII-safe email logging

**Done when:** identity lifecycle, login failure/lockout, token issuance/rotation/revocation and recovery paths have reviewed contracts and focused tests.

## M4 — Access

Access owns roles, permissions, assignments and server-side authorization. It must not access Identity private tables or `DbContext`.

Access queries scope membership dynamically via `IScopeMembershipProvider` (owning `PlatformScopeMembershipProvider`; receiving `TenantScopeMembershipProvider` from `Dastarkhwan.Integration`), maintaining zero projection runtime code (D-020/D-021). Warm cache hits throttle cross-node invalidation polling (`AccessOptions.CrossInstanceInvalidationCheckSeconds`), `AccessMaintenance.ProvisionMissingScopesAsync` batch-provisions missing template roles, `PlatformMembershipService` enforces last-admin advisory locks (`AccessPlatformInvariants.AdministratorsLockKey`), and `AccessCacheInvalidationRetentionService` enters `RlsContext.EnterSystem()` in background runs.

**Done when:** role/permission ownership and authorization are implemented with positive and negative tests, including tenant/resource-scope cases, and persistence migration is reviewed.

## M5 — Tenant and Store

Tenant represents the SaaS account boundary; Store represents a merchant business. They are separate concepts.

`CoreKit.Tenant` references only `CoreKit.Tenant.Contracts` (no Identity or Access reference). `TenantActor` consumes Tenant-owned `ITenantCurrentUser` and `ITenantPermissionChecker` bridged by `Dastarkhwan.Integration`. Tenant owns lifecycle, membership, context (`TenantResolutionMiddleware` + `ExcludedPathPrefixes` including `/tenants` and `/onboarding`), outbox (`TenantOutboxDispatcher` with bulk batch claim and dead-letter skip/requeue), and onboarding (`POST /onboarding/business`). `TenantMembershipService.AddMemberAsync`, `RemoveMemberAsync`, and `SetOwnerAsync` serialize membership/owner invariants under per-tenant advisory locks (`tenant.ownership:{tenantId:N}`), and `TenantMemberOwnershipChangedToAccessMaintenance` invalidates Access cache on owner changes. Store (`CoreKit.Store`) and Catalog (`CoreKit.Catalog`) are implemented under M8 (see `current-state.md`).

**Done when:** Tenant is reusable and decoupled, Store ownership/lifecycle is explicit, tenant/store resolution fails closed, and tenant-owned access is enforced and tested.

## M6 — SaaS Subscription (`CoreKit.Subscription`)

**Status: Implemented and CI-verified (`101/101`, see `current-state.md`); Project Owner acceptance pending.**

**Priority: Required core platform capability.**

Implement subscription management for restaurant and store tenants using the Dastarkhwan SaaS platform.

**Scope:**
- Subscription plans, pricing and plan configuration.
- Immutable published plan versions with monthly and annual fixed prices.
- Tenant subscription lifecycle: trial, active, suspended, cancelled and expired.
- Subscription start, renewal, expiry and cancellation.
- Boolean and numeric feature entitlements, explicit unlimited values, and tenant-specific overrides.
- Server-side subscription and entitlement enforcement.
- Subscription history, audit records, invoices and manual payment submission/review.
- Paginated tenant and platform administration APIs protected by Access permissions.
- Retry-safe expiry/renewal processing inside the existing application host.

**Architecture boundaries:**
- Implement as a separate reusable `CoreKit.Subscription` module.
- Keep subscription management separate from Identity, Access and Tenant responsibilities.
- Integrate through approved public contracts; never access another module's private tables or `DbContext`.
- Tenant subscription billing must remain separate from customer food-order payments handled by M10.
- Tenant identity comes from trusted `ICurrentTenant`; platform assignment receives an authorized tenant ID.
- Keep Subscription-owned data in its own schema and expose entitlement decisions through its public contracts.
- Do not introduce a payment gateway, external worker host, broker, or CI/CD workflow in this milestone.

**MVP exclusions:** usage-metered billing, prorations, discounts/credits, advanced tax, multiple currencies, automatic payment, and payment-proof file uploads remain deferred until their commercial rules or secure storage contracts are approved. Manual payment review supports method/reference/remarks. Immediate plan changes are rejected; accepted changes take effect at renewal.

**Dependencies:** M5 Tenant context; Store is not required for the initial subscription backend.

**Done when:** plan/version management, subscription lifecycle, entitlements, manual invoice/payment review, tenant isolation, expiry processing, documented failure behavior, focused tests, migration review, and independent security review are complete.

## M7 — Domain routing

Map verified hostnames to the correct tenant/site/store. Verify custom-domain ownership if supported. Handle unknown, inactive, unverified and conflicting domains safely. A hostname is never authorization.

**Done when:** routing behavior and spoofed/invalid-host cases are covered by focused tests.

## M8 — Store management and Catalog

**Status: Core backend modules (`CoreKit.Store`, `CoreKit.Catalog`) implemented and CI-verified (see `current-state.md`); D-004 dine-in amendment and Project Owner acceptance pending.**

Implement store profile/status/settings/branding and product/category/availability workflows. Store owns the public storefront slug; Tenant does not. Confirm slug uniqueness scope and URL shape with M7 Domain routing before schema/API implementation. Enforce store ownership on protected operations.

**Done when:** public catalog and merchant management are correctly scoped and tested.

## M9 — Cart and Checkout

Confirm checkout grouping before implementation. Recalculate prices, discounts, fees and availability server-side. Preserve currency and price snapshots. Do not assume multi-store checkout.

**Done when:** tampered totals, unavailable items, invalid scope and checkout edge cases are addressed.

## M10 — Orders and Payments

Confirm initial payment methods and COD behavior before implementation. Define order/payment states, transitions, snapshots, provider adapters, signature validation, idempotency, and refunds/reconciliation as applicable.

**Done when:** retries, callbacks, state transitions, authorization and transaction invariants are covered.

## M11 — Fulfillment

Implement approved food delivery and parcel pickup workflows. Keep fulfillment state separate from payment/order state; define assignment, cancellation and updates only after product decisions are accepted.

**Done when:** transitions, assignment rules and unauthorized updates are covered.

## M12 — API and Website

Build customer, merchant and platform interfaces after backend contracts stabilize. Keep endpoints thin and enforce server-side security. Frontend is built (React SPA, separate repo) and is a first-class surface; this line is historical.

**Done when:** primary user journeys work against stable APIs and are documented/tested.

## M13 — Marketplace — NOT PART OF THE PRODUCT (excluded; section retained as history)

Add store discovery after Store/Catalog contracts stabilize. Filter by public visibility, market and availability. Do not accidentally introduce multi-store checkout.

**Done when:** results are paginated and private merchant/store data cannot leak.

## M14 — Operational readiness

Add only needed notifications, background jobs, audit/logging, health checks, backup/deployment guidance and performance baselines.

**Done when:** operational checklist, recovery considerations and known limitations are documented.

## Roadmap status rule

A roadmap item is not complete merely because it is described or a plan exists. Mark it complete only when implementation evidence and acceptance criteria are reviewed. Record actual code status in `current-state.md`; record decisions in `decisions.md`.
