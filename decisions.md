# Architecture and Product Decisions

Use this log for decisions affecting product behavior, security, data, compatibility, or module boundaries. Never silently turn an assumption into an accepted decision. An accepted decision is not proof that code has implemented it.

**Statuses:** Proposed, Accepted, Rejected, Superseded. Dates below record the decision context available in the project conversation; retain/update them only if confirmed by the repository owner.

## D-001 — Modular monolith
**Status:** Accepted  
**Decision:** Start as a modular monolith; split deployment only when measured needs justify it.  
**Consequences:** Clear contracts, module-owned persistence, no circular dependencies, and no premature distributed infrastructure.

## D-002 — Identity and Access are separate
**Status:** Accepted  
**Decision:** Identity owns accounts, authentication, credentials, sessions/tokens, and recovery. Access owns roles, permissions, assignments, and authorization.  
**Consequences:** Access must not access Identity private tables or `DbContext`. Identity may provide only the stable public identity contracts/claims required by Access. The M0 baseline still had roles/permissions in Identity; implementation must be migrated in a controlled, separately reviewed change.

## D-003 — SaaS and standalone composition
**Status:** Accepted  
**Decision:** SaaS composition includes Tenant, Identity, and Access. Standalone composition does not require Tenant infrastructure. Identity/Access may be optional only when a secure alternative is explicitly configured for protected operations.  
**Consequences:** Keep host-specific composition at clear boundaries. Use a separate `StandaloneStore` only when lifecycle/business rules materially differ; configuration-only differences should reuse Store.

## D-004 — Initial product scope
**Status:** Accepted  
**Decision:** Food-item delivery and parcel pickup/delivery. Do not add hotels, dine-in, or unrelated verticals without an explicit decision.  
**Consequences:** Keep MVP focused; introduce future verticals only when requested.

## D-005 — Country/market extensibility
**Status:** Accepted  
**Decision:** Pakistan first; future countries, including the UK, should be supported through market configuration and replaceable integrations.  
**Consequences:** Keep tenant, store, market, and currency distinct. Verify country-specific legal, tax, payment, and invoicing requirements before implementation.

## D-006 — Preserve transaction snapshots
**Status:** Accepted  
**Decision:** Orders preserve currency and price-related snapshots, including applicable discounts, taxes, and fees.  
**Consequences:** Historical totals must not change when catalog settings change. Use explicit currency codes and appropriate decimal precision for money.

## D-007 — Small milestones and user verification
**Status:** Accepted  
**Decision:** Work in small, independently reviewable micro-slices. AI may add/update focused tests as part of approved implementation tasks. Routine in-scope validation (relevant builds, automated tests, formatting, and static analysis) is covered by standing authorization within approved implementation tasks per D-017. Broader or expensive suites should be justified in the task/report; unrelated failures must not be fixed without approval.  
**Consequences:** One measurable outcome per task. Report exact commands, results, failures, and skipped tests. Documentation-only tasks must not run builds, tests, migrations, or scheduled checks unless specifically requested. D-017 governs routine automation boundaries and protected exceptions; separate approval remains required for actions outside approved scope.

## D-008 — Git remains user-controlled
**Status:** Accepted  
**Decision:** Git inspection commands (`git status`, `git log`, `git diff`, branch listing) are permitted without approval. Routine scoped Git operations covered by D-017 (commit only tracked-file changes after required validation/review — no separate `git add` staging — and push to the already-authorized branch within an approved implementation task) are authorized by standing authorization. Protected Git operations and repository-state changes outside that scope require separate explicit Project Owner approval before execution.  
**Consequences:** Standing authorization applies only within approved task scope/baseline/authorized branch and never includes unrelated/pre-existing changes. Separate explicit approval is always required for branch creation/switching, pull, merge, rebase, force-push, reset, clean, amend, cherry-pick, revert, history rewriting, and Git config/hook changes. For separately approved actions, explain purpose, exact command, benefits, risks/consequences, and affected branches/commits/remotes; asking for approval does not authorize execution. The user retains final authority over repository history and acceptance. See `ai-tasks.md` §15.2 and D-017.

## D-009 — Checkout grouping
**Status:** Proposed  
**Decision to confirm when M8 requires it:** Single-store checkout vs one checkout containing products from multiple stores.  
**Reason:** This affects order ownership, delivery fees, payment allocation, refunds, fulfillment, and merchant access.  
**Rule:** Do not implement multi-store checkout by assumption.

## D-010 — Parcel pickup initiation
**Status:** Proposed  
**Decision to confirm when M10 requires it:** Is pickup initiated by a customer, a merchant, or both? Define addresses, pricing, assignment, cancellation, and states at that time.

## D-011 — Tenant data isolation
**Status:** Accepted  
**Decision:** Use one shared PostgreSQL database rather than a database or schema per tenant for the initial SaaS implementation. Tenant-owned records must have explicit `TenantId` ownership (or an explicitly approved ownership relationship), and EF Core global query filters should provide a default tenant scope.  
**Consequences:** Global query filters are defense-in-depth, not the only security control. Application services and authorization must enforce tenant scope for every read/write, including background jobs, exports, reports, callbacks, and admin paths. Fail closed if tenant context is missing or invalid. Add cross-tenant negative tests. Avoid treating client-supplied `X-Tenant-ID` as trusted authorization; resolve/validate it against authenticated membership and request context.

## D-012 — Authentication and session approach
**Status:** Accepted  
**Decision:** Use short-lived JWT access tokens with rotating refresh tokens. Add refresh-token reuse detection and secure token revocation. Lock an account for 15 minutes after 5 failed login attempts.  
**Consequences:** Define secure token storage, rotation atomicity, revocation, reuse response, lockout reset/expiry behavior, and rate limiting during implementation. Keep account lockout distinct from IP/request rate limiting. Do not store plaintext refresh tokens. Exact durations/settings beyond the approved 15-minute lockout should not be invented without a clear need. Add focused positive/negative tests; AI does not run them without permission.

## D-013 — Initial payments
**Status:** Proposed  
**Decision to confirm before M9:** Initial payment methods and COD behavior. Consider provider availability, signatures, idempotency, refunds, reconciliation, and market/currency support. Do not integrate a provider before its selection is approved.

## D-014 — Website and custom domains
**Status:** Proposed  
**Decision to confirm before M6/M11:** Website technology and operations for DNS ownership verification, hostname routing, HTTPS provisioning/renewal, and failure handling. A hostname is routing input, not authorization.

## D-015 — Tenant must not depend directly on Identity
**Status:** Accepted  
**Decision:** Remove the direct `CoreKit.Tenant` dependency on `CoreKit.Identity` through stable SharedKernel contracts/abstractions.  
**Consequences:** Inspect the existing six reported code-file references at the current baseline; classify each use before changing it. Choose contract ownership and dependency direction before implementation. Do not create duplicate user/account models or introduce circular references. Tenant must remain reusable by other SaaS applications.  
**Supersession:** The SharedKernel-contracts aspect of this decision is superseded by D-018 (2026-11-15), which directs that no SharedKernel be introduced and that cross-module contracts live in module-owned `Abstractions` namespaces. The direct-dependency requirement (Tenant does not reference Identity) remains accepted and is met at project-reference level at baseline `1c832de`; re-verified at baseline `e2ca8c1` (2026-11-18), where no Identity-related semantic coupling remains in `TenantActor`, which consumes Tenant-owned `ITenantCurrentUser` and `ITenantPermissionChecker`.

## D-016 — Tenant requires Access for authorization
**Status:** Accepted  
**Date:** 2026-11-11  
**Decision:** Tenant requires Access for authorization of protected Tenant operations.  
**Context:** Option B (Tenant requires Access for authorization) was approved over the previous Option A direction. Tenant owns tenant lifecycle, membership, tenant context and tenant-specific business rules. Access owns roles, permissions, assignments and authorization decisions. Tenant integrates through Access public contracts and must not access Access private persistence or internals.  
**Consequences:**
- Tenant integrates through Access public contracts (`IAccessScopeContext`, `IAccessMembership`, `IAccessService`, `IPermissionChecker`).
- Access must not depend on Tenant or Identity private internals.
- SharedKernel provides neutral cross-module contracts where genuinely needed (e.g. `ITenantMembershipReader` as a candidate bridge for Access to query Tenant membership).
- Platform-wide/cross-tenant administration is explicitly modelled separately from tenant-scoped authorization.
- Identity permission claims must not be treated as the authoritative source of Tenant authorization.
- Protected operations must fail closed if Access authorization is unavailable or cannot establish a valid decision.
- Existing Identity RBAC data and services must not be deleted until a separately reviewed ownership-transfer and compatibility plan is approved.
- The dependency-registration mechanism is an implementation-design item to resolve; it is not invented here.  
**Supersession:** The SharedKernel-bridge example in this decision (SharedKernel as a candidate neutral bridge for `ITenantMembershipReader`) is superseded by D-018 (2026-11-15). Tenant→Access integration through Access public contracts (`IAccessScopeContext`, `IAccessMembership`, `IAccessService`, `IPermissionChecker`) remains accepted; `ITenantMembershipReader` lives in `CoreKit.Tenant.Abstractions`, not SharedKernel.  

**Subsequent clarification — D-019 (2026-11-17):** D-016's authorization requirement remains accepted: protected Tenant operations require Access authorization. Its former direct Tenant-to-Access runtime integration arrangement, including the old `IAccessMembership` adapter approach, is superseded by D-019. The accepted target is Tenant outbox → Integration-mediated delivery → Access membership-event consumer → Access-owned membership projection. Access uses its own projection as the authoritative membership source. Tenant does not still directly integrate through the old adapter arrangement.  
**Review trigger:** Evidence that Tenant–Access authorization integration cannot be established through Access public contracts alone, or that platform authorization semantics conflict with tenant-scoped authorization.

## D-017 — Approved implementation-task automation (standing authorization)
**Status:** Accepted  
**Date:** 2026-11-13  
**Decision:** For each Project Owner–approved implementation task, the assigned implementation agent (OpenCode or Kilo, one at a time) has standing authorization to perform routine scoped development actions within that task without requesting command-by-command approval: inspect/read, implement approved scope, add/update focused tests, run relevant builds/tests/formatting/static analysis, fix implementation-related failures, review the diff, generate/inspect EF Core migrations and SQL scripts when the approved task changes a model, apply migrations to a positively identified development database and verify results when included in the approved task, and commit only tracked-file changes (no separate `git add` staging) after required validation/review, then push to the already-authorized branch. The Project Owner explicitly authorized this routine automation for approved implementation tasks.
**Context:** Current documentation required per-command approval for many routine actions, creating inconsistent guidance and friction. A standard, auditable workflow for OpenCode and Kilo is needed while preserving safety boundaries.
**Consequences:**
- Standing authorization applies only within the explicitly approved task scope, baseline, and authorized branch; it does not authorize unrelated work or pre-existing/unrelated changes.
- Development database migration application requires positive identification of the target as a development database (never assumed from name/environment variable alone); migration names, target metadata (non-secret), and verification results must be reported.
- Separate explicit Project Owner approval remains required for: production database changes; database deletion/recreation/destructive reset; data deletion or irreversible transformations; unapproved migration rollback/downgrade; changes to database credentials or infrastructure; any operation with uncertain target or destructive impact; branch creation/switching, pull, merge, rebase, force-push, reset, clean, amend, cherry-pick, revert, or history rewriting; Git config/hook changes; and any action outside the approved scope.
- This decision reconciles routine command-approval language in D-007 and D-008 for actions covered above while preserving their protected-operation boundaries.
- Independent review requirements, final owner acceptance, and architecture/security approval boundaries remain unchanged.
- Weekly migration-drift monitoring is documented as a separate future read-only scheduled workflow and is not authorized to modify databases.
**Review trigger:** Evidence of unsafe automation, baseline/scope violations, incorrect database targeting, or need to narrow/expand standing authorization.

## D-018 — No SharedKernel; module-owned cross-module contracts; Identity RBAC data disposition
**Status:** Accepted  
**Date:** 2026-11-15  
**Decision:** `CoreKit.SharedKernel` is not introduced or populated as an architectural component and is not referenced by any project. Cross-module contracts live in module-owned `Abstractions` namespaces (`CoreKit.Access.Abstractions`, `CoreKit.Tenant.Abstractions`, etc.). The empty `CoreKit.SharedKernel/` folder (no `.csproj`, no source files) is historical evidence only. `CoreKit.Tenant` and `CoreKit.Identity` each reference only `CoreKit.Access`; `CoreKit.Access` is a leaf module.  
**Context:** The Project Owner's approved architecture direction is a modular monolith in which Identity owns accounts/authentication/credentials/sessions/lockout/recovery, Access exclusively owns roles/permissions/assignments/authorization, Tenant owns tenant lifecycle/membership/context and uses Access for authorization, Access must not access Identity private persistence, Tenant must not depend on Identity private implementation, and there is no SharedKernel and no SampleHost-as-future-requirement. The repository baseline `1c832de` confirms `CoreKit.SharedKernel/` has no project file or source and is unreferenced. This decision supersedes the SharedKernel-contract aspects of D-015 and D-016.  
**Alternatives considered:** (1) Populate SharedKernel with shared contracts — rejected, contradicts the Owner's "no SharedKernel" direction. (2) Retain D-015/D-016 SharedKernel bridge language as active guidance — rejected; D-015/D-016 remain historically traceable with original IDs and context, but their SharedKernel references are superseded by this decision.  
**Consequences:** D-015's direct-dependency requirement (Tenant does not reference Identity) is met at project-reference level (verified at baseline `1c832de`; re-verified at baseline `e2ca8c1` with no remaining Identity semantic coupling in `TenantActor`). D-016's Tenant→Access integration through Access public contracts stands; the SharedKernel bridge example in D-016 is superseded by module-owned `ITenantMembershipReader` in `CoreKit.Tenant.Abstractions`. The Project Owner confirmed there is no legacy Identity RBAC data to preserve and that the table-drop migration (`RemoveIdentityRbacTables`) removing Identity-owned roles/permissions tables is acceptable for the intended deployment. No data-transfer or legacy RBAC recovery requirement is added. D-03 (JWT revocation / `SecurityVersion` validation) and D-18 (rate limiting on tenant and access write endpoints) remain unresolved Project Owner decisions and are not resolved here.  

**Subsequent clarification — D-019 (2026-11-17):** D-019 supersedes the D-018 statement that Tenant references Access. Under the accepted independent-module architecture, Tenant has no direct CoreKit project references. `Dastarkhwan.Integration` composes Identity, Access and Tenant. D-018's No SharedKernel principle and module-owned contract ownership remain in force. D-016's authorization requirement remains accepted, but its former direct integration arrangement is superseded by D-019. D-019's independent-module and outbox/projection design is the current approved integration architecture.  
**Review trigger:** Evidence that a genuine cross-module contract is required by multiple modules and has no module-owned home — any such contract must not be placed in SharedKernel without a separate Owner decision.

## D-019 — Option B independent-module architecture and Integration foundation
**Status:** Superseded (by D-020)  
**Date:** 2026-11-17  
**Decision:** `CoreKit.Identity`, `CoreKit.Access` and `CoreKit.Tenant` are independently reusable modules with zero direct CoreKit project references. `Dastarkhwan.Integration` references and coordinates the three modules through their public contracts. No SharedKernel. No cross-module adopter/plugin implementation pattern. No module accesses another module's private persistence. Tenant membership changes reach Access through the durable Tenant outbox and Access's membership-event consumer + projection, not through a direct Tenant-to-Access runtime membership lookup. Access uses its own membership projection as the authoritative Tenant membership source; missing, stale, quarantined or untrusted projection data fails closed.  
**Context:** The current Tenant-to-Access project reference and runtime adapter arrangement (`TenantAccessScopeContext`, `TenantAccessMembership` registered in `TenantServiceCollectionExtensions`) conflict with the approved independent-module direction. `Dastarkhwan.Integration` does not exist and must be created as the composition layer.  
**Alternatives considered:** (1) Retain Tenant→Access project reference with adapters — rejected, contradicts independent-module direction and D-018. (2) SharedKernel bridge — rejected, contradicts D-018. (3) Direct module-to-module runtime calls — rejected, violates "no module accesses another module's private persistence" and creates coupling.  
**Consequences:** Tenant project reference to Access is removed; Tenant's Access-owned interface implementations and direct Access registrations move to Integration; Access defaults to its own membership projection (fail-closed when untrusted); `ITenantOutboxTransport` and `ITenantProjectionGateway` implementations live in Integration; `Dastarkhwan.Integration` is created referencing all three modules. SampleHost is not part of the approved architecture, including during transition. The future web-related host will be handled as a separate application project.  

**Implementation status clarification (updated 2026-12-01 at HEAD `a531249`):** The strict project-reference boundary is now implemented across all three modules: `CoreKit.Identity` references only `CoreKit.Identity.Contracts`, `CoreKit.Access` references only `CoreKit.Access.Contracts`, and `CoreKit.Tenant` references only `CoreKit.Tenant.Contracts`; `Dastarkhwan.Integration` composes all three modules and all three `*.Contracts` assemblies. `AccessMembership` resolves membership dynamically via `IScopeMembershipProvider` (`TenantScopeMembershipProvider` in Integration delegates to `ITenantMembershipReader`), `ITenantOutboxTransport` is implemented by `TenantOutboxTransport` (alongside `IdentityOutboxTransport`), and neither `ITenantProjectionGateway` nor any runtime Access membership projection remains. All three `*.Contracts` assemblies remain active cross-module contract boundaries.  
**Supersession:** Supersedes the D-018 statement that "`CoreKit.Tenant` and `CoreKit.Identity` each reference only `CoreKit.Access`" as it applies to both Tenant and Identity. D-018's No SharedKernel and module-owned contracts principles remain in force.  
**Review trigger:** Evidence that the approved dependency graph cannot be achieved without a security or architecture decision not already approved; evidence that Access projection-based authorization cannot satisfy fail-closed requirements.

## D-020 — Direct Tenant-to-Access queries through Contracts
**Status:** Accepted  
**Date:** 2026-11-22  
**Decision:** Access queries Tenant membership directly through the `ITenantMembershipReader` contract in `CoreKit.Tenant.Contracts`, rather than through a durable Access-owned membership projection. Tenant publishes membership changes through its outbox for external side effects only (emails, webhooks, accounting); Access does not maintain a separate projection cache. Access fails closed when Tenant is unavailable or the tenant is not found.  
**Context:** D-019's projection subsystem (~6,000 lines: event consumer, snapshot installer, freshness recorder, heartbeat, quarantine, stream cursors, processed events) solves a distributed multi-instance problem that a single-product SaaS does not yet have. Direct queries through Contracts are simpler, have fewer failure modes, and remove startup projection rebuild latency.  
**Alternatives considered:** (1) Retain D-019 projection-authoritative architecture — rejected, disproportionate complexity for a single instance. (2) SharedKernel bridge — rejected, contradicts D-018.  
**Consequences:** Access references `CoreKit.Tenant.Contracts` (not Tenant implementation). Tenant outbox is used only for external side effects. `ITenantOutboxTransport` and `ITenantProjectionGateway` are removed. Membership changes are immediately consistent (within cache TTL) without outbox delivery delay.  
**Supersession note (2026-11-23):** D-018 stated that cross-module contracts live in module-owned `Abstractions` namespaces; D-020 places `ITenantMembershipReader` in `CoreKit.Tenant.Contracts`. These are reconciled: **module-owned contract assemblies (`*.Contracts`) are the approved home for cross-module contracts; the `Abstractions` namespace within a module holds that module's own public API surface only.** `CoreKit.Access` is a leaf module with no cross-module contracts, so its `CoreKit.Access.Contracts` assembly is removed entirely (no Access-owned contract types remain — Access consumes `ITenantMembershipReader` from `CoreKit.Tenant.Contracts`). D-018's No SharedKernel and module-owned contract ownership principles remain in force.

## D-021 — Remove Access projection subsystem and Access contracts assembly
**Status:** Accepted  
**Date:** 2026-11-23  
**Decision:** Permanently remove the Access-owned membership projection subsystem (event consumer, snapshot installer, freshness recorder/heartbeat, quarantine, stream cursors, processed events, tenant-state projection, watermark, membership-projection entities and repositories, `IAccessMembershipAdapter`/`IProjectionMembershipAdapter`/`CompositeAccessMembership`/`IPermissionChecker` contracts, `AccessMembershipSource`/`MaxMembershipStalenessSeconds`/`MembershipHeartbeatSeconds` options) and the `CoreKit.Access.Contracts` assembly, as superseded by D-020.  
**Context:** The projection subsystem was the D-019 architecture. D-020 replaced it with direct Tenant-to-Access queries through `ITenantMembershipReader`. The subsystem's ~6,000 lines, 6 EF Core migrations, and 2 test files (`AccessMembershipProjectionFlowTests`, `AccessMembershipProjectionPersistenceTests`, `ProjectionSourceSafetyTests`) are dead code that must be removed so the build is clean and the architecture is unambiguous.  
**Consequences:** Access membership is resolved by `AccessService` calling `ITenantMembershipReader FINDASYNC` directly (D-020). `IAccessMembership`/`IAccessMembershipAdapter` remain as the in-process membership router used by `AccessAssignmentService` and platform-membership tests; the `DefaultAccessMembership` and `PlatformAccessMembership` adapters stay. `IAccessMembership` is registered as a single composite in composition roots. All projection migrations are dropped from the Access migration set and the model snapshot is regenerated.  
**Review trigger:** Evidence that a future multi-instance deployment requires projection-based consistency; such a decision must be made explicitly and is not assumed.

**Source-state note (2026-12-01, HEAD `a531249` + review fixes):** Since commit `a531249` (`refactor: module-owned cross-module contracts and scope membership providers`), each CoreKit module (`CoreKit.Identity`, `CoreKit.Access`, `CoreKit.Tenant`) references **only** its own `*.Contracts` assembly (`CoreKit.Identity.Contracts`, `CoreKit.Access.Contracts`, `CoreKit.Tenant.Contracts`) and has zero direct project references to other CoreKit modules or other modules' `*.Contracts` assemblies. `Dastarkhwan.Integration` composes all three modules and all three `*.Contracts` assemblies, implementing `IScopeMembershipProvider` (`TenantScopeMembershipProvider` delegating to `ITenantMembershipReader`) and `ITenantOutboxTransport` (`TenantOutboxTransport` + `AddTenantOutboxPublisher`/`AddTenantOutboxRetention`, alongside `IdentityOutboxTransport`). While D-021 originally proposed removing `CoreKit.Access.Contracts`, all three `*.Contracts` assemblies are active module-owned contract boundaries, and runtime projection code is removed (only legacy migrations `20261115151925_AddAccessMembershipProjection` and `20261116043029_AddAccessMembershipStreamAndFreshness` remain in migration history).
### D-XXX — Title
**Status:** Proposed / Accepted / Rejected / Superseded  
**Date:** YYYY-MM-DD  
**Decision:** One clear statement.  
**Context:** Why needed.  
**Alternatives:** Realistic options considered.  
**Consequences:** Product, security, data, compatibility, migration, and operational trade-offs.  
**Review trigger:** Evidence that would justify reconsideration.

## D-023 — Template roles are provision-once; tenant Owner is a protected, role-managing system role
**Status:** Accepted; implementation under review
**Date:** 2026-12-02
**Decision:** Access template provisioning creates a role from its template only when the role does not exist in the scope. For an existing role, provisioning adds no permissions (provision-once); `AccessOptions.AddMissingTemplateRolesToExistingScopes` governs only whether missing template *roles* are created in existing scopes. The tenant `Owner` role is a protected system role in tenant scope (like `Administrator` in platform scope): it cannot be renamed, re-permissioned, or deleted, its last holder cannot lose it via role assignment, and its template grants `access.roles.manage` + `access.audit.read` so the tenant owner can create and tailor custom roles for their business. Owner reconciliation (startup and tenant activation) is two-directional: it grants Owner to current owners and revokes it from members a fresh Tenant read confirms are not owners.
**Context:** Deep Review #2 findings R1, R3, R6, R7: provisioning silently resurrected template permissions a tenant had deliberately removed, which is incompatible with owner-customizable roles; the tenant Owner role was unprotected while the platform Administrator role was; demotion in Tenant was never healed in Access.
**Consequences:** Existing tenants do not automatically receive new template permissions on upgrade (the new Owner permissions need the one-time grant described in `docs/CORE-FINALIZATION.md` §1.8); new scopes get the full current templates. Roles remain per-tenant scope (= per business); a true per-store scope is a future Store-module step.
**Review trigger:** The Store module introducing a store/branch scope, or evidence that provision-once blocks a needed template security fix (which would then ship as an explicit migration, not backfill).

## D-024 — Platform host configuration: multiple hosts, Development localhost default, production stays fail-closed
**Status:** Accepted; implementation under review
**Date:** 2026-12-02
**Decision:** D-022's isolated platform host is unchanged for production, but its configuration is no longer a single string that silently disables the whole platform surface when empty. The host resolves its platform hosts from `Platform:Hosts` (array) plus the legacy `Platform:Host` (comma/semicolon-separated values allowed), de-duplicated. A host value without a port matches any port. When no host is configured: in Development the platform defaults to `localhost` (any port) so `/platform/*` works on the standard launch profiles without configuration; in all other environments the routes are not mapped and the startup warning states exactly which setting enables them. When hosts are in effect, startup logs them. Host restriction remains defence-in-depth — `PlatformBearer`, database-backed platform permission checks, and password + TOTP are the actual controls.
**Context:** Running the application locally produced only "Platform routes are disabled because Platform:Host is not configured" — the platform administration surface (including first-admin MFA enrollment) was unreachable in Development without discovering the exact host:port string, and D-022's own review trigger anticipated "deployment requirements that need multiple admin hosts" (e.g. an external admin host plus an internal one).
**Consequences:** Existing deployments that set `Platform:Host` behave identically. Deployments that relied on an empty value to disable platform routes in Development now get localhost-only platform routes in Development (never in Production); set `Platform:Hosts` explicitly to control this. Production remains fail-closed when unconfigured.
**Implementation status (2026-12-03, HEAD `4832a31` plus current task changes):** `Dastarkhwan.Web` now processes `X-Forwarded-Host` only through configured forwarded-header trust and blocks non-Development `/platform/*` requests unless the original socket peer is a configured proxy and the proxy supplied a forwarded host. `RequireHost` then matches the forwarded host. The ingress proxy must remove/replace client-supplied forwarded-host values. No deployment proxy configuration is present in this repository, so the edge behavior still needs deployment verification and independent review.
**Review trigger:** A deployment needing per-host platform route subsets, or a move to a separately deployed platform host process.

## D-022 — Isolated platform host, audience and MFA
**Status:** Accepted; implementation under review
**Date:** 2026-12-02
**Decision:** Platform administration uses a separately configured host (`Platform:Host`), a distinct JWT audience (`Identity:Jwt:PlatformAudience`), and password plus TOTP MFA. Platform routes are grouped under `/platform`; they are host-restricted and accept only `PlatformBearer` tokens. Public signup and ordinary login do not grant platform membership or emit the platform-admin claim.
**Context:** A tenant claim or role named `Administrator` must not determine whether a caller can administer the platform. A platform token must not authorize merchant/public routes, and platform routes must not appear on merchant/public hosts.
**Consequences:**
- Configure `Platform:Host` per deployment; when it is empty, the host does not map platform routes.
- Configure the public and platform audiences as different values. Platform access tokens last 10 minutes by default and have no refresh token.
- First platform sign-in enrolls a TOTP authenticator at `/platform/auth/mfa/setup`, confirms it at `/platform/auth/mfa/confirm`, then uses `/platform/auth/login` for later sessions.
- TOTP seeds are AES-GCM encrypted in Identity storage. The encryption key is derived with a purpose label from the JWT signing key; rotating that signing key requires platform MFA re-enrollment.
- A different platform administrator with `identity.users.update` may reset another member's MFA through `POST /platform/users/{id}/mfa/reset`; the target must enroll again. Self-reset is denied. Recovery for the last platform administrator still requires a separately reviewed owner procedure before production use.
- Platform requests are rate-limited separately and logged through `Platform.SecurityAudit`; external alert delivery depends on the deployment's configured logging sink.
- Identity seeding is gated by the absence of any platform membership row, including revoked rows, so a seed account cannot be silently recreated after initial bootstrap. The owner must still turn off the seed setting after bootstrap.
- Identity migrations `AddPlatformTotp` and `PreventPlatformTotpReplay` add the encrypted TOTP seed, enable flag, and last-consumed time step. Platform MFA consumes each matched time step with a conditional database update, so a code cannot be reused by sequential or concurrent requests. Both migrations are generated and model-checked, but have not been applied to a database in this task.
**Review trigger:** Independent security review, evidence of a safer key lifecycle or recovery design, or deployment requirements that need multiple admin hosts.

**Cross-reference — D-03 & D-18:**
- **D-03 (JWT revocation / `SecurityVersion` validation):** Implemented. `CoreKit.Identity/Services/TokenService.cs` issues the `secver` claim in access tokens, and `CoreKit.Identity/Extensions/ServiceCollectionExtensions.cs` validates `secver` against the user's current `SecurityVersion` on every JWT (30s `IMemoryCache`). Stolen access tokens are invalidated within the cache TTL once `SecurityVersion` changes (credential change/deactivation). Logout revokes the refresh-token family only; whether immediate access-token blocklisting on logout (beyond `secver`/expiry) is required remains an Owner policy choice.
- **D-18 (Rate limiting on tenant and access write endpoints):** Implemented on both write groups. `CoreKit.Access/Endpoints/AccessEndpointExtensions.cs` enforces `AccessWritePolicy` (`20/min` per partition) and `Dastarkhwan.Integration/Endpoints/TenantEndpointExtensions.cs` enforces `TenantWritePolicy` (`Tenant:RateLimit`), partitioned by authenticated `user:{userId}` (or `ip:{remoteIp}` when anonymous), evaluated in `UseRateLimiter()` after authentication and before authorization/tenant resolution. The Web host adds separate platform authentication and write policies.

## D-025 — Plan changes take effect at renewal, never mid-period
**Status:** Accepted by Project Owner direction (2026-12-03); implemented in the Master Audit remediation round, under review
**Date:** 2026-12-03
**Decision:** A subscription plan change never alters the current period. The business stays on its current plan — its entitlements and its agreed price — until the current period ends. At renewal the new plan applies from the first day of the new period and is billed at the new plan's price. This holds on every path: the lifecycle worker, a manual renewal request (which only *prices* the renewal invoice from the pending plan), and payment verification (which applies the pending change when the settled invoice's period reaches the change's effective date). Immediate mid-period changes remain disabled (the API rejects them with 409).
**Context:** The Master Application Deep Audit (2026-12-03) found SUB-06: a manual renewal reused the worker's operation key but ignored a pending plan change, so the new plan's first period would have been billed at the old price. The Project Owner directed the rule explicitly: the beneficiary remains in the current plan until renewal.
**Consequences:** No proration exists or is needed under this rule. Downgrades and upgrades behave identically (both wait for renewal), which is the simplest rule to explain to a non-technical business owner.

## D-026 — Onboarding asks for no plan: signup starts the free trial automatically
**Status:** Accepted by Project Owner direction (2026-12-03); implemented in the Master Audit remediation round, under review
**Date:** 2026-12-03
**Decision:** Self-service onboarding is three steps for a layman: (1) register with name, email and password; (2) confirm the email; (3) enter the business name. Creating the business automatically starts the free trial on the platform's Recommended public plan (fallback: the first public plan by display order). No plan selection and no payment are requested during signup. Choosing or changing a plan, and paying, happens later under Billing; plan changes follow D-025. If no public plan has been published yet, the business is still created and fully usable — a subscription can be assigned afterwards — and trial auto-start failure never fails business creation.
**Context:** The Project Owner asked whether a subscription plan is needed at onboarding and directed a simple, layman-friendly registration following general SaaS practice (the common pattern is: get the user inside the product on a trial first; sell the plan afterwards).
**Consequences:** The platform operator must publish at least one public plan (ideally marked Recommended, with trial days set) before opening signup, or new businesses start without a subscription. The onboarding response reports `subscriptionStarted` and `planName` so the client can show "Your free trial has started" without a second call.

## D-027 — One free trial per business, ever; only the current plan version is purchasable
**Status:** Accepted; implemented in the Master Audit remediation round, under review
**Date:** 2026-12-03
**Decision:** (a) A tenant that has ever held a trial — in any status, including Expired or Cancelled — never receives a second trial on re-assignment or re-request. (b) Only the newest effective published version of a plan may start a new subscription; older published versions remain immutable and keep serving existing agreements, but cannot be purchased again. (c) One real-world payment reference (method + reference) may pay for exactly one invoice across all tenants. (d) Approving a payment settles its invoice but never rewinds the subscription's current period and never silently revokes a scheduled cancellation; a cancellation is revoked only by a payment covering a period that starts at or after the cancellation date. (e) A plan with current subscriptions cannot be archived.
**Context:** Master Application Deep Audit findings SUB-02 (trial recycling), IND-03 (superseded versions purchasable at old prices forever), SUB-04 (payment reference reuse), IND-05 (stale approval rewinding paid periods and cancelling scheduled cancellations), SUB-05 (archive mass-expiring subscribers).
**Consequences:** Legitimate edge cases (a business that genuinely deserves a second trial, or a corrected payment reference) are handled by a platform operator through explicit assignment with `TrialDays`/reason recorded in the audit log, not by self-service flows.

## D-028 — Payment-reference uniqueness stays application-level, enforced case-insensitively
**Status:** Accepted; implemented in the regression-fix round, under review
**Date:** 2026-12-03
**Decision:** D-027(c)'s rule — one payment reference (method + reference) pays for exactly one invoice — continues to be enforced by the application-level check in `SubmitPaymentAsync`, now comparing method and reference case-insensitively (both sides upper-cased in the query; stored values keep their original casing). No database unique index on (method, reference) is added in this round.
**Context:** Regression review F-02: the SUB-04 check was case-sensitive, so `EFT-123` vs `eft-123` bypassed it; and with no database arbiter, two concurrent submissions of the same reference can both pass the existence check.
**Consequences:** The case bypass is closed. The concurrency race remains a known, accepted limitation: it needs two simultaneous submissions of the same real-world reference, and a duplicate still surfaces at manual payment review before anything is approved. Closing it fully needs a unique index over normalized (method, reference) for non-rejected payments, which is deferred until the race is observed or a Subscription hardening pass picks it up.
**Review trigger:** Any observed duplicate-reference approval, or a Subscription persistence hardening pass.

## D-029 — Cash is recorded by the platform admin and activates the plan in one action; online payment activates automatically, offline only through the admin
**Status:** Accepted by Project Owner direction (2026-12-03); implemented, under review
**Date:** 2026-12-03
**Decision:** (a) The operating model for offline payment is: the tenant chooses a plan, the platform admin receives the payment in cash in person according to that plan's price, and the platform admin records it — the subscription activates as part of that single operator action, with no tenant-side submission. The admin records against the tenant's open invoice (`POST /platform/subscriptions/{tenantId}/payments/record-cash`, same `platform.subscriptions.manage` authority as payment verification); the amount must equal the invoice's outstanding balance exactly, the method is fixed to Cash, the system generates the receipt reference `CASH-<invoice number>`, and the payment is created already verified by the acting admin. Recording refuses an invoice that is settled, belongs to another tenant, or already has a tenant-submitted payment pending review — the queue is resolved first, never bypassed. (b) Every payment carries a `Source` — `TenantSubmitted`, `PlatformRecorded`, or `Gateway` (reserved) — recording how the money entered the system. (c) Standing activation policy: **if payment is online, activation is automatic; otherwise activation is manual by the platform admin.** A future gateway-confirmed (online) payment will settle and activate automatically through the same shared settlement operation; cash and other offline payments activate only through the platform admin's record or verify action. (d) Payments stay a concern of the Subscription module at this stage — no separate Payments module — but the recording logic is kept in a dedicated class (`SubscriptionPaymentRecorder`) and settlement in one shared operation (`SettleApprovedPaymentAsync`), so the surface stays lean and separable.
**Context:** The payment-handling analysis (2026-12-03) found G-2: no operator-side payment recording existed at all, so cash received in person could only be booked by making the customer submit from their own account as a second step, or by assigning the plan at price 0 — which activates instantly but falsifies the revenue record. It also found G-1: the operator's pending-review queue identified no payer (no tenant, invoice number, or plan). The Project Owner directed the in-person cash model explicitly and stated the online/offline activation policy as the standing rule the `Source` seam serves.
**Consequences:** Cash sales are bookable honestly in one step: the recorded price is the plan's real price, the payment row names the receiving admin as verifier, and settlement applies the identical balance, stale-period (IND-05), plan-change timing (D-025/F-03) and cancellation rules as an approved tenant submission, because both paths share the one settlement operation. The operator queue and the recorded-payment response now carry tenant id, invoice number and plan name (G-1 closed at business level; business *names* still live in the Tenant module). No gateway is built in this round: when one is added, it creates `Source = Gateway` payments and settles them through the same operation, inheriting every revenue rule — per the standing policy, those activations are automatic and need no admin action.
