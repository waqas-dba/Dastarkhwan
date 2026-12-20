# Architecture — Dastarkhwan / CoreKit

## 1. Direction
Use a modular monolith initially. Split deployment only when measured performance, reliability, team ownership, or deployment needs justify it. Product scope is restaurant/food-business SaaS for Pakistan/AJK (one tenant → one store → one or more branches); parcel pickup/delivery is a separate future workflow. The React SPA (Dastarkhwan-Web) is built and consumes these contracts; English only (D-151).

This file describes the **target architecture**. `current-state.md` records what exists in code. Do not report a target rule as implemented unless verified in source and tests.

## 2. Logical modules and ownership
These are responsibilities, not a requirement to create every project immediately. Inspect existing code before adding projects or abstractions.

| Module | Owns | Does not own |
|---|---|---|
| Identity | Accounts, authentication, credentials, sessions/tokens, lockout, recovery | Business roles/permissions policy |
| Access | Roles, permissions, assignments, authorization contracts/policy/enforcement | Identity credentials or Identity private tables |
| Tenant | SaaS tenant lifecycle, tenant context/resolution contracts, tenant settings | Store/catalog/order rules; Identity implementation |
| Subscription | Plans, feature catalogue, tenant subscriptions, overrides, invoices, manual payments, audit rows, lifecycle processing | Catalog pricing, orders, payments |
| Store | Store profile, status, settings, branding, store ownership | Catalog pricing, orders, payments |
| Catalog | Products, categories, attributes, availability | Checkout totals/payment state |
| Cart & Checkout *(logical only — no project; lives in FE + Orders validation)* | Cart, checkout validation and calculation | Payment settlement |
| Orders | Order lifecycle, order lines, immutable price/currency snapshots | Provider internals or fulfillment execution |
| Payments | Customer COD lifecycle for delivery orders only (D-149); NO online payment/provider adapters | Catalog management, subscription billing |
| Delivery | Branch delivery settings, serviceability/fee quotes, rider assignment, delivery fulfilment lifecycle + history, delivery board (D-148) | Order placement/money snapshots (Orders), store/branch identity (Store), payment settlement/pricing |
| Printing | Branch print policy, customer-receipt / kitchen-ticket print documents (D-172/D-173); browser printing only | Order placement/money snapshots (Orders), store/branch identity (Store), silent/agent printing |
| Fulfillment | Pickup handover stays in Orders; delivery fulfilment is the Delivery module (D-148) | Payment settlement/pricing |
| Gateway API | HTTP composition, request validation, response mapping | Duplicated business rules/private persistence |
| Website/UI | Customer, merchant, platform interfaces | Replacement for server authorization |
| Marketplace *(excluded — not part of the product, no project)* | — | — |
| Market configuration | Country/currency/address/tax/payment settings and adapters | Duplicated core business logic |
| Notifications *(logical only — no project; tenant inbox + manual WhatsApp share)* | Workflow message delivery/preferences when justified | Owning the triggering transaction |

**SharedKernel:** No active `CoreKit.SharedKernel` project, source files or project references are present in the committed repository. SharedKernel is not part of the approved architecture. Cross-module contracts remain owned by their respective `*.Contracts` assemblies. Do not introduce or populate SharedKernel.

`Dastarkhwan.EmailTemplates` is host-support infrastructure, not a business module or a second application host. The Web composition root references it to render server-owned verification and password-reset emails from compiled Razor views. Identity continues to own the email message contracts and workflow; the template library owns only presentation.

A capability may remain inside a well-defined module until splitting provides real value. Do not create all planned modules up front.

## 3. Dependency rules
1. **No CoreKit module references another CoreKit implementation.** Each module owns its persistence and rules. A module may reference a narrowly scoped public contract it needs, such as `CoreKit.Subscription` using `CoreKit.Tenant.Contracts` for trusted tenant context.
2. **Cross-module composition belongs in `Dastarkhwan.Integration`.** Integration references module implementations and their public contracts, applies Access authorization to endpoints, and wires event handlers. Modules do not reach across boundaries through private persistence.
3. Never access another module's private `DbContext`, tables, repositories, or internal classes.
4. Avoid circular dependencies; redesign around stable contracts or orchestration when necessary.
5. Keep cross-module contracts small, stable, and genuinely shared in module-owned `*.Contracts` assemblies (`CoreKit.*.Contracts`), and keep single-module internal ports in each module's `Abstractions` namespace. Do not turn any contracts assembly into a dumping ground, and do not introduce SharedKernel.
6. Keep endpoints thin and provider SDKs behind adapters.
7. Do not add event sourcing, distributed messaging, or microservices without a concrete need.
8. The module that owns a business rule owns its implementation and persistence.
9. Access resolves scope membership dynamically through `IScopeMembershipProvider` (`CoreKit.Access.Contracts`): Access owns `PlatformScopeMembershipProvider`, while `Dastarkhwan.Integration` supplies `TenantScopeMembershipProvider` backed by `ITenantMembershipReader` (`CoreKit.Tenant.Contracts`, D-020). Tenant also stages membership and lifecycle changes in its outbox (`TenantOutboxPublisherService` → `TenantOutboxTransport`) to trigger external side effects and Access maintenance/cache invalidation (`TenantCreatedToAccessProvision`, `TenantMemberRemovedToAccessMaintenance`, `TenantMemberOwnershipChangedToAccessMaintenance`, `TenantDeletedToAccessCleanup`).
10. Access resolves tenant membership live through `ITenantMembershipReader` via `TenantScopeMembershipProvider` and fails closed (`null`) for unknown scope types, unavailable providers, or missing/inactive tenants. There is no Access-owned membership projection (D-019 outbox/projection superseded by D-020/D-021).

## 4. Identity and Access boundary
- Identity authenticates a person/service and manages credentials, account state, sessions/tokens, lockout, and recovery.
- Access decides what an authenticated identity may do: roles, permissions, assignments, and authorization.
- Access must not read or write Identity private tables or use its private `DbContext`.
- Expose only the minimal stable identity identifier/claims contract required for authorization. Do not duplicate password, credential, or account lifecycle logic in Access.
- Identity must not remain the owner of business roles/permissions after the approved ownership transfer is complete.
- M0 reported that Identity still owned roles/permissions and lacked lockout. Those are implementation gaps, not changes to the target design.

## 5. Tenant and data isolation
- Tenant represents the SaaS account boundary; Store represents a merchant business. They are separate concepts.
- Tenant must not depend directly on Identity or its private implementation. Tenant uses Access public contracts via `Dastarkhwan.Integration` bridges (`ITenantCurrentUser`, `ITenantPermissionChecker`) for authorization.
- The initial strategy is one shared PostgreSQL database. Tenant-owned rows carry explicit `TenantId` ownership, or an explicitly documented ownership path where direct `TenantId` is not appropriate.
- Apply EF Core global query filters as a default safety boundary, but **never treat filters as the only security control**. Enforce tenant scope in application services and authorization, and test cross-tenant denial.
- Tenant context must be derived/validated from trusted server-side context and authenticated membership. A client-supplied header such as `X-Tenant-ID` is not authorization by itself.
- Fail closed when tenant context is absent, invalid, inactive, or inconsistent with user membership.
- Scope reads, writes, exports, reports, background jobs, webhooks, and platform/admin actions according to an explicit authorization policy.
- Add tenant-safe unique constraints and indexes where required by the actual data model. Avoid assuming every table is tenant-owned.

## 6. Tenant–Access integration (D-020 direct queries via `IScopeMembershipProvider`)

**Implemented architecture:** Access queries scope membership dynamically via `IScopeMembershipProvider` (`CoreKit.Access.Contracts`), keeping `CoreKit.Access` decoupled from `CoreKit.Tenant` and `CoreKit.Tenant.Contracts`. In `Dastarkhwan.Integration`, `TenantScopeMembershipProvider` bridges `IScopeMembershipProvider` (`ScopeType = "tenant"`) to `ITenantMembershipReader` (`CoreKit.Tenant.Contracts`). Tenant stages membership and lifecycle events in its outbox, which `Dastarkhwan.Integration` dispatches to update Access (default role provisioning, user removal/cache invalidation, owner promotion/demotion cache invalidation, and tenant deletion cleanup). Access maintains no projection cache and fails closed when a provider is absent or the tenant is missing/inactive.

D-019's Option B outbox/projection runtime machinery (event consumer, snapshot installer, freshness recorder, heartbeat, quarantine, stream cursors, processed events) is superseded by D-020/D-021 and removed from runtime code.

- **Module project references:**
  - `CoreKit.Identity` → `CoreKit.Identity.Contracts` only.
  - `CoreKit.Access` → `CoreKit.Access.Contracts` only.
  - `CoreKit.Tenant` → `CoreKit.Tenant.Contracts` and `CoreKit.Access.Contracts`.
  - `CoreKit.Subscription` → `CoreKit.Subscription.Contracts`, `CoreKit.Tenant.Contracts`, and `CoreKit.Access.Contracts`.
  - `CoreKit.Store` → `CoreKit.Store.Contracts`, `CoreKit.Access.Contracts`, `CoreKit.Delivery.Contracts`, `CoreKit.Subscription.Contracts`, and `CoreKit.Tenant.Contracts`.
  - `CoreKit.Catalog` → `CoreKit.Catalog.Contracts`, `CoreKit.Access.Contracts`, `CoreKit.Store.Contracts`, `CoreKit.Subscription.Contracts`, and `CoreKit.Tenant.Contracts`.
  - `CoreKit.Orders` → `CoreKit.Orders.Contracts`, `CoreKit.Delivery.Contracts`, `CoreKit.Catalog.Contracts`, `CoreKit.Store.Contracts`, `CoreKit.Tenant.Contracts`, `CoreKit.Access.Contracts`, and `CoreKit.Identity.Contracts`.
  - `CoreKit.Delivery` → `CoreKit.Delivery.Contracts`, `CoreKit.Access.Contracts`, and `CoreKit.Tenant.Contracts`.
  - `CoreKit.Payments` → `CoreKit.Payments.Contracts`, `CoreKit.Access.Contracts`, and `CoreKit.Tenant.Contracts`.
  - `CoreKit.Printing` → `CoreKit.Printing.Contracts`, `CoreKit.Access.Contracts`, and `CoreKit.Tenant.Contracts` (Store/Orders facts arrive via Integration port adapters only, D-173).
  - No module references another module's implementation — contracts only (the one contract→contract edge is `CoreKit.Store.Contracts` → `CoreKit.Delivery.Contracts`).
  - `Dastarkhwan.Integration` → the Identity, Access, Tenant, and Subscription implementations ONLY, plus all ten `*.Contracts` assemblies (see §7).
  - `Dastarkhwan.Web` → composition host referencing all ten module implementations, their contracts, Integration, and EmailTemplates (`CoreKit.SampleHost` removed).
- **Ten module-owned `*.Contracts` assemblies are active:** Identity, Access, Tenant, Subscription, Store, Catalog, Orders, Delivery, Payments, and Printing. `CoreKit.Access.Contracts` exposes Access authorization and maintenance interfaces; `CoreKit.Tenant.Contracts` exposes tenant membership/context contracts; `CoreKit.Subscription.Contracts` exposes subscription operations and the entitlement reader; `CoreKit.Store.Contracts` exposes store operations; `CoreKit.Catalog.Contracts` exposes catalog operations. Modules do not depend on another module's implementation.
- **Membership, owner semantics, and cache invalidation:**
  - `TenantScopeMembershipProvider` returns `AccessMember(IsOwner: false, MembershipGeneration)` for valid active tenants/members; a Tenant owner does **not** implicitly become an Access full-permission owner (`IsOwner` is always `false`). Instead, `Dastarkhwan.Integration` registers an `"Owner"` role template (provisioned by `TenantCreatedToAccessProvision`), and `TenantMemberOwnershipChangedToAccessMaintenance` invalidates the user's Access cache whenever ownership changes.
  - `TenantMemberRemovedToAccessMaintenance` invokes `IAccessMaintenance.RemoveUserAsync` to remove user role assignments and invalidate cache both locally (`_cache.InvalidateUser`) and cross-instance (`AccessCacheInvalidations`).
  - Access cache lookups (`AccessService`) throttle cross-instance DB invalidation polling via `AccessOptions.CrossInstanceInvalidationCheckSeconds` (default `5s`) per cached entry so warm hits avoid per-request PostgreSQL polling while boundedly picking up cross-node revocations.
- **Concurrency and invariant locking:**
  - Last-platform-administrator invariants are serialized on PostgreSQL under `AccessPlatformInvariants.AdministratorsLockKey` in `PlatformMembershipService.RevokeMemberAsync`, `AccessAssignmentService` (via `AccessUnitOfWork.SaveWithAdvisoryLockAsync`), and `AdministratorGuard.IsLastActiveAdministratorAsync` (when Identity deactivates or deletes a user); `AccessRoleService.CreateAsync` serializes per-scope role limits under `access:roles:{scope}`.
  - Tenant membership and last-owner invariants in `TenantMembershipService.AddMemberAsync`, `RemoveMemberAsync`, and `SetOwnerAsync` are serialized on PostgreSQL under `tenant.ownership:{tenantId:N}` via `TenantUnitOfWork.ExecuteWithAdvisoryLockAsync`; Subscription trial/grace extensions serialize per tenant under `subscription:tenant:{tenantId:N}`.
- **Platform vs tenant scope resolution (`ClaimsAccessScopeContext` & `TenantResolutionMiddleware`):**
  - `TenantResolutionMiddleware` exempts `/identity`, `/access`, `/tenants`, `/onboarding`, `/health` (and `/dev` in Development) via `Tenant:Resolution:ExcludedPathPrefixes`.
  - When `HttpContext.Items[TenantId]` is populated, `ClaimsAccessScopeContext` resolves `AccessScope.ForTenant(id)`. When no tenant item is set and the authenticated user holds `CoreKitClaimTypes.PlatformAdmin = "true"`, it falls back to `AccessScope.ForPlatform(AccessScope.PlatformId)`.
- **Retained migration history:** Historical Access projection migrations (`20261115151925_AddAccessMembershipProjection`, `20261116043029_AddAccessMembershipStreamAndFreshness`) remain in `CoreKit.Access/Migrations/`; runtime projection code does not exist.

## 7. Integration layer (`Dastarkhwan.Integration`)

- References only four module implementations (Identity, Access, Tenant, Subscription) plus all ten public `*.Contracts` assemblies; Store, Catalog, Orders, Delivery, Payments, and Printing are reached through their contracts only, never their implementations. Coordinates modules through public contracts and integration events.
- Registers scope and authority providers: `TenantScopeMembershipProvider` (`IScopeMembershipProvider`), `PlatformSensitiveAuthorityContributor` (`IAuthorityPolicyContributor`).
- Registers event handlers and claims/user bridges: `TenantCreatedToAccessProvision`, `TenantMemberRemovedToAccessMaintenance`, `TenantMemberAddedToAccessMaintenance`, `TenantMemberOwnershipChangedToAccessMaintenance`, `TenantActivatedToAccessMaintenance`, `TenantDeletedToAccessCleanup`, `IdentityUserDeletedToTenantCleanup`, `IdentityUserDeletedToAccessCleanup`, `TenantClaimsContributor`, `PlatformAdminClaimsContributor`, `IdentityOwnerUserValidator`, `IdentityAccessUserDirectory`, `UserDeletionGuard`, `PermissionBasedIdentityAdminAuthorizer`, `AccessPlatformAdministratorProvider`, and `ITenantCurrentUser`/`ITenantPermissionChecker` bridges.
- Registers outbox transports and hosted loops: `IdentityOutboxTransport` (`IIdentityOutboxTransport`) and `TenantOutboxTransport` (`ITenantOutboxTransport`) plus `AddTenantOutboxPublisher()` and `AddTenantOutboxRetention()`.
- Registers onboarding (`AddDastarkhwanOnboarding()`), tenant/onboarding HTTP endpoints (`MapTenants`, `MapOnboarding`, `MapOnboardingBusiness`), and startup role reconciliation (`ReconcileTenantRolesAsync`, bulk-checking existing scopes via `IAccessMaintenance.ProvisionMissingScopesAsync`).
- Subscription persistence, entitlement reader, and the retry-safe lifecycle service are registered FIRST-CLASS by the Web host (`ServiceComposition.AddCoreKitModules`, D-058) — not from Integration, which contributes only Subscription's permission bridge and endpoint mapping: tenant subscription endpoints with tenant Access permissions and platform administration endpoints inside the existing host-restricted `PlatformBearer` group. Subscription owns its `subscription` schema and migration history; it reads tenant context only through `ICurrentTenant` and does not access Tenant tables.
- Store, Catalog, Orders, Delivery, Payments, and Printing persistence and services are likewise registered first-class by the Web host composition root (Store D-048, Catalog D-076, Delivery/Orders/Payments/Printing on the same terms; Printing registers and migrates before Store, D-173); Integration contributes their permission bridges, catalog declarations, cross-module port adapters, and endpoint mapping with tenant/branch Access permissions (branch-scoped RBAC, D-153; employee lifecycle, D-154).
- Does NOT register `ITenantProjectionGateway` or host an Access membership-event consumer (superseded by D-020/D-021).
- Single composition host is `Dastarkhwan.Web` (`Program.cs`): runs authentication, platform security-event logging, authorization, and rate limiting before `UseTenant()`, maps platform endpoints only for configured hosts, and in non-Development environments accepts `/platform/*` only through a configured trusted proxy supplying `X-Forwarded-Host` (failing startup via `ForwardedHeadersStartupCheck` if `Platform:Host`/`Hosts` is set without `KnownProxies`/`KnownIPNetworks`). The proxy must replace client-supplied forwarded-host values; `RequireHost` then matches the forwarded host. `AddAccessRls` attaches session-context interceptors to all ten module `DbContext`s (Identity, Tenant, Access, Subscription, Delivery, Printing, Store, Catalog, Orders, Payments); policy migrations give 77 ENABLE+FORCE policied tables (75 + the two Printing tables, D-173) with the remaining tables unpolicied by design (incl. Identity_EmailOutboxMessages, global identity) (global identity, tenant registry, platform reference data — inventoried in the startup probe, which fails closed on any unclassified table), including the branch policy leg and the employee activation-token policy (Phase 2 Lane B, 2026-12-13), and remain unapplied until the D-033 §9 activation act (verify against `docs/database/RLS-IMPLEMENTATION-PLAN.md` before activation) (`Access:Rls:Enabled` defaults to `false`; `Access:Rls:RequireInProduction` enables strict startup enforcement, and enabling RLS in non-Development verifies the runtime DB role is not superuser/`BYPASSRLS`). The host schedules retention workers (`IdentityTokenRetentionService`, `IdentityOutboxRetentionService`, and `AccessCacheInvalidationRetentionService`) and exposes `/health/live` plus cached concurrent `/health/ready` (`503` fail-closed). `CoreKit.SampleHost` is removed.
- No SharedKernel. No cross-module adopter/plugin implementation pattern.

## 7.1 Subscription module (M6)

`CoreKit.Subscription` owns plan versions, feature catalogue, tenant subscriptions, overrides, invoices, manual payments, audit rows, and lifecycle processing. Its public contracts expose subscription operations and server-side entitlement checks to other modules. Tenant-facing operations derive tenant identity from `ICurrentTenant`; platform operations accept tenant IDs only through platform-authorized routes. Subscription billing remains separate from customer order payments. The current MVP uses fixed monthly/annual prices and manually reviewed payments; usage billing, tax, credits/proration are future scope; NO online payment/gateway anywhere (D-149).

## 8. SaaS and standalone composition
- **SaaS:** compose Tenant, Identity, and Access, plus the application modules required by the product. All applicable operations enforce tenant/store scope.
- **Standalone:** Tenant infrastructure is not required. Identity/Access may be optional only when a secure alternative is explicitly configured for protected operations.
- Keep host-specific composition at clear boundaries; do not scatter SaaS/standalone conditionals throughout unrelated modules.
- Create a separate `StandaloneStore` only if lifecycle/business rules materially differ. If only configuration differs, reuse Store with explicit host configuration.

## 9. Tenant, store, market, and currency
These are distinct concepts:
- Tenant: SaaS account boundary.
- Store: merchant business.
- Store owns any public storefront slug; Tenant has no slug. Slug uniqueness is **global** (one store, one slug; retired slugs kept as aliases) — decided and built. A slug is a routing key only, never authorization.
- Market: country/market rules and availability.
- Currency: transaction unit.
- Domain/hostname: routing input, not authorization.

Pakistan is the initial market. Future UK support should use market settings/adapters for address/postcode, payments, tax/invoicing, and locale. Verify current legal requirements before implementation. Persist explicit currency codes and appropriate decimal money values. Snapshot item prices, discounts, taxes, fees, and currency on orders; historical totals must not change when catalog settings change.

## 10. Authentication and session security
- Use short-lived JWT access tokens (in memory on the client) and rotating refresh tokens carried only in an HttpOnly cookie; "remember me" (default on) makes the cookie persistent, otherwise session-only; logout revokes server-side. Login accepts email or mobile. No tokens in browser web storage.
- Platform administration uses a dedicated configured host (`Platform:Host`), `/platform` route group, and JWT audience distinct from public/merchant tokens. Platform routes accept only the `PlatformBearer` scheme; public signup and ordinary login do not grant platform membership or the `platform_admin` claim.
- Platform login requires password plus TOTP **in Production; MFA is optional in Development (D-145)** and issues a 10-minute platform access token without refresh. TOTP seeds are encrypted at rest in Identity. A different platform administrator with `identity.users.update` can reset another member's MFA; recovery for the last administrator remains an operational gap until a reviewed owner procedure is implemented.
- Declare each Access permission as tenant-only, platform-only, or shared. Tenant owners receive tenant-scoped permissions only; the platform Administrator template receives the explicit platform grant set, including designated support reads.
- Keep platform-host rate limits and security-event logging separate. `Platform.SecurityAudit` emits structured warning logs for logins, sensitive writes, and failed responses; alert delivery is configured by the deployment's log sink.
- Detect refresh-token reuse and revoke the affected token family/session according to the approved implementation design.
- Do not store plaintext refresh tokens; protect stored token material and revoke sessions securely.
- Lock an account for 15 minutes after 5 failed login attempts. Account lockout is not a replacement for IP/request rate limiting.
- Avoid leaking whether a particular account exists through login and recovery responses.
- Keep token contents minimal and avoid placing secrets or sensitive personal data in JWT claims.

## 11. Data and workflows
- Each module owns its schema and persistence mapping.
- Use database constraints and short transactions for important invariants.
- Do not hold a transaction open during slow external network calls.
- Each unit of work (`AccessUnitOfWork`, `TenantUnitOfWork`) performs a single `SaveChangesAsync` on normal saves and opens explicit transactions (`SaveWithAdvisoryLockAsync` / `ExecuteWithAdvisoryLockAsync`) when advisory locks or multi-step invariants require serialization on PostgreSQL.
- Use explicit orchestration and idempotency for cross-module workflows and callbacks.
- Add outbox/retry infrastructure only when justified; batch claim outbox dispatches cleanly rather than issuing per-row update round-trips.
- Plan migrations and backward compatibility before destructive schema changes. Review migration contents before applying them.
- Do not execute or apply migrations without explicit user authorization.

## 12. API and application design
Conceptual request path: `HTTP endpoint → authentication → rate limiting → authorization/context resolution → application use case → owning module/persistence → response`.

Use validation at boundaries, clear error contracts, bounded pagination, projections, async I/O, safe logging (never logging raw PII emails or secrets), and parameterized queries. Add layers only where they serve a real responsibility. Validate client-controlled prices, discounts, IDs, ownership, and state transitions on the server.

## 13. Security and operational controls
- Authorize every protected server operation and verify resource ownership.
- Enforce scope in list/detail/create/update/delete/export/report/job/webhook/admin paths.
- Validate webhook signatures and make handlers safe to retry.
- Keep secrets out of source control and logs; use least privilege and secure configuration.
- Add audit records for security-sensitive actions where appropriate, without logging credentials or tokens.
- Use safe errors; do not leak stack traces or internal details to clients.
- Use rate limits partitioned by authenticated identity (or client IP when anonymous) for abuse-prone endpoints, and understand cache invalidation/scope.

## 14. Performance
Use async I/O, projections, bounded pagination, bulk/chunked lookups instead of N+1 queries/loops, and indexes based on real query patterns. Measure before caching or architectural changes. Cache keys/results must be user-, tenant-, and store-safe with bounded cross-node invalidation polling and clear invalidation triggers. Use background processing for suitable long tasks, with retries and idempotency.

## 15. Decisions and evidence
Accepted decisions and open questions are in `decisions.md`. Current implementation status is in `current-state.md`. Roadmap milestones are not evidence of implementation. Verify the latest repository commit before each task and update architecture only when a decision or verified structure changes.
