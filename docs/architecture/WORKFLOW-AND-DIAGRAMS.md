# Dastarkhwan — Application Workflow & Diagrams

**Baseline:** master `8c22ddd` · 2026-12-04 · Suite: 857/857 tests green
**Purpose:** Explain what the application does, how a request flows through it, and how each module's classes and functions work together. All diagrams are Mermaid (they render on GitHub and in most Markdown viewers).

---

## 1. What the app is

Dastarkhwan is a **multi-tenant SaaS backend** for restaurant/food businesses in Pakistan/AJK. A *platform* (operated by the platform owner/admins) sells subscription plans to *businesses* (tenants). Each business has members with roles (Owner, Manager, Cashier, Waiter, Kitchen, …) and pays for its plan by bank transfer / JazzCash / Easypaisa (submitted for verification) or cash (recorded by the platform admin).

**Built today:** the complete CoreKit foundation — Identity, Tenant, Access (RBAC), Subscription — plus the Integration layer and the Web host.
**Not built yet:** Store, Catalog/Menu, Orders, Checkout, Storefront/Frontend, Marketplace. Those will sit on top of this foundation and consume its contracts (tenant context, permissions, entitlements).

### 1.1 The two planes

Everything runs in ONE ASP.NET Core process, but there are two strictly separated surfaces:

| | Tenant plane | Platform plane |
|---|---|---|
| Host | business-facing host(s) | `Platform:Hosts` (fail-closed in Production) |
| Auth scheme | `Bearer` (user JWT) | `PlatformBearer` (admin JWT, password + TOTP MFA) |
| Routes | `/api/...` tenant endpoints | `/platform/...` |
| Who | business owners & staff | platform administrators |
| Powers | run one business | plans, tenants, payment verification, cash recording |

### 1.2 Module map

```mermaid
flowchart TB
    subgraph HOST["Dastarkhwan.Web — host & composition"]
        PC["PipelineComposition<br/>middleware pipeline"]
        SC["ServiceComposition<br/>registrations"]
        STC["StartupComposition<br/>DB gate, seed check, reconcile"]
    end
    subgraph MOD["Core modules (modular monolith)"]
        ID["CoreKit.Identity<br/>users, sessions, MFA"]
        TN["CoreKit.Tenant<br/>businesses, membership"]
        AC["CoreKit.Access<br/>roles, permissions, RLS plumbing"]
        SB["CoreKit.Subscription<br/>plans, invoices, payments"]
    end
    INT["Dastarkhwan.Integration<br/>bridges & event handlers<br/>(the ONLY cross-module wiring)"]
    DB[("PostgreSQL<br/>4 schemas: identity, tenant,<br/>access, subscription")]
    EXT["SMTP email sender"]

    HOST --> INT
    INT --> ID & TN & AC & SB
    ID --> DB
    TN --> DB
    AC --> DB
    SB --> DB
    ID -. contracts only .-> TN
    SB -. "contracts only<br/>(Tenant.Contracts)" .-> TN
    SB -. "permission port<br/>ISubscriptionPermissionChecker" .-> INT
    ID -. "ITokenClaimsContributor" .-> INT
    INT -. events via outbox .-> DB
    ID --> EXT

    style INT fill:#e8f0fe
    style HOST fill:#fef7e0
```

**The golden rule:** modules never reference each other's internals — only `*.Contracts` assemblies. Anything that must cross a module boundary goes through **Integration** (bridges, handlers, claims contributors) or through **outbox events**. Architecture tests (`ModuleBoundaryMatrix`) enforce this mechanically at build time.

---

## 2. How a request flows (both planes)

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant H as Host gating<br/>(PlatformHostMiddleware)
    participant T as TenantResolution<br/>Middleware
    participant A as JWT auth<br/>(Bearer / PlatformBearer)
    participant S as Access scope<br/>(ClaimsAccessScopeContext)
    participant R as RlsMiddleware<br/>(sets PG session vars)
    participant E as Endpoint filter<br/>(RequireAccessPermission)
    participant SV as Module service<br/>(+ service-layer guard)
    participant EF as EF Core<br/>(query filters)
    participant DB as PostgreSQL

    C->>H: HTTPS request
    H->>H: /platform/* only on platform hosts<br/>(Production: no host configured = no platform routes)
    H->>T: resolve tenant (tenant_id claim)
    T->>T: validate membership FRESH in DB<br/>(removed member = refused, even with valid JWT)
    T->>A: authenticate token
    A->>A: secver claim vs user.SecurityVersion<br/>+ IsActive (≤30s cache)
    A->>S: pick scope: platform item → tenant item → platform_admin claim → none (fail-closed)
    S->>R: scope known
    R->>DB: SET app.tenant_id / app.scope_* / app.is_system (interceptor, per connection)
    R->>E: permission required by endpoint?
    E->>E: effective-access check<br/>(writes use FRESH check, reads may use 30s cache)
    E->>SV: call service
    SV->>SV: service-layer guard repeats the check<br/>(defence in depth, D-030)
    SV->>EF: query
    EF->>DB: SQL + TenantId query filter (Subscription)<br/>+ explicit predicates (Tenant/Access)
    DB-->>C: response
```

Key idea: **authorization is checked three times** — endpoint filter, service-layer guard, and data-layer scoping (EF filter / predicates). RLS (database policies) will become the fourth layer at the go-live gate (D-033); today the interceptors already set the session variables, but no policies exist yet.

---

## 3. Module: Identity

**Job:** who a user is — registration, login, sessions, password reset, platform MFA.

### 3.1 Key classes

```mermaid
classDiagram
    class AuthService {
        +LoginAsync()
        +RefreshAsync()
        +LogoutAsync()
        -RegisterFailedLoginAttempt (atomic)
    }
    class RegistrationService {
        +RegisterAsync()
        +VerifyEmailAsync()
    }
    class PlatformAuthService {
        +LoginAsync() password + TOTP
        +IssuePlatformToken() 10-min, platform_admin claim
    }
    class SessionIssuer {
        +IssueAsync() runs all ITokenClaimsContributor
    }
    class TokenService {
        +CreateAccessToken()
        +secver claim on every token
    }
    class PasswordResetService {
        +RequestAsync()
        +ResetAsync() bumps SecurityVersion
    }
    class UserService {
        +ResetMfaAsync() different admin only
        +DeactivateAsync() bumps SecurityVersion
    }
    class IdentityDbContext {
        Users, RefreshTokens, Outbox
    }
    class IdentityOutboxPublisherService {
        BackgroundService: dispatch events
    }
    AuthService --> SessionIssuer
    PlatformAuthService --> TokenService
    SessionIssuer --> TokenService
    AuthService --> IdentityDbContext
    PlatformAuthService --> IdentityDbContext
    PasswordResetService --> IdentityDbContext
    UserService --> IdentityDbContext
```

### 3.2 Login workflow

```mermaid
flowchart TD
    A["POST /auth/login<br/>email + password"] --> B{"User exists?"}
    B -- no --> B1["Dummy-hash verify<br/>(uniform response, no user enumeration)"] --> X["401 invalid credentials"]
    B -- yes --> C{"Locked out?"}
    C -- yes --> X2["401 (answered as wrong password)<br/>attempt still counted, lockout NOT extended"]
    C -- no --> D{"Password correct?"}
    D -- no --> E["RegisterFailedLoginAttemptAsync<br/>ONE atomic UPDATE: counter +1,<br/>lock at threshold (5) for 15 min"] --> X
    D -- yes --> F["TryCompleteSuccessfulLoginAsync<br/>atomic: re-check IsActive + lockout + secver,<br/>reset counters"]
    F --> G["SessionIssuer: run claims contributors<br/>(tenant_id, platform_admin)"]
    G --> H["Issue access token (secver claim)<br/>+ refresh token (new family)"]
    H --> I["200: tokens"]
```

### 3.3 Refresh-token rotation (replay protection)

```mermaid
flowchart TD
    A["POST /auth/refresh<br/>refresh token"] --> B["TryRotateAsync<br/>(single transaction, user-row guard)"]
    B --> C{"Token state?"}
    C -- "active" --> D["Revoke old (reason: Rotated)<br/>issue new pair, SAME family,<br/>absolute family lifetime cap preserved"]
    C -- "revoked, reason=Rotated,<br/>within grace seconds" --> E["Benign concurrent rotation<br/>→ allow, issue new pair"]
    C -- "revoked otherwise" --> F["REPLAY DETECTED<br/>revoke ENTIRE family"]
    D --> G["200: new tokens"]
    E --> G
    F --> X["401"]
```

### 3.4 Platform admin login

```mermaid
flowchart TD
    A["POST /platform/auth/login<br/>(platform host only)"] --> B["Password check<br/>(platform membership required)"]
    B --> C["TOTP check: AES-GCM secret (dedicated key),<br/>±1 step window, constant-time compare"]
    C --> D{"Step already used?"}
    D -- yes --> X["401 — replay blocked by atomic<br/>conditional UPDATE on LastUsedStep"]
    D -- no --> E["Separate TOTP failure counter<br/>(independent of password counter) + lockout"]
    E --> F["IssuePlatformToken: 10-min bearer,<br/>platform_admin claim, NO refresh token"]
```

**Functions to know:** `RegisterFailedLoginAttemptAsync` (atomic CASE-based counter — concurrent attempts can't lose increments), `TryRotateAsync` (rotation adjudication), `IsPlatformAdministratorAsync` lives in Access but is consumed here via Integration (see §7).

---

## 4. Module: Tenant

**Job:** what a business is — tenant (business) records, membership, settings, lifecycle; the source of "which tenant is this request for?"

### 4.1 Key classes

```mermaid
classDiagram
    class TenantService {
        +CreateBusinessAsync()
        +RenameAsync()
        +ChangeStatusAsync()
    }
    class TenantMembershipService {
        +AddMemberAsync()
        +RemoveMemberAsync()
    }
    class TenantMembershipReader {
        +FindFreshAsync() per-request validation
        +FindPreferredActiveTenantIdAsync()
    }
    class TenantInfoProvider {
        +GetAsync() short-TTL cached
    }
    class TenantIdLookup {
        +ExistsAsync() used by Subscription
    }
    class TenantDbContext {
        Tenants, Members, Settings, Audit, Outbox
        only filter: soft-delete (RemovedAt)
    }
    class TenantOutboxPublisherService {
        BackgroundService
    }
    class TenantEventPublisher {
        +Publish() writes outbox rows
    }
    TenantService --> TenantDbContext
    TenantMembershipService --> TenantDbContext
    TenantMembershipReader --> TenantDbContext
    TenantService --> TenantEventPublisher
```

> Isolation note (corrected by the Dec-4 review): Tenant has **no EF tenant filter** — every repository method predicates `TenantId` explicitly, and membership is re-validated fresh on every request.

### 4.2 Business creation (onboarding entry point)

```mermaid
sequenceDiagram
    participant U as New user (authenticated)
    participant OB as Integration:<br/>OnboardingBusinessService
    participant TS as TenantService
    participant AC as Access (via Integration)
    participant SB as Subscription (via Integration)
    U->>OB: CreateBusiness(name, ...)
    OB->>TS: create tenant + owner membership
    TS-->>OB: tenant id
    OB->>AC: provision Owner role from template (D-023, provision-once)
    OB->>SB: TryStartTrialAsync — inside SubscriptionSystemCall scope
    Note over SB: picks Recommended public plan,<br/>starts FREE TRIAL automatically (D-026:<br/>no plan choice at signup)
    SB-->>U: business ready, trial running
```

---

## 5. Module: Access (RBAC)

**Job:** who may do what, where — roles, permissions, scopes (platform scope + one scope per tenant), effective-access computation and caching, last-owner/last-admin protection, and the RLS plumbing.

### 5.1 Key classes

```mermaid
classDiagram
    class AccessAssignmentService {
        +SetRolesAsync() per-scope advisory lock
        -AccessGuard.Holds anti-escalation check
        -last-owner / last-admin guard
    }
    class AccessPermissionChecker {
        +CheckAsync() effective access
        +fresh vs cached paths
    }
    class AccessCache {
        +GetOrResolveAsync() generation-based
        invalidation + DB cross-instance records
    }
    class AccessMaintenance {
        +ReconcileTenantRolesAsync()
        +ProvisionMissingScopesAsync()
    }
    class AccessBootstrap {
        +platform Administrator role sync
    }
    class AccessDbContext {
        Roles, Permissions, Assignments,
        AuditEntries, CacheInvalidation
    }
    class RlsContext {
        +EnterSystem()
        GUCs: app.tenant_id, app.scope_type/id, app.is_system
    }
    AccessAssignmentService --> AccessDbContext
    AccessPermissionChecker --> AccessCache
    AccessPermissionChecker --> AccessDbContext
    AccessMaintenance --> AccessDbContext
```

### 5.2 Permission check workflow (every protected request)

```mermaid
flowchart TD
    A["Permission needed<br/>(scope, permission)"] --> B{"Write / management<br/>permission?"}
    B -- yes --> C["FRESH check — bypass cache<br/>(IAuthorityPolicy.RequiresFreshAuthority)"]
    B -- no --> D["Cached effective access<br/>(IAccessCache, 30s TTL,<br/>generation invalidation)"]
    C --> E["Load assignments for<br/>(user, scope, membership generation)"]
    D --> E
    E --> F{"Permission in<br/>effective set?"}
    F -- yes --> G["ALLOW"]
    F -- no --> H["DENY 403"]
```

### 5.3 Role assignment with anti-escalation

```mermaid
flowchart TD
    A["SetRolesAsync(actor, scope, target, roles)"] --> B["Acquire per-scope advisory lock"]
    B --> C["Re-check membership inside the lock"]
    C --> D["Compute actor's FRESH effective access"]
    D --> E{"Resulting permission set<br/>⊆ actor's own set?"}
    E -- no --> X["AccessErrors.Escalation — refused"]
    E -- yes --> F{"Would strip the LAST<br/>Owner / Administrator?"}
    F -- yes --> X2["Refused (last-owner guard)"]
    F -- no --> G["Apply + write ACCESS audit entry<br/>+ bump cache generation"]
```

**Role templates (D-023, provision-once):** platform Administrator; per-tenant Owner (full), Manager, Cashier, Waiter, Kitchen — provisioned when a business is created; the tenant Owner may customize roles afterwards, platform templates are never overwritten.

---

## 6. Module: Subscription

**Job:** the money — plans & versions, per-tenant subscriptions, invoices, manual payments (tenant-submitted transfers + admin-recorded cash), entitlements, and the lifecycle engine (trials, renewals, grace, expiry). *Payments deliberately live here, not in a separate module (D-029).*

### 6.1 Key classes

```mermaid
classDiagram
    class SubscriptionService {
        facade: one scoped instance
        guards: GuardPlatform / GuardTenant
    }
    class IPlatformSubscriptionService {
        21 methods: plans, assign, verify,
        record cash, pending queue, audit
    }
    class ITenantSubscriptionService {
        9 methods: my subscription, invoices,
        submit payment, entitlements view
    }
    class SubscriptionPlanOperations {
        plans, versions, features, entitlements
        validation batched, cap 100 (D-031)
    }
    class SubscriptionTenantOperations {
        assign, overrides, status, trial extension
    }
    class SubscriptionPaymentOperations {
        SubmitPayment / VerifyPayment / settle
    }
    class SubscriptionPaymentRecorder {
        RecordCashPayment (operator path)
    }
    class SubscriptionLifecycleOperations {
        ProcessDueAsync: rollover, renew, expire
    }
    class SubscriptionLifecycleWorker {
        BackgroundService: every 1 min, batch 200
    }
    class SubscriptionEntitlementReader {
        GetEntitlement / HasFeature / IsWithinLimit
        4 plain single-table lookups (D-036)
    }
    class SubscriptionDbContext {
        HasQueryFilter TenantId on 4 entities
        fail-closed (D-030)
    }
    SubscriptionService --> SubscriptionPlanOperations
    SubscriptionService --> SubscriptionTenantOperations
    SubscriptionService --> SubscriptionPaymentOperations
    SubscriptionPaymentOperations --> SubscriptionPaymentRecorder
    SubscriptionService --> SubscriptionLifecycleOperations
    SubscriptionLifecycleWorker --> SubscriptionLifecycleOperations
```

### 6.2 Subscription state machine

```mermaid
stateDiagram-v2
    [*] --> Trialing: business created (auto-trial, D-026)
    [*] --> Pending: assigned, starts in future
    Trialing --> Active: first invoice paid (conversion)
    Trialing --> PastDue: trial ends, invoice unpaid
    Pending --> Active: start reached + paid
    Active --> PastDue: period ends, renewal invoice unpaid
    PastDue --> Active: payment verified / cash recorded
    PastDue --> Expired: grace period ends
    Active --> Suspended: platform action
    Suspended --> Active: platform reactivates
    Active --> Cancelled: cancel (at period end)
    Trialing --> Cancelled: cancel
    Expired --> [*]
    Cancelled --> [*]
```

### 6.3 Tenant pays online (transfer / JazzCash / Easypaisa)

```mermaid
sequenceDiagram
    participant T as Tenant (Owner/Manager)
    participant API as Subscription endpoint
    participant SVC as SubscriptionPaymentOperations
    participant DB as PostgreSQL
    participant P as Platform admin
    T->>API: SubmitPayment(invoice, method, reference, amount)
    API->>SVC: guard: subscription.payments.submit (FRESH)
    SVC->>DB: reference already used? (global check,<br/>case-insensitive, non-Rejected)
    alt reference is CASH-*
        SVC-->>T: 409 payment_reference_reserved (D-035)
    end
    SVC->>DB: insert payment (PendingReview)
    Note over DB: DB unique index on (upper(Method), upper(Reference))<br/>WHERE Status ≠ Rejected — race-proof (D-031)
    P->>API: VerifyPayment(payment, approve)
    API->>SVC: guard: platform.subscriptions.manage (FRESH)
    SVC->>DB: settle: invoice → Paid,<br/>subscription Trialing/PastDue → Active,<br/>plan change (if pending) applies at renewal (D-025)
    SVC-->>P: activated automatically (online payment, D-029)
```

### 6.4 Cash paid in person

```mermaid
sequenceDiagram
    participant P as Platform admin
    participant API as Platform endpoint
    participant REC as SubscriptionPaymentRecorder
    participant DB as PostgreSQL
    P->>API: RecordCashPayment(tenant, invoice, amount)
    API->>REC: guard: platform.subscriptions.manage (FRESH)
    REC->>DB: amount == outstanding? tenant/invoice valid?<br/>(404 wrong tenant · 409 settled or pending exists)
    REC->>DB: create payment Source=PlatformRecorded,<br/>Status=Approved, Reference=CASH-{invoiceNumber}
    REC->>DB: settle in the SAME transaction → subscription Active
    REC-->>P: done — cash activates manually by admin (D-029)
```

### 6.5 Lifecycle worker (trials, renewals, expiry)

```mermaid
flowchart TD
    A["Every 1 minute<br/>SubscriptionLifecycleWorker"] --> B["ProcessDueAsync<br/>(system context, IgnoreQueryFilters)"]
    B --> C["Load due subscriptions (≤200)<br/>+ overdue invoices (≤200)"]
    C --> D{"For each due item"}
    D --> E["Trial ended → rollover:<br/>issue first paid invoice"]
    D --> F["Period ended → RenewAsync:<br/>issue renewal invoice<br/>(idempotency key = same operation key,<br/>no double issuance)"]
    D --> G["Grace ended → Expire"]
    E --> H["One transaction per batch<br/>(known at-scale item: per-row queries,<br/>chunked commits scheduled)"]
    F --> H
    G --> H
```

### 6.6 Entitlement check (how future modules will ask "can this tenant do X?")

```mermaid
flowchart TD
    A["GetEntitlementAsync(tenantId, featureKey)"] --> B["Q1: current subscription<br/>(not Cancelled/Expired/Suspended, latest start)"]
    B --> C{"Entitled now?<br/>(status + period/trial/grace windows)"}
    C -- no --> X["Default DTO: not configured, no access"]
    C -- yes --> D["Q2: feature (active?) → type"]
    D --> E["Q3: plan entitlement<br/>(PlanVersionId, FeatureKey)"]
    E --> F["Q4: tenant override<br/>(SubscriptionId, FeatureKey)"]
    F --> G{"Override exists?"}
    G -- yes --> H["Override wins"]
    G -- no --> I{"Plan entitlement exists?"}
    I -- yes --> J["Plan value"]
    I -- no --> K["Unconfigured DTO (feature type only)"]
```

---

## 7. Integration — the wiring layer

**Job:** the only place modules meet. Owns **no** external infrastructure (email lives in Web, captcha in Identity).

| Component | What it does |
|---|---|
| `OnboardingBusinessService` | Orchestrates signup: Tenant creates business → Access provisions Owner role → Subscription starts trial (inside `SubscriptionSystemCall` scope, because the guard would otherwise deny a brand-new tenant) |
| `TenantClaimsContributor` | At login/refresh: emits the `tenant_id` claim (preferred active tenant) into Identity tokens |
| `PlatformAdminClaimsContributor` | At login/refresh: emits `platform_admin=true` **only** for Administrator-role holders (targeted `UserHasRoleAsync` check, D-031/D-034) |
| `SubscriptionPermissionCheckerBridge` | Implements Subscription's `ISubscriptionPermissionChecker` port over Access's `IPermissionChecker` — Subscription never references Access |
| `PlatformAdministratorProvider` | Targeted "is this user a platform admin?" for Identity's platform flows |
| Event handlers | `TenantMemberAdded`, `TenantStatusChanged`, … → keep Access scopes in sync with Tenant membership |
| `IntegrationRegistrationTests` (tests) | Assert the full contributor/handler set is registered — composition can't silently lose a piece |

```mermaid
flowchart LR
    ID["Identity<br/>SessionIssuer"] -->|"ITokenClaimsContributor"| INT["Integration contributors"]
    INT -->|"membership query"| TN["Tenant"]
    INT -->|"UserHasRoleAsync"| AC["Access"]
    SB["Subscription<br/>ISubscriptionPermissionChecker"] -->|"port"| INT2["Integration bridge"]
    INT2 --> AC
    TN -->|"outbox events"| INT3["Integration handlers"]
    INT3 --> AC
```

---

## 8. Web host — composition & startup

```mermaid
flowchart TD
    A["Program.cs (31 lines)"] --> B["ServiceComposition<br/>AddCoreKitServices: Identity → Tenant →<br/>Access → RLS → Integration → Subscription"]
    B --> C["StartupComposition<br/>ValidateDatabaseAsync"]
    C --> D{"Environment?"}
    D -- Development --> E["Apply migrations"]
    D -- Production --> F["FAIL CLOSED if any of the<br/>4 contexts has pending migrations"]
    F --> G["Seed check"]
    E --> G
    G --> H["ReconcileTenantRolesAsync<br/>(templates exist for every tenant)"]
    H --> I["PipelineComposition<br/>UseCoreKitPipeline: forwarded headers →<br/>host gating → tenant resolution → auth →<br/>RLS → rate limiting → endpoints →<br/>platform audit middleware"]
    I --> J["Serving requests"]
```

---

## 9. Background processing (outbox pattern)

Identity and Tenant each have an outbox: state changes write an event row **in the same transaction** as the change; a publisher service delivers it afterwards — no change is ever lost if the process dies mid-request.

```mermaid
flowchart LR
    A["Request changes state"] --> B["Write change + outbox row<br/>(one transaction)"]
    B --> C["OutboxPublisherService<br/>(lease claim via conditional UPDATE)"]
    C --> D["Deliver to handlers<br/>(Integration handlers, email, …)"]
    D --> E{"Success?"}
    E -- yes --> F["Mark delivered"]
    E -- no --> G["Exponential backoff + jitter<br/>(5s → 15 min cap), max 10 attempts"]
    G --> C
    G -- "10 failures" --> H["Dead-letter + error logged"]
    F --> I["Retention service<br/>cleans old delivered rows"]
```

Hosted services inventory: Identity outbox publisher + retention, Tenant outbox publisher + retention, Identity background work queue, token retention, Access cache-invalidation retention, platform Administrator role sync, Subscription lifecycle worker.

---

## 10. Data map (one database, four schemas)

| Schema | Owner | Key tables |
|---|---|---|
| `identity` | Identity | Users, RefreshTokens (families), PlatformTotp, Outbox |
| `tenant` | Tenant | Tenants, TenantMembers, TenantSettings, TenantAuditLogs, Outbox |
| `access` | Access | Roles, Permissions, RolePermissions, Assignments, AuditEntries, CacheInvalidation |
| `subscription` | Subscription | Plans, PlanVersions, Features, PlanEntitlements, TenantSubscriptions, SubscriptionOverrides, SubscriptionInvoices (+lines), ManualPayments, SubscriptionAuditLogs |

Isolation summary: Subscription = EF query filters (fail-closed) · Tenant/Access = explicit predicates + composite FKs + fresh membership validation · RLS policies = go-live gate (D-033), session variables already set by interceptors on all four contexts.

---

## 11. End-to-end: the whole product story in one picture

```mermaid
flowchart TD
    A["👤 Person signs up<br/>(Identity: RegistrationService)"] --> B["Creates a business<br/>(Integration onboarding)"]
    B --> C["Tenant created + Owner role provisioned<br/>(Tenant + Access)"]
    C --> D["FREE TRIAL starts automatically<br/>on the Recommended plan (Subscription)"]
    D --> E["Owner invites staff, assigns roles<br/>Manager / Cashier / Waiter / Kitchen (Access)"]
    E --> F{"Trial ends or plan renews"}
    F --> G["Invoice issued (Lifecycle)"]
    G --> H{"How do they pay?"}
    H -- "Bank / JazzCash / Easypaisa" --> I["Tenant submits reference →<br/>admin verifies → auto-activation"]
    H -- "Cash in person" --> J["Admin records cash →<br/>manual activation"]
    I --> K["Subscription ACTIVE<br/>entitlements drive what the<br/>business can use"]
    J --> K
    K --> L["🔜 NEXT: Store, Menu, Orders modules<br/>consume tenant context + permissions<br/>+ entitlements from this foundation"]
```

---

## 12. Standing gates & known limits (not defects)

| Item | Status |
|---|---|
| RLS database policies | Hard go-live gate before first production tenant data (D-033); executable plan in `docs/RLS-IMPLEMENTATION-PLAN.md` |
| Secrets rotation + git-history purge | Owner action; tree is clean, history not yet purged |
| PostgreSQL verification of payment index + concurrent submissions | Scheduled pre-deployment (tests run on SQLite) |
| Updated `ci.yml` (test-count guards) | Awaits owner's web-editor route to master |
| Lifecycle batch efficiency, 2nd-instance scaling | At-scale items, documented in the Dec-4 Deep Review |
| Product modules (Store, Catalog, Orders, Frontend) | Not started — the roadmap's next phase |
