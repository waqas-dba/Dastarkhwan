# Dastarkhwan — RLS Implementation Plan (Go-Live Gate D-033)

> **Current-state reconciliation (2026-12-22, VER-RLS-001 / VER-DEP-001).**
> Sections below preserve the plan's history; where they conflict with this
> box, this box (and the code it cites) wins.
>
> - **Twelve modules/schemas**, not seven/six/ten: `identity`, `tenant`,
>   `access`, `subscription`, `delivery`, `printing`, `store`, `catalog`,
>   `orders`, `payments`, `flags`, `notifications`. Startup
>   (`StartupComposition.ValidateDatabaseAsync`), health readiness, the
>   role script (`docs/database/sql/create-app-role.sql`), migrate/restore
>   scripts and the PostgresSecurity harness all cover twelve.
> - **Scope declaration is unconditional.** `AddAccessRls` registers
>   `RlsContext`, the `IRlsSystemScope` seam and the session-sync
>   interceptors on all twelve DbContexts, and `UseRls` installs the
>   request middleware, **whether or not `Access:Rls:Enabled` is set**
>   (`CoreKit.Access/Rls/RlsServiceCollectionExtensions.cs`,
>   `ServiceComposition.AddCoreKitModules`). Migrated FORCE policies bind
>   the restricted runtime role as soon as their migrations are applied;
>   the flag never controlled policy existence or GUC declaration. The
>   flag now gates **only** the D-033 §9 startup activation probe (the
>   90-policied-table inventory check in `ValidateDatabaseAsync`) and the
>   `RequireInProduction` startup gate. Turning it off does **not**
>   disable RLS, restore visibility, or make a policied database safe to
>   run without declared scopes — that combination hid platform/branch
>   membership in the 2026-12-21 owner regression.
> - **Inventory:** 90 policied tables (ENABLE+FORCE+policy) plus the
>   named unpolicied-by-design exclusions, enforced by the startup probe
>   and pinned by `CoreKit.PostgresSecurity.Tests`
>   (`RoleAndStartupTests.PolicyInventory...`,
>   `AllPolicyTablesRlsTests`). The §2.3 classification tables are the
>   historical seven-schema subset, not the current inventory.
> - **Activation remains owner-gated** (§9): role creation, runtime
>   connection switch and `Access:Rls:Enabled=true` in production are
>   still the owner's checklist act. Nothing here claims production
>   activation has happened.

**Status:** Readiness refreshed 2026-12-05 (Theme K, D-063); **gate package
completed 2026-12-06 (D-079)** — **activation is owner-gated**. The
classification (§2.3) now covers all **57 tables across seven schemas** (Catalog's
13 added — audit F-02; Orders' 6 added 2026-12-09, D-103; Orders' notification
table added 2026-12-09, D-119), the six policy migrations (§6) are **written** and sit
unapplied in the modules' migration streams, the app-role script (§4/§6) covers
seven schemas with least-privilege tightening (audit F-08), the E-8 plumbing
(§2.2) and the background-service system-scope wraps (§5) are landed. All of it
was written as inert while `Access:Rls:Enabled` stayed `false`; that
posture is superseded — scope declaration is now unconditional and
migrated policies bind the restricted role flag or no flag (see the
reconciliation box above). Production activation (role switch + flag)
still waits for the owner to run the Activation Checklist (§9) at go-live.
**Gate:** `decisions.md` D-033 — no production deployment carrying real tenant data until
this plan is executed and its verification suite (§7) is green.
**Baseline:** master `aee902a` (2026-12-04); classification refreshed against
`342d17f` (2026-12-05), the review-remediation branch head at refresh time;
Catalog classification and the policy migrations added against `b210c62`
(2026-12-06, D-079).
**Scope (current):** the twelve module schemas (`identity`, `tenant`, `access`,
`subscription`, `delivery`, `printing`, `store`, `catalog`, `orders`, `payments`,
`flags`, `notifications`) in the single PostgreSQL database `dastarkhwan_db`, the
runtime/migration role split, and every background path that touches tenant tables.
(The original seven-schema scope is preserved in the history below.)
**Findings closed (readiness only):** DBA-1 (role script now exists, §4/§6),
DBA-2 (E-8 resolved, §2.2), DBA-3 (classification + worker inventory refreshed,
§2.3/§5), SEC-3 (the DB backstop is now an executable gate, §9 — not an open design
note). **Gate-package completion (D-079):** audit F-01 (policy migrations now
exist as real migration SQL), F-02 (Catalog classified, granted and migrated),
F-08 (grant tightening), F-09 (savepoint-rollback invalidation), F-17
(default-privilege constraint documented), F-18 (context-less interceptor
constructor removed).

**Ground rules for the implementing task**

- The application-layer isolation (EF query filters, D-030 service guards) is **not**
  removed or weakened. RLS is a third, independent layer underneath it, not a replacement.
- Policy SQL ships only as hand-written migrations (§6), following the raw-SQL precedent
  of `20261204120000_AddPaymentReferenceUniqueIndex`. No policy is EF-modeled.
- No secret value is ever written to code, config, or this document. The runtime role's
  password is operator-supplied at go-live and lives only in the secrets store.

---

## 1. Objective & gate criteria

**Objective:** make PostgreSQL itself refuse cross-tenant rows, so that a tenant-isolation
failure requires an application bug **and** a policy failure at the same time. Policies are
driven by the session variables the existing plumbing already sets on every connection:
`app.current_user_id`, `app.current_tenant_id`, `app.is_platform_admin`, `app.is_system`,
`app.platform_scope` (FA-DB-01 narrower check-then-scope leg, platform-plane rows only).

The gate (D-033) is passed when **all** of the following are observed, not assumed:

- [ ] Every table listed as policy-bearing in §2.3 has RLS `ENABLE`d and `FORCE`d, with
      the §3 policies applied through migrations.
- [ ] The web application connects as the non-owner runtime role `dastarkhwan_app`
      (no `BYPASSRLS`, owns nothing); migrations still run as the owner (§4).
- [ ] `Access:Rls:Enabled` is `true` in the production configuration, and every
      background path in the §5 inventory runs inside an RLS system scope.
- [ ] The E-8 session-variable question is resolved as specified in §2.2.
      *(Readiness: resolved and landed inert, 2026-12-05 — see §2.2.)*
- [ ] The PostgreSQL verification suite (§7) is green in CI, including the composed
      smoke test running as the runtime role.
- [ ] `docs/DEPLOYMENT.md` reflects the role split (§1/§3 there) and the D-033 gate box
      in its §4 is checked with the run recorded in `current-state.md`.

---

## 2. Current state

### 2.1 Plumbing inventory — what already exists

All of this is in `CoreKit.Access/Rls/` today and needs no redesign:

| Piece | Behaviour |
|---|---|
| `RlsSession` | One `SELECT set_config(...)` statement syncs all four GUCs onto a physical Npgsql connection. Values: user/tenant as `"D"`-format Guids or empty string; admin/system as `'true'`/`'false'`. Per-connection applied-state is tracked in a `ConditionalWeakTable`, so a scope change on an already-open connection is re-applied before the next command. `Reset` clears the GUCs before the connection returns to the pool (matters behind PgBouncer). Since the E-8 resolution (§2.2) the sync is transaction-local whenever a transaction is attached. |
| `RlsContext` | `AsyncLocal<RlsState>` (`UserId`, `TenantId`, `IsPlatformAdmin`, `IsSystem`). During a request, `Current` folds in the live `HttpContext.Items` values (`AccessScopeContextItemKeys.TenantId`, `...PlatformScope`), so a tenant resolved by an endpoint filter after the middleware ran is still seen. Scopes: `EnterRequest`, `Enter`, `EnterSystem`. It also implements the contracts-level `IRlsSystemScope` so modules that may only reference `CoreKit.Access.Contracts` can enter the system scope without a direct `CoreKit.Access` project reference (§5). |
| `RlsMiddleware` | Runs via `UseRls()` after `UseAuthentication` and `UseTenant`. Enters the request scope with the authenticated user id. If the token carries the platform-admin claim, the claim is **confirmed against the database** (`IPermissionChecker.HasPlatformPermissionAsync`) inside `EnterSystem()` — the lookup runs as system so the policies it is about to enable cannot block it. |
| `RlsConnectionInterceptor` | On open: invalidate + sync. On close: reset GUCs. |
| `RlsTransactionInterceptor` | On transaction start: re-sync with the transaction attached (transaction-local GUCs, §2.2). On rollback, commit, or transaction failure: invalidate the connection's applied state, forcing a re-sync before the next command. |
| `RlsCommandInterceptor` | Before every reader/non-query/scalar command: re-sync if `RlsContext.Current` changed since the connection was opened. |
| Registration | `AddAccessRls` registers the `RlsContext` singleton (and its `IRlsSystemScope` mapping) and the interceptors **unconditionally**; `UseRls` likewise installs `RlsMiddleware` whenever `AddAccessRls` was called. `Access:Rls:Enabled` (default `false`) gates only the §9 startup activation probe and the RequireInProduction gate. `Dastarkhwan.Web/Composition/ServiceComposition.cs` attaches the interceptors to all twelve DbContexts (Identity, Tenant, Access, Subscription, Delivery, Printing, FeatureFlags, Notifications, Store, Catalog, Orders, Payments). |

Current state: the policy migrations exist across all twelve modules
(90 policied tables) and bind the restricted runtime role wherever they
have been applied, flag or no flag, because scope declaration is
unconditional. What remains owner-gated is the production activation
act itself: creating/switching to `dastarkhwan_app` in production and
setting `Access:Rls:Enabled=true` so the §9 startup probe verifies the
inventory on every boot. Do not read `Enabled=false` as "RLS off": with
policies applied and the runtime role restricted, rows are policy-bound
either way; the flag only skips the probe (startup logs that warning).

FA-DB-01 split (2026-12-17): the `PlatformScope` request item no longer
derives `IsPlatformAdmin`. It maps only to the narrower `app.platform_scope`
GUC, established check-then-scope (after a platform permission/membership
check passes; the pre-check `UsePlatformScope` is retired), and policies
admit it only on platform-plane rows (`ScopeType='platform'` Access rows,
platform members), SELECT-only (`*_platform_select` policies; the FOR ALL
policies carry no platform_scope leg, so writes never ride it) — never
tenant rows. `app.is_platform_admin` is set only from `RlsMiddleware`'s
database confirmation. Must-fix (same day): platform services are
cross-tenant by design, so once a SPECIFIC platform permission passes,
the endpoint filter (and the members-manage service leg) enters RLS
system scope (`app.is_system`) for the handler — subscriptions incl.
money corrections, tenants, orders erasure/support, access/staff,
identity users, operations. A limited role (e.g. subscriptions-manage
only) therefore works under FORCE RLS without becoming a DB-confirmed
administrator, while a failed check enters nothing and the
membership-only self read stays on the SELECT leg. Authorization remains
the specific permission check; system scope is its post-check execution
posture, audit-logged per module as before.

### 2.2 The E-8 question — RESOLVED (DBA-2, landed inert 2026-12-05)

`RlsSession` originally set every GUC with `set_config(name, value, false)` —
**session-level** — leaving the window the review named E-8: PostgreSQL treats
`SET`/`set_config` as transactional, so a rollback reverts values set inside the
rolled-back transaction, and a command issued on the same physical connection between
the rollback and the next re-sync would run under the pre-rollback values.

**Resolution (design + plumbing, both landed in Theme K, inert while the flag is off):**

1. **Transaction-local inside a transaction.** When `RlsSession` syncs **while a
   transaction is attached** (the command-interceptor paths already pass
   `command.Transaction` through, and the transaction interceptor now syncs on
   transaction start), it uses transaction-local `set_config(name, value, true)`:
   the values live and die with the transaction, and a rollback removes them by
   construction. When syncing a bare connection at open (no transaction), it keeps
   session-level `false`. The SQL is selected by one pure helper
   (`RlsSession.SqlFor(bool)`), pinned by unit tests.
2. **Re-sync on transaction begin.** `RlsTransactionInterceptor.TransactionStarted`
   (sync + async) syncs the session with the new transaction attached, so the first
   command of every transaction already runs under transaction-local values for the
   current `RlsContext`.
3. **Invalidation on every transaction end.** The transaction interceptor
   invalidates the connection's applied state on rollback, **commit**, and failure.
   Commit matters for the local case: transaction-local values die at commit, so the
   next sync must not be skipped on the strength of the in-transaction sync.
   `RlsSession`'s skip rule additionally refuses to skip a session-level sync when
   the last applied sync was transaction-local (`RlsSession.ShouldSkip`), as
   belt-and-braces if an end event is ever missed. The command interceptor's
   pre-command re-sync stays as the final safety net for session-level values.
4. **No inertness (superseded).** Registration was originally gated on
   `Access:Rls:Enabled`; that gating caused the 2026-12-21 regressions
   (startup writers 42501, platform/branch membership invisible) once
   policies were migrated but the flag stayed off. `AddAccessRls`,
   `RlsBuilder.On<TContext>()` and `UseRls` are now unconditional: GUCs
   are declared on every command in every environment, and the flag
   gates only the §9 activation probe.
5. **Proof still owed at activation.** The pooled-connection rollback test in §7
   (proof 7) is a gate criterion, not a nice-to-have — it needs real PostgreSQL and
   therefore runs on activation day, not in this readiness pass. The unit-level
   pins landed with the plumbing cover the SQL selection, the skip rule, and the
   interceptor invalidation contract at the level the SQLite/no-PG harness allows.

### 2.3 Table inventory — what carries tenant data (refreshed 2026-12-05, DBA-3)

Derived from each module's DbContext model at `342d17f` (five schemas) and
extended to Catalog at `b210c62` (D-079, from the 2026-12-06 audit §D.6) —
**every table in the then-seven DbContexts is listed** (historical subset;
the current twelve-schema inventory is the startup probe's 90 policied
tables plus named exclusions — see the reconciliation box). Each table carries exactly one
**classification**:

- **(a) Tenant-scoped direct** — the row itself carries the tenant key (a `TenantId`
  column, or Access's `ScopeType`/`ScopeId` pair): policy template (a) of §3, or
  template (b) for the Access scope variant.
- **(b) Child via parent** — no tenant key of its own; the policy is an
  `EXISTS`-over-parent predicate (template (c) of §3) over the named parent chain.
  PostgreSQL RLS is per-table and does **not** follow foreign keys, so every child
  needs its own policy.
- **(c) Platform-global / reference** — no tenant dimension; platform/system access
  only (template (d) of §3 where a policy applies, otherwise no tenant policy and
  access governed by the app role's grants + service layer).
- **(d) Excluded** — no policy in this gate, with the reason stated. Per D-033 the
  Identity schema is excluded.

**Counts: (a) 27 · (b) 24 · (c) 6 · (d) 6 · total 63 tables.**
(Policy-bearing: the 27 (a) + 24 (b) + `ACCESS_PlatformMembers` via template
(d) = 52 tables; the five (c) catalog/reference tables and the six (d) tables
carry no policy. The 46th policy is `ORD_OrderNotifications` (D-119); the
47th is `ORD_TableSessions` (D-121); the 48th is
`ORD_OrderNotificationReads` (D-124, B-06); the 49th is `ORD_DataErasureLogs`
(D-128, B-21); the 50th and 51st are `ORD_Customers` and
`ORD_CustomerAddresses` (D-131, A-01); the 52nd is `STO_StoreQrs`
(D-134, A-02).)

**Schema `identity`** (`IdentityDbContext`) — no tenant column exists; a user is a
global identity that can belong to many tenants. Per D-033 the whole schema is
**excluded (d)**: row protection is by user id at the service layer. A by-user RLS
design is explicitly out of scope: refresh tokens are looked up *before*
authentication, when no user GUC exists yet, so user policies do not fit the request
lifecycle without a redesign. Revisit only as a separate decision. **Activation
consequence:** the app role still receives grants on this schema (§4) — exclusion
is from *policies*, not from the role split.

| Table | Class | Reason / note |
|---|---|---|
| `Identity_Users` | (d) excluded | Identity schema excluded per D-033 (above) |
| `Identity_RefreshTokens` | (d) excluded | Looked up pre-authentication; no GUC exists yet |
| `Identity_EmailVerificationTokens` | (d) excluded | Same pre-authentication shape |
| `Identity_OutboxMessages` | (d) excluded | Identity schema; publisher/retention need no system scope (§5) |
| `Identity_AuditLogs` | (d) excluded | Identity schema (SEC-4, D-064); written pre-authentication and for unknown identifiers — no GUC exists yet |

**Schema `tenant`** (`TenantDbContext`):

| Table | Tenant key | Class |
|---|---|---|
| `TENANT_Tenants` | its `Id` **is** the tenant id | **(d) excluded** — tenant resolution must read this table before any tenant context exists; membership validation in the services is the control |
| `TENANT_Settings` | `TenantId` | (a) |
| `TENANT_Members` | `TenantId` | (a) |
| `TENANT_AuditEntries` | `TenantId` | (a) |
| `TENANT_OutboxMessages` | `TenantId` | (a) — the publisher is a background worker and reaches rows through the system branch (§5) |

**Schema `access`** (`AccessDbContext`) — no plain tenant column; authorization is
**scope-based**: `ScopeType` is `'tenant'` or `'platform'` (`AccessScope` in
Access.Contracts), and `ScopeId` is the tenant id or the fixed platform id
`00000000-0000-0000-0000-000000000001`:

| Table | Key | Class |
|---|---|---|
| `ACCESS_Roles` | `ScopeType` + `ScopeId` | (a), scope variant — template (b) |
| `ACCESS_Assignments` | `ScopeType` + `ScopeId` | (a), scope variant — template (b) |
| `ACCESS_AuditEntries` | `ScopeType` + `ScopeId` | (a), scope variant — template (b) |
| `CacheInvalidations` | `ScopeType` + `ScopeId` | (a), scope variant — template (b) |
| `ACCESS_RolePermissions` | none — `RoleId` FK | **(b)** child via parent: `RoleId` → `ACCESS_Roles.Id`, scope predicate over the parent role |
| `ACCESS_PlatformMembers` | `PlatformId` | **(c)** platform-only — template (d) |

**Schema `subscription`** (`SubscriptionDbContext`):

| Table | Tenant key | Class |
|---|---|---|
| `SUB_Plans` | none | **(c)** global plan catalog; public listing is anonymous by design (D-030) |
| `SUB_PlanVersions` | none (`PlanId` → `SUB_Plans`) | **(c)** catalog child of `SUB_Plans`; no tenant ancestry |
| `SUB_Features` | none | **(c)** global reference |
| `SUB_PlanEntitlements` | none (`PlanVersionId` → `SUB_PlanVersions`) | **(c)** catalog child; no tenant ancestry |
| `SUB_PaymentInstructions` | none | **(c)** platform-owned global reference data (D-037): one row per payment method, every tenant reads the active rows |
| `SUB_Subscriptions` | `TenantId` | (a) |
| `SUB_Invoices` | `TenantId` | (a) |
| `SUB_ManualPayments` | `TenantId` | (a) |
| `SUB_TenantAlerts` | `TenantId` | (a) — the tenant alert inbox (D-044); lifecycle collection writes cross-tenant under the system branch (§5) |
| `SUB_AuditLogs` | `TenantId` (**nullable** — platform actions record tenant-less rows) | (a); see the NULL note in §3 |
| `SUB_Overrides` | none — `SubscriptionId` FK | **(b)** child via parent: `SubscriptionId` → `SUB_Subscriptions.Id` |
| `SUB_InvoiceLines` | none — `InvoiceId` FK | **(b)** child via parent: `InvoiceId` → `SUB_Invoices.Id` |

**Schema `store`** (`StoreDbContext`) — new since the original plan baseline; the
module's own discipline (STR-SEC-004) already mirrors the classification: `STO_Stores`
and `STO_Branches` carry a denormalized `TenantId` with tenant query filters, the
grandchild sets carry none and are reached through the tenant-filtered branch, and
`STO_StoreAuditLogs` carries `TenantId` with a fail-closed filter:

| Table | Tenant key | Class |
|---|---|---|
| `STO_Stores` | `TenantId` (UNIQUE — one store per tenant, D-048) | (a) |
| `STO_Branches` | `TenantId` (denormalized) | (a) |
| `STO_StoreAuditLogs` | `TenantId` | (a) |
| `STO_BranchHours` | none — `BranchId` FK | **(b)** child via parent: `BranchId` → `STO_Branches.Id` (branch carries `TenantId`) |
| `STO_BranchSpecialHours` | none — `BranchId` FK | **(b)** child via parent: `BranchId` → `STO_Branches.Id` |
| `STO_BranchSections` | none — `BranchId` FK | **(b)** child via parent: `BranchId` → `STO_Branches.Id` |
| `STO_BranchTables` | none — `BranchId` FK (+ optional `SectionId`) | **(b)** child via parent: `BranchId` → `STO_Branches.Id` (the branch is the tenant chain; the section is a sibling label, not a tenant parent) |
| `STO_BranchTableQrs` | none — `BranchId` FK + `TableId` FK | **(b)** child via parent: `BranchId` → `STO_Branches.Id`. Note: QR validation is anonymous and establishes tenancy *from* the row's chain (D-052) — at activation it runs under the system branch or a dedicated resolver scope, never a tenant GUC (§7 proof 4 must cover this table explicitly) |
| `STO_StoreSlugAliases` | none — `StoreId` FK | **(b)** child via parent: `StoreId` → `STO_Stores.Id` (store carries `TenantId`). Slug resolution itself is global by design; the policy governs row visibility, the resolver's system/platform path is §5 |
| `STO_StoreQrs` | none — `StoreId` FK (+ optional `BranchId` FK) | **(b)** child via parent: `StoreId` → `STO_Stores.Id` (store carries `TenantId`). Added 2026-12-09 (D-134, A-02) with its policy in the `AddStoreQrs` migration that creates the table: policy count 51 → 52. Note: store/branch QR resolution is anonymous and establishes tenancy *from* the row's chain (D-134) — at activation it runs under the system branch, never a tenant GUC (same posture as `STO_BranchTableQrs` above) |

**Schema `catalog`** (`CatalogDbContext`) — added 2026-12-06 (D-079, closing
audit F-02; classification derived by the audit, §D.6, and verified against the
model at `b210c62`). The module's own discipline mirrors Store's: the five
direct tables carry `TenantId` with fail-closed query filters; children carry
none and are reached through filtered parents. Two children are **two-hop**:
their tenant chain composes two parent joins, and the policy predicate must
compose both hops. `BranchId` on `CAT_BranchItemOverrides`/`CAT_MenuBranches`
is a cross-schema value with **no FK** — the tenant chain runs through the
menu side only.

| Table | Tenant key | Class |
|---|---|---|
| `CAT_Products` | `TenantId` | (a) |
| `CAT_Menus` | `TenantId` | (a) |
| `CAT_PublishedMenus` | `TenantId` | (a) — public reads chase the snapshot pointer from a store-scoped menu; at activation the anonymous resolver runs under the system branch (§5), never a tenant GUC |
| `CAT_ImportSessions` | `TenantId` | (a) |
| `CAT_AuditLogs` | `TenantId` (non-nullable — no NULL-row case, unlike `SUB_AuditLogs`) | (a) |
| `CAT_MenuSections` | none — `MenuId` FK | **(b)** child via parent: `MenuId` → `CAT_Menus.Id` |
| `CAT_MenuItems` | none — `MenuId` FK | **(b)** child via parent: `MenuId` → `CAT_Menus.Id` (authoritative chain; the secondary `ProductId` FK is same-tenant by app-layer construction and is not the policy chain) |
| `CAT_MenuBranches` | none — `MenuId` FK | **(b)** child via parent: `MenuId` → `CAT_Menus.Id` |
| `CAT_ProductVariants` | none — `ProductId` FK | **(b)** child via parent: `ProductId` → `CAT_Products.Id` |
| `CAT_ModifierGroups` | none — `ProductId` FK | **(b)** child via parent: `ProductId` → `CAT_Products.Id` |
| `CAT_Modifiers` | none — `GroupId` FK | **(b)** child via **two hops**: `GroupId` → `CAT_ModifierGroups.Id`, then `ProductId` → `CAT_Products.Id` |
| `CAT_BranchItemOverrides` | none — `MenuItemId` FK | **(b)** child via **two hops**: `MenuItemId` → `CAT_MenuItems.Id`, then `MenuId` → `CAT_Menus.Id` |
| `CAT_ImportRows` | none — `SessionId` FK | **(b)** child via parent: `SessionId` → `CAT_ImportSessions.Id` |

**Schema `orders`** (`OrdersDbContext`) — added 2026-12-09 (D-103, the Orders
module build). Per D-033(d) the module ships its EF query filters immediately
and its RLS policies in its own migration (`AddRowLevelSecurityPolicies`);
scope declaration is unconditional (the flag gates only the §9 probe). `ORD_Orders`
carries `TenantId` with the fail-closed query filter; children carry none and
are reached through the filtered parent. `ORD_OrderCounters` carries
`TenantId` but deliberately has **no** query filter (allocation runs under
`pg_advisory_xact_lock` across the tenant's counters; its policy below is the
isolation control). Policy count: 39 → 45. **D-119 (2026-12-09) adds
`ORD_OrderNotifications`** — tenant-direct like `ORD_Orders`, WITH the
fail-closed query filter — and its policy in the `AddOrderNotifications`
migration that creates the table: policy count 45 → 46. **D-121 (2026-12-09)
adds `ORD_TableSessions`** — tenant-direct like `ORD_Orders`, WITH the
fail-closed query filter — and its policy in the
`AddTableSessionsAndDineInOrderLink` migration that creates the table:
policy count 46 → 47. **D-124 (2026-12-09, B-06) adds
`ORD_OrderNotificationReads`** (child via parent over
`ORD_OrderNotifications`): policy count 47 → 48. **D-128 (2026-12-09,
B-21) adds `ORD_DataErasureLogs`** — tenant-direct WITH the fail-closed
query filter: policy count 48 → 49. **D-131 (2026-12-09, A-01) adds
`ORD_Customers`** — tenant-direct like `ORD_Orders`, WITH the
fail-closed query filter — **and `ORD_CustomerAddresses`** — child via
parent over `ORD_Customers` — with both policies in the `AddCustomers`
migration that creates the tables: policy count 49 → 51.

| Table | Tenant key | Class |
|---|---|---|
| `ORD_Orders` | `TenantId` | (a) |
| `ORD_OrderNotifications` | `TenantId` | (a) |
| `ORD_TableSessions` | `TenantId` | (a) |
| `ORD_DataErasureLogs` | `TenantId` | (a) |
| `ORD_Customers` | `TenantId` | (a) |
| `ORD_OrderCounters` | `TenantId` (no EF query filter — see note above) | (a) |
| `ORD_OrderItems` | none — `OrderId` FK | **(b)** child via parent: `OrderId` → `ORD_Orders.Id` |
| `ORD_OrderStatusHistory` | none — `OrderId` FK | **(b)** child via parent: `OrderId` → `ORD_Orders.Id` |
| `ORD_OrderPayments` | none — `OrderId` FK | **(b)** child via parent: `OrderId` → `ORD_Orders.Id` |
| `ORD_OrderNotificationReads` | none — `NotificationId` FK | **(b)** child via parent: `NotificationId` → `ORD_OrderNotifications.Id` |
| `ORD_CustomerAddresses` | none — `CustomerId` FK | **(b)** child via parent: `CustomerId` → `ORD_Customers.Id` |
| `ORD_OrderItemModifiers` | none — `OrderItemId` FK | **(b)** child via **two hops**: `OrderItemId` → `ORD_OrderItems.Id`, then `OrderId` → `ORD_Orders.Id` |

---

## 3. Policy pattern

One predicate shape everywhere. `current_setting(name, true)` (missing-ok) returns an
empty string when the variable was never set, `nullif(..., '')` turns that into `NULL`,
and every comparison against `NULL` is not-true — so **a session with no context set sees
and writes nothing**. That fail-closed property is the point; do not "fix" empty results
by loosening a predicate.

Template letters in this section are the original plan's: classification (a) uses
template (a) — or template (b) for Access's scope variant; classification (b) uses
template (c); classification (c) platform-only tables use template (d);
classification (c) catalog/reference tables and classification (d) tables get **no**
policy (enabling RLS with no policy would deny the app role outright; their control
is the role's grants plus the service layer).

### (a) Tenant-owned table (`TenantId` column)

```sql
ALTER TABLE subscription."SUB_Subscriptions" ENABLE ROW LEVEL SECURITY;
ALTER TABLE subscription."SUB_Subscriptions" FORCE ROW LEVEL SECURITY;

CREATE POLICY tenant_isolation ON subscription."SUB_Subscriptions"
  FOR ALL
  USING (
       current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid
  )
  WITH CHECK (
       current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid
  );
```

`FOR ALL` + `WITH CHECK` covers writes as well as reads: a tenant session cannot insert
or move a row stamped with another tenant's id. **Accuracy note (audit F-05,
corrected in D-079):** no production DbContext derives from
`TenantAwareDbContext` — its only subclass is a test-support context — so
there is **no** EF-side write enforcement in the running system today.
Production write-side tenant protection is the D-030 service-layer guards;
reads are backstopped by the D-030 query filters. The `WITH CHECK` half of
these policies is therefore the first database-layer write enforcement, not
a counterpart to an existing EF layer.

**NULL note (`SUB_AuditLogs`):** tenant-less audit rows (`TenantId IS NULL`) match only
the system/platform branches — the tenant branch compares by equality and `NULL` never
equals. That is the intended visibility: platform-action records are platform data.
The same note applies to any future nullable-`TenantId` (a) table.

### (b) Scope-based table (Access)

```sql
CREATE POLICY scope_isolation ON access."ACCESS_Assignments"
  FOR ALL
  USING (
       current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
    OR ("ScopeType" = 'tenant'
        AND "ScopeId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
  )
  WITH CHECK ( <same predicate> );
```

A tenant session sees only its own scope's rows; platform-scope rows are visible to the
platform and system branches only. Anything that legitimately reads across scopes —
tenant provisioning into Access, bootstrap — already runs as integration/system
composition and takes the system branch (§5).

### (c) Child table (no tenant/scope column of its own)

```sql
CREATE POLICY tenant_isolation ON subscription."SUB_InvoiceLines"
  FOR ALL
  USING (EXISTS (
    SELECT 1 FROM subscription."SUB_Invoices" i
    WHERE i."Id" = "InvoiceId"
      AND (   current_setting('app.is_system', true) = 'true'
           OR current_setting('app.is_platform_admin', true) = 'true'
           OR i."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
  ))
  WITH CHECK ( <same EXISTS> );
```

The parent table's own policy also applies inside the subquery; the branches are kept
identical to the parent's predicate so the composition is consistent (a row is visible
through the child exactly when its parent is visible directly). `ACCESS_RolePermissions`
uses the same shape over `ACCESS_Roles` with the scope predicate from (b); the Store
grandchildren use it over `STO_Branches` (and `STO_StoreSlugAliases` over `STO_Stores`)
with the tenant predicate from (a). The §7 suite must cover the child tables
explicitly — they are the easiest place for this pattern to silently under- or
over-match.

### (d) Platform-only table (`ACCESS_PlatformMembers`)

```sql
CREATE POLICY platform_isolation ON access."ACCESS_PlatformMembers"
  FOR ALL
  USING (
       current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
  )
  WITH CHECK ( <same predicate> );
```

Platform membership is read during sign-in and claim confirmation, which run in platform
or system context (§5); a plain tenant session has no path that needs these rows.

**Excluded / no-policy tables** (current list is the startup probe's
`unpoliciedByDesign` set in `StartupComposition.ValidateDatabaseAsync`):
the global-identity tables (`Identity_Users`, refresh/email-verification
tokens, outboxes, email outbox, tutorial state/progress, audit logs,
account-deletion requests), `TENANT_Tenants`, and the class (c)
catalog/reference tables `SUB_Plans`, `SUB_PlanVersions`, `SUB_Features`,
`SUB_PlanEntitlements`, `SUB_PaymentInstructions`. Note the identity
schema is no longer wholly excluded: activation tokens, revoked tokens,
external logins and pending external registrations are policied
(system/platform legs).

---

## 4. Role model

Today there is exactly one role: `dastarkhwan` (the compose `POSTGRES_USER`) **owns**
`dastarkhwan_db`, and both the runtime and the migration step connect as it. Table owners
are not bound by RLS unless the table is `FORCE`d — which is why this pass needs both
halves: `FORCE` on every policy table (§3) **and** a runtime role that is not the owner.

| Role | Used by | Properties |
|---|---|---|
| `dastarkhwan` (existing) | Migrations only (`docs/DEPLOYMENT.md` §3 step) and operator DDL | Owner of the twelve schemas and their tables. Never used by the running application after this pass. |
| `dastarkhwan_app` (new) | The web application at runtime | `LOGIN`, no superuser / createdb / createrole, **no `BYPASSRLS`**, owns nothing. `USAGE` on the twelve schemas (`identity`, `tenant`, `access`, `subscription`, `delivery`, `printing`, `store`, `catalog`, `orders`, `payments`, `flags`, `notifications`); `SELECT, INSERT, UPDATE, DELETE` on all tables, **tightened** per audit F-08 (D-079): audit tables are `SELECT, INSERT` only and the twelve migrations-history tables are `SELECT` only at runtime; `SUB_Plans`/`SUB_PlanVersions`/`SUB_Features`/`SUB_PaymentInstructions` lose `DELETE` (no hard-delete workflow — verified; `SUB_PlanEntitlements` and `TENANT_Tenants` keep it because entitlement re-sync and archived-tenant deletion use it). `USAGE, SELECT` on all sequences (defensive — keys are client-generated Guids today). `ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan` so tables created by future owner-run migrations receive the same grants automatically — note the grants attach to the **creating** role, so migrations must run as `dastarkhwan` (audit F-17). |

**Readiness (DBA-1 residue, landed 2026-12-05):** the role definition now exists as
`docs/database/sql/create-app-role.sql` — an idempotent script (role creation inside a `DO`
block, grants and `ALTER DEFAULT PRIVILEGES` re-runnable) that the operator runs
once as the owner at activation, supplying the app password out-of-band via a psql
variable. No password appears in the script or anywhere in the repository. Its
header states it is **not to be run until the owner activates the gate** (§9 step 2).

Consequences to state plainly:

- `FORCE ROW LEVEL SECURITY` binds the owner too. Data-repair scripts run as
  `dastarkhwan` are therefore policy-bound on tenant tables and must set the session
  variables first (§8 gives the snippet). DDL — migrations, `CREATE POLICY`, the §8
  rollback — is never policy-bound.
- **Connection-string split:** the web container's `ConnectionStrings__Default` switches
  to `Username=dastarkhwan_app` (compose gains a `POSTGRES_APP_PASSWORD` secret and
  builds the web connection string from the app role; the database container still
  bootstraps the owner). The one-off migration container in DEPLOYMENT §3 keeps the
  owner string it already uses. No appsettings file changes — connection strings arrive
  by environment, per the existing rule.
- **Local development:** the Development host auto-migrates all twelve
  contexts. Scope declaration is unconditional, so local requests and
  workers set real GUCs and behave as production does whether or not
  `Access:Rls:Enabled` is set; the flag only adds the §9 startup probe
  outside Development. (The earlier "flag off = no rows" combination is
  gone with unconditional registration; do not set the flag true in
  production casually — it arms the activation probe.) Sqlite-based
  tests are unaffected: they use `EnsureCreated` and never run the
  PostgreSQL policy migrations.

---

## 5. Platform & system paths

**Platform requests.** A platform endpoint filter establishes platform
scope only after its permission/membership check passes (check-then-scope,
FA-DB-01), which sets `app.platform_scope` — admitted only on
platform-plane Access rows, SELECT-only. After a specific platform
permission passes, the filter/service additionally enters system scope
for the handler (cross-tenant platform work: subscriptions incl. money
corrections, tenants, orders, access/staff incl. members-manage,
identity users); the membership-only self read does not. Where the token
carries the platform-admin claim,
`RlsMiddleware` confirms it against the database before trusting it
(§2.1); only that confirmation sets `app.is_platform_admin`, the branch
of every policy that platform operations — the operator payment queue,
payment verification and cash recording (D-029), tenant administration —
take when run by a DB-confirmed administrator.

*FA-DB-01 residual, recorded precisely (2026-12-18):* after a specific
platform permission passes its DB check, the handler runs in the FULL
system leg (`app.is_system` admits all 90 policied tables), broader than
the one permission names. Per-permission narrowing would require a new
GUC leg in every policy plus per-handler table allowlists — a migration
program, not done. Enforced instead: the unlocking permission must be
one specific dotted name (empty/wildcard refused at map time,
`RequireAccess.ValidateSpecificPlatformPermission`), DB-checked for the
caller before any scope is entered, scope removed on handler return,
every platform endpoint names its own permission, and the only
permission-free platform surface (membership-confirmed self read) never
enters system scope.

*Accepted trade-off, recorded:* the flag is set by the application, so RLS cannot
distinguish a genuine platform request from a compromised application asserting the
flag. That is inherent to session-variable RLS and is why RLS here is defence-in-depth
behind endpoint authorization and the D-030 service guards — never their replacement.
Platform actions remain audit-logged per module, which is what makes the flag auditable.

**Background and system work.** `RlsContext.EnterSystem()` sets `app.is_system='true'`,
the third branch of every policy. Standing rule for future code (already written in
`RlsOptions`): every hosted service that touches tenant tables enters `EnterSystem()`,
or `Enter(...)` with an explicit tenant for single-tenant jobs. `RlsContext` is
registered **unconditionally** — background services may still take it as
**optional** (`RlsContext? rls = null`, or the contracts-level
`IRlsSystemScope?` where the module boundary allows only a
`CoreKit.Access.Contracts` reference) for partial compositions that never
called `AddAccessRls`, but in the composed host it is always present and
`EnterSystem()` always declares the system GUC, flag or no flag. That
optional-parameter shape is the existing
`AccessCacheInvalidationRetentionService` pattern (its optional-`RlsContext`
constructor parameter, `AccessCacheInvalidationRetentionService.cs:67` in the
pre-refresh baseline), mirrored by every wrap below in Theme K.

**Inventory (refreshed 2026-12-05, DBA-3)** — every `BackgroundService`/`IHostedService`
in production code, grepped across all modules:

| Service | Module | Cross-tenant work on policy tables? | Treatment |
|---|---|---|---|
| `SubscriptionLifecycleWorker` | Subscription | Yes — lifecycle sweep across all tenants (`SUB_Subscriptions`, `SUB_Invoices`, `SUB_TenantAlerts`, `SUB_AuditLogs`) | **Wrapped** — optional `IRlsSystemScope?`, `EnterSystem()` around each pass |
| `TenantOutboxPublisherService` (+ its `TenantOutboxDispatcher`) | Tenant | Yes — claim scan spans tenants (`TENANT_OutboxMessages`); delivery handlers in Integration run inside the dispatcher's async flow, so the publisher's scope flows into them | **Wrapped** — optional `IRlsSystemScope?`, `EnterSystem()` around each `RunOnceAsync` |
| `TenantOutboxRetentionService` | Tenant | Yes — purge spans tenants (`TENANT_OutboxMessages`) | **Wrapped** — optional `IRlsSystemScope?`, `EnterSystem()` in `PurgeAsync` |
| `AccessCacheInvalidationRetentionService` | Access | Yes — purge spans scopes (`CacheInvalidations`) | **Wrapped (pre-existing)** — optional `RlsContext?`, the pattern mirrored by the others |
| `PlatformAdministratorRoleSyncService` | Access | Yes — startup sync of the platform Administrator role (`ACCESS_Roles`, `ACCESS_RolePermissions`, platform scope) | **Wrapped** — optional `RlsContext?`, `EnterSystem()` in `StartAsync` |
| `SeedInitialAdminAsync` (startup path, `StartupComposition`) | Web | Yes, when the opt-in seed runs — `IAccessBootstrap` writes platform-scope Access rows | **Wrapped** — resolves `RlsContext` via `GetService` (null when disabled), `EnterSystem()` around the seed |
| `IdentityOutboxPublisherService` (+ dispatcher) | Identity | No — Identity schema only, class (d) excluded | Not wrapped; revisit only if a by-user RLS decision supersedes D-033's exclusion |
| `IdentityOutboxRetentionService` | Identity | No — Identity schema only (d) | Not wrapped (same reason) |
| `IdentityTokenRetentionService` | Identity | No — Identity schema only (d) | Not wrapped (same reason) |
| `IdentityBackgroundWorkQueue` | Identity | No — runs Identity email work items in fresh scopes; no tenant tables | Not wrapped |
| `IdentityOutboxTransportGuard`, `TenantOutboxTransportGuard` | Identity / Tenant | No DB work — startup transport-presence checks only | Not wrapped |
| `AccessCatalogStartupCheck` | Access | No DB work — resolves the in-memory permission catalog | Not wrapped |
| `GrantStoreStartupCheck`, `AccessBackgroundContextStartupCheck` | Access | No DB work — in-memory grant store / registration-shape checks | Not wrapped |
| `ForwardedHeadersStartupCheck` | Web | No DB work — configuration check | Not wrapped |
| `ValidateDatabaseAsync` (startup path, `StartupComposition`) | Web | Twelve-context migrate/pending gate; outside Development with `Access:Rls:Enabled=true` also the §9 activation probe (90-table inventory, runtime-role check); then feature-flag registry synchronization under system scope | Probe + synchronizer; migrations/DDL are never policy-bound |

No Store, Catalog or Integration hosted service exists today (Catalog verified
service-free by the 2026-12-06 audit). If one is added, the standing
rule above applies and this inventory must be extended in the same change.

*Not the same scope:* `SubscriptionSystemCall` (D-030) bypasses the **service-layer
permission guard**; `EnterSystem` sets the **database session context**. The
Subscription lifecycle worker needs both, for different layers — it has each
separately (the processor takes the former; the worker now enters the latter).

---

## 6. Migration strategy

- **One hand-written migration per module that has policy tables**, named
  `<timestamp>_AddRowLevelSecurityPolicies`, following the repository's raw-SQL
  precedent (`20261204120000_AddPaymentReferenceUniqueIndex` in Subscription,
  `20261203230000_AddSubscriptionTrialAndChangeMarkers` in Tenant):
  - Tenant: policies for `TENANT_Settings`, `TENANT_Members`, `TENANT_AuditEntries`,
    `TENANT_OutboxMessages`.
  - Access: policies for `ACCESS_Roles`, `ACCESS_Assignments`, `ACCESS_AuditEntries`,
    `CacheInvalidations`, `ACCESS_RolePermissions`, `ACCESS_PlatformMembers`.
  - Subscription: policies for `SUB_Subscriptions`, `SUB_Invoices`,
    `SUB_ManualPayments`, `SUB_TenantAlerts`, `SUB_AuditLogs`, `SUB_Overrides`,
    `SUB_InvoiceLines`.
  - Store: policies for `STO_Stores`, `STO_Branches`, `STO_StoreAuditLogs`,
    `STO_BranchHours`, `STO_BranchSpecialHours`, `STO_BranchSections`,
    `STO_BranchTables`, `STO_BranchTableQrs`, `STO_StoreSlugAliases`.
  - Catalog: policies for `CAT_Products`, `CAT_Menus`, `CAT_PublishedMenus`,
    `CAT_ImportSessions`, `CAT_AuditLogs`, `CAT_MenuSections`, `CAT_MenuItems`,
    `CAT_MenuBranches`, `CAT_ProductVariants`, `CAT_ModifierGroups`,
    `CAT_Modifiers` (two-hop), `CAT_BranchItemOverrides` (two-hop),
    `CAT_ImportRows`.
  - Identity: originally **no migration** (§2.3, class (d)); since superseded —
    activation/revoked tokens, external logins and pending external
    registrations carry policies in their creating migrations.
  - **Written 2026-12-06 (D-079)** — the five migrations now exist in the
    modules' migration streams, unapplied: Tenant `20261206130832`, Access
    `20261206130841`, Subscription `20261206130849`, Store `20261206130857`,
    Catalog `20261206130816`, each named `AddRowLevelSecurityPolicies`.
    Writing them was gate-package completion, not activation: no database has
    them applied, and the shipped flag stays `false` (§9 still governs the
    activation act itself).
- Each migration's `Up` runs, per table: `ENABLE` → `FORCE` → `CREATE POLICY`.
  `Down` runs the reverse: `DROP POLICY` → `NO FORCE` → `DISABLE ROW LEVEL
  SECURITY`. Policies are
  not EF-modeled (the same situation as the D-030 query filters and the D-031 index),
  so the model snapshot does not change — the implementation report must record
  `dotnet ef migrations has-pending-model-changes` staying clean for all policy
  contexts.
- **Role creation is not an EF migration.** Roles are cluster-level and migrations are
  per-module/per-database. `docs/database/sql/create-app-role.sql` ships instead (§4): an
  idempotent script the operator runs once as the owner, supplying the app password
  out-of-band. No password appears in the script or anywhere in the repository.
- **Ordering — single gate sequence, rehearsed, not a staged rollout.** PostgreSQL
  RLS has no log-only/observe mode; a `PERMISSIVE` policy still enforces. And because
  the gate is executed before any production data exists, there is no live traffic to
  observe against. The observation step is the staging rehearsal (§8) with
  production-shaped dummy data; go-live then applies the same sequence once. A gradual
  per-module rollout would buy nothing and would leave the schemas in mixed states
  that are harder to reason about.

---

## 7. Verification plan

Policies can only be verified against real PostgreSQL — Sqlite has no RLS engine, and
the existing Sqlite suites (which use `EnsureCreated` and never see these migrations)
remain the application-logic suites, untouched. **Landed (D-082, 2026-12-06):** the
suite lives in its own project, `CoreKit.PostgresSecurity.Tests`, rather
than as a class inside `Dastarkhwan.Integration.Tests` — it needs project references
to all twelve module persistence assemblies plus the Access RLS stack and the
Web composition root, which the Integration suite does not carry. Each test
class creates an isolated scratch database, applies the REAL migrations of all
twelve contexts (`MigrateAsync`, never `EnsureCreated` — the audit's exact
complaint about the pre-existing PG suites), then applies
`docs/database/sql/create-app-role.sql` to it; the tenant scenarios then run AS
`dastarkhwan_app`, driving the session variables the way `RlsSession` does (raw
`set_config` for the policy scenarios, the real interceptor stack for the hygiene
scenarios). Gating: `COREKIT_REQUIRE_POSTGRES=1` with no reachable server fails
loudly at scratch creation; with no connection string configured every scenario
fails explicitly as NOT EXECUTED — there is no silent-pass/soft-skip path.
The eight proofs below are covered, and the suite adds: the 90-table policy
inventory (machine-read from `pg_policies`/`pg_class`, every policied table
probed as the runtime role under tenant A / tenant B / no context / invalid
context in `AllPolicyTablesRlsTests`), the production
`ValidateDatabaseAsync` startup gate over all twelve contexts as the runtime
role with the activation probe armed, and
FORCE flags read back from `pg_policies`/`pg_class`; cross-tenant INSERT/UPDATE-move/
DELETE rejection; child-table parent ownership including Catalog's two two-hop
chains; the public surface exposing only published snapshots; the runtime role's
least-privilege grant pins and no-DDL/no-BYPASSRLS checks; savepoint-rollback
context integrity (audit scenario 19, the F-09 proof); and startup with
`Access:Rls:Enabled=true` under the app role across all twelve contexts. Required proofs:

1. **Cross-tenant read (EF):** under tenant A's context, queries for tenant B's
   subscriptions, invoices and payments return nothing.
2. **Cross-tenant read (EF, filters bypassed):** the same queries with
   `IgnoreQueryFilters()` — D-030's deliberate bypass — still return nothing. This is
   the proof that RLS adds a layer the EF filters cannot provide.
3. **Cross-tenant read/write (raw SQL):** direct Npgsql commands — `SELECT` of B's rows
   returns nothing; `INSERT` stamped with B's tenant id fails with a policy violation;
   `UPDATE` of B's rows affects zero rows.
4. **Fail closed:** a session with no GUCs set sees zero rows in every policy table,
   including the child tables (`SUB_InvoiceLines`, `SUB_Overrides`,
   `ACCESS_RolePermissions`, and the Store grandchildren `STO_BranchHours`,
   `STO_BranchSpecialHours`, `STO_BranchSections`, `STO_BranchTables`,
   `STO_BranchTableQrs`, `STO_StoreSlugAliases`).
5. **Platform branch:** with `app.is_platform_admin='true'`, all tenants are visible
   and platform writes (payment verification shape) succeed.
6. **System branch:** with `app.is_system='true'`, the worker flows complete — the
   subscription lifecycle processes due subscriptions and the Tenant outbox publisher
   claims messages across tenants.
7. **Rollback / pool hygiene (E-8, §2.2):** inside one physical connection — set
   tenant A, run a transaction that rolls back, then serve tenant B on the **same**
   pooled connection: B sees only B's rows, never A's. Then return the connection and
   re-check it out with no context: it sees nothing.
8. **End-to-end as the runtime role:** the composed smoke test passes with the
   application connecting as `dastarkhwan_app` with the §9 probe armed
   (`Access:Rls:Enabled=true`) — scope declaration itself is unconditional.

The suite is a gate criterion (§1): all eight proofs green in CI, where the PostgreSQL
service container is available. The CI step + guard floor (31) is prepared as a
standalone snippet for the owner's web-editor pass (workflow files cannot be pushed
by the agent integration): `~/workspace/Dastarkhwan-PostgresSecurity-CI-Addition-2026-12-06.md`.
Until that step lands and runs green, the suite is authored and compile-verified
only — no executed result is claimed.

---

## 8. Rollout checklist, rollback, risks

### Rollout (go-live sequence)

The executable form of this sequence is the Activation Checklist in §9; this section
keeps the operational notes around it.

1. Take a backup of the target database (`docs/DEPLOYMENT.md` §5).
2. Rehearse steps 3–7 on the staging stack with production-shaped dummy data; the §7
   suite must be green there first.
3. Apply all twelve modules' migrations incl. policy migrations (DEPLOYMENT §3, owner).
4. Run `docs/sql/create-app-role.sql` as the owner; store the app password in the
   secrets manager.
5. Update the production `.env`: web connection string → `dastarkhwan_app`,
   `Access__Rls__Enabled=true`.
6. Restart the web container; `/health/ready` green.
7. Run the §7 suite against the staging twin of the final configuration, and the
   DEPLOYMENT §4 spot check against production itself (runtime role, no GUCs → zero
   rows; tenant GUC → that tenant's rows only).
8. Check the D-033 box in DEPLOYMENT §4 and record the run in `current-state.md`.

### Rollback

Policies only filter visibility — rollback never touches data. Fastest path, run as the
owner (DDL is not policy-bound, so this works even under `FORCE`):

```sql
-- per policy table, e.g.:
ALTER TABLE subscription."SUB_Subscriptions" DISABLE ROW LEVEL SECURITY;
```

…repeated for every policy-bearing table (the current 90-table inventory,
not only §2.3's historical subset). Setting `Access:Rls:Enabled=false`
alone is **not** a rollback — it only disarms the startup probe while
policies keep binding the runtime role. If the role split is implicated,
point the web connection string back at the owner as well. The migrations'
`Down` methods are the tidy version of the same move for a planned reversal. Investigate
offline; re-attempting the gate requires the §7 suite green again.

### Risks and operational notes

- **Invisible-data failure mode.** A code path that reaches a policy table without its
  GUCs set does not error — it sees an empty table, which looks like data loss.
  Mitigations: the staging rehearsal, the §7 suite, and the fact that fail-closed
  surfaces immediately and uniformly rather than as intermittent corruption.
- **Debugging and operator SQL.** A `psql` session (either role) sees nothing in
  policy tables until the variables are set for that session:
  `SET app.is_system = 'true';` for a deliberate owner repair session, or
  `SET app.current_tenant_id = '<tenant-guid>';` to inspect one tenant. Treat the
  system setting as a break-glass action and audit-log its use.
- **Reporting and BI tools.** Anything connecting as `dastarkhwan_app` without setting
  GUCs sees empty tables. At go-live, give reporting a deliberate story — set the GUCs
  per session, or create a separate read role with `BYPASSRLS` granted consciously and
  audit-logged. Do not hand out the owner role as the convenient option; ending that
  habit is part of what the gate is for.
- **Connection pooling.** Session-level GUCs assume session-mode pooling; Npgsql's
  pool is per physical connection and `RlsSession` resets state on close. A
  transaction-mode pooler (e.g. PgBouncer in transaction mode) would break session
  GUCs — it is not in the current stack, and the §2.2 transaction-local behaviour
  (landed in readiness) removes that prerequisite for commands inside transactions.

---

## 9. Activation checklist (owner-gated — execute in order, only on the owner's go)

Readiness (this document, the role script, the E-8 plumbing, the worker wraps, the
visible-but-off config) is done. Everything below is **activation-day work** and must
not be started without the owner's explicit go-ahead:

1. **Owner go-ahead recorded** — a new decision entry in `decisions.md` authorizing
   activation of the D-033 gate (this checklist is not itself authorization).
2. **Create the app role** — as the owner `dastarkhwan`, run
   `docs/database/sql/create-app-role.sql` once, supplying the app password out-of-band
   (`psql -v app_password=...`); store that password in the secrets manager only.
   Verify: `\du dastarkhwan_app` shows `LOGIN`, no superuser/createdb/createrole,
   no `BYPASSRLS`. Then verify the grants landed on **all twelve** schemas —
   including the `FOR ROLE dastarkhwan` default-privilege caveat (audit F-17:
   grants attach to the creating role, so migrations must have run as
   `dastarkhwan`):
   ```sql
   SELECT n.nspname AS schema,
          has_schema_privilege('dastarkhwan_app', n.oid, 'USAGE') AS usage,
          (SELECT count(*) FROM pg_tables t WHERE t.schemaname = n.nspname
             AND has_table_privilege('dastarkhwan_app', quote_ident(t.schemaname) || '.' || quote_ident(t.tablename), 'SELECT')) AS selectable_tables,
          (SELECT count(*) FROM pg_tables t WHERE t.schemaname = n.nspname) AS total_tables
   FROM pg_namespace n
   WHERE n.nspname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications');
   -- every row: usage = true and selectable_tables = total_tables.
   ```
3. **Policy migrations — DONE and since extended to twelve modules
   (90 policied tables).** Historically the five
   `<timestamp>_AddRowLevelSecurityPolicies` migrations per §6 (Tenant, Access,
   Subscription, Store, Catalog; none for Identity) are written and sit
   unapplied in the migration streams, using the §3 templates for exactly the
   39 policy-bearing tables of §2.3: class (a) → template (a)/(b), class (b) →
   template (c) (two-hop chains composed for `CAT_Modifiers` and
   `CAT_BranchItemOverrides`), `ACCESS_PlatformMembers` → template (d);
   class (c) catalog/reference and class (d) tables get no policy.
   `dotnet ef migrations has-pending-model-changes` was recorded clean for
   every context at writing time. Nothing in this step remains except
   **applying** them, which happens in steps 4 and 6 below.
4. **Rehearse on staging** — backup (§8), apply all twelve modules' migrations as the owner on
   the staging stack loaded with production-shaped dummy data, point the staging web
   app at `dastarkhwan_app`, set `Access:Rls:Enabled=true` (and
   `appsettings.Development.json` per §4 for local parity — already set, D-079).
5. **Verify (§7 suite green)** — the `CoreKit.PostgresSecurity.Tests` suite (D-082)
   passes in CI against PostgreSQL: all eight proofs, including proof 7
   (rollback/pool hygiene, the E-8 proof) and proof 4 covering every child table,
   plus the savepoint-integrity and least-privilege scenarios; plus the DEPLOYMENT
   §4 spot check (runtime role, no GUCs → zero rows; tenant GUC → that tenant's rows
   only; system GUC → worker flows complete).
6. **Apply to production** — backup; apply all twelve modules' migrations (owner); confirm the
   app role from step 2; update the production `.env` (web connection string →
   `Username=dastarkhwan_app`, `Access__Rls__Enabled=true`); restart the web
   container; `/health/ready` green.
7. **Close the gate** — check the D-033 box in `docs/DEPLOYMENT.md` §4, record the
   run (date, migration names, §7 evidence) in `current-state.md` and in a closing
   decision entry. If any step fails, use the §8 rollback and stop — do not ship
   around a red proof.
