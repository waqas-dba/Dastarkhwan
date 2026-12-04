# Dastarkhwan — RLS Implementation Plan (Go-Live Gate D-033)

**Status:** Plan (pre-implementation). Nothing in this document is implemented yet.
**Gate:** `decisions.md` D-033 — no production deployment carrying real tenant data until
this plan is executed and its verification suite (§7) is green.
**Baseline:** master `aee902a` (2026-12-04).
**Scope:** the four module schemas (`identity`, `tenant`, `access`, `subscription`) in the
single PostgreSQL database `dastarkhwan_db`, the runtime/migration role split, and every
background path that touches tenant tables.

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
`app.current_user_id`, `app.current_tenant_id`, `app.is_platform_admin`, `app.is_system`.

The gate (D-033) is passed when **all** of the following are observed, not assumed:

- [ ] Every table listed as policy-bearing in §2.3 has RLS `ENABLE`d and `FORCE`d, with
      the §3 policies applied through migrations.
- [ ] The web application connects as the non-owner runtime role `dastarkhwan_app`
      (no `BYPASSRLS`, owns nothing); migrations still run as the owner (§4).
- [ ] `Access:Rls:Enabled` is `true` in the production configuration, and every
      background path in the §5 audit list runs inside an RLS system scope.
- [ ] The E-8 session-variable question is resolved as specified in §2.2.
- [ ] The PostgreSQL verification suite (§7) is green in CI, including the composed
      smoke test running as the runtime role.
- [ ] `docs/DEPLOYMENT.md` reflects the role split (§1/§3 there) and the D-033 gate box
      in its §4 is checked with the run recorded in `current-state.md`.

---

## 2. Current state

### 2.1 Plumbing inventory — what already exists

All of this is in `CoreKit.Access/Rls/` today and needs no redesign:

| Piece | Behaviour at baseline |
|---|---|
| `RlsSession` | One `SELECT set_config(...)` statement syncs all four GUCs onto a physical Npgsql connection. Values: user/tenant as `"D"`-format Guids or empty string; admin/system as `'true'`/`'false'`. Per-connection applied-state is tracked in a `ConditionalWeakTable`, so a scope change on an already-open connection is re-applied before the next command. `Reset` clears the GUCs before the connection returns to the pool (matters behind PgBouncer). |
| `RlsContext` | `AsyncLocal<RlsState>` (`UserId`, `TenantId`, `IsPlatformAdmin`, `IsSystem`). During a request, `Current` folds in the live `HttpContext.Items` values (`AccessScopeContextItemKeys.TenantId`, `...PlatformScope`), so a tenant resolved by an endpoint filter after the middleware ran is still seen. Scopes: `EnterRequest`, `Enter`, `EnterSystem`. |
| `RlsMiddleware` | Runs via `UseRls()` after `UseAuthentication` and `UseTenant`. Enters the request scope with the authenticated user id. If the token carries the platform-admin claim, the claim is **confirmed against the database** (`IPermissionChecker.HasPlatformPermissionAsync`) inside `EnterSystem()` — the lookup runs as system so the policies it is about to enable cannot block it. |
| `RlsConnectionInterceptor` | On open: invalidate + sync. On close: reset GUCs. |
| `RlsTransactionInterceptor` | On rollback or transaction failure: invalidate the connection's applied state, forcing a re-sync before the next command. |
| `RlsCommandInterceptor` | Before every reader/non-query/scalar command: re-sync if `RlsContext.Current` changed since the connection was opened. |
| Registration | `AddAccessRls` registers the `RlsContext` singleton and the interceptors **only when `Access:Rls:Enabled` is true** (default `false`; the section is absent from the shipped appsettings). `Dastarkhwan.Web/Composition/ServiceComposition.cs` already attaches the interceptors to all four DbContexts (`.On<IdentityDbContext>().On<TenantDbContext>().On<AccessDbContext>().On<SubscriptionDbContext>()`). |

What does **not** exist: any `CREATE POLICY`, `ENABLE ROW LEVEL SECURITY`, or
`FORCE ROW LEVEL SECURITY` anywhere in the repository, and any second database role.
`Access:Rls:Enabled` must stay `false` until the policy migrations exist — with the flag
on and no policies, nothing is enforced; with policies present and the flag off, no GUCs
are set and the fail-closed policies return no rows (§3). The two halves land together
or not at all.

One interaction to be aware of: `RlsContext.Current` also derives `IsPlatformAdmin`
from the `PlatformScope` request item set for platform-host requests, so platform routes
get the admin branch even when the token carries no platform-admin claim. (Whether
`PlatformAdminClaimsContributor` should be registered is a separate open owner decision
recorded in D-032; this plan does not depend on it.)

### 2.2 The E-8 question — session-level `set_config`, and its required resolution

`RlsSession` sets every GUC with `set_config(name, value, false)` — **session-level**.
Two consequences are already handled in code: PostgreSQL treats `SET`/`set_config` as
transactional, so a rollback reverts values set inside the rolled-back transaction (the
transaction interceptor invalidates applied state in response), and the connection
interceptor resets values before pooling. The residual question (review item E-8) is the
window between a rollback and the next re-sync on the same physical connection: a command
issued in that window would run under the pre-rollback values.

**Required resolution in this pass — do not leave it open:**

1. When `RlsSession` syncs **while a transaction is attached** (the command-interceptor
   paths already pass `command.Transaction` through), use transaction-local
   `set_config(name, value, true)`: the values then live and die with the transaction,
   and a rollback removes them by construction. When syncing a bare connection at open
   (no transaction), keep session-level `false`.
2. Keep the transaction interceptor's invalidation and the command interceptor's
   pre-command re-sync as belt-and-braces for the session-level values.
3. Prove the result with the pooled-connection rollback test in §7 — it is a gate
   criterion, not a nice-to-have. If that test cannot be made deterministic, stop and
   record why in the implementation report rather than shipping around it.

### 2.3 Table inventory — what carries tenant data

Derived from each module's DbContext model at baseline. "Policy (a)/(b)/(c)/(d)" refers
to the templates in §3.

**Schema `identity`** — no tenant column exists; a user is a global identity that can
belong to many tenants. All four tables are **excluded** from this pass:
`Identity_Users`, `Identity_RefreshTokens`, `Identity_EmailVerificationTokens`,
`Identity_OutboxMessages`. Row protection there is by user id at the service layer.
A by-user RLS design is explicitly out of scope: refresh tokens are looked up *before*
authentication, when no user GUC exists yet, so user policies do not fit the request
lifecycle without a redesign. Revisit only as a separate decision.

**Schema `tenant`** — the tenant registry itself (`TenantDbContext` is a platform-level
store by design; its services enforce the boundary):

| Table | Tenant key | Treatment |
|---|---|---|
| `TENANT_Tenants` | its `Id` **is** the tenant id | **Excluded.** Tenant resolution must read this table before any tenant context exists; membership validation in the services is the control. |
| `TENANT_Settings` | `TenantId` | Policy (a) |
| `TENANT_Members` | `TenantId` | Policy (a) |
| `TENANT_AuditEntries` | `TenantId` | Policy (a) |
| `TENANT_OutboxMessages` | `TenantId` | Policy (a) — the publisher is a background worker and reaches rows through the system branch (§5) |

**Schema `access`** — no plain tenant column; authorization is **scope-based**:
`ScopeType` is `'tenant'` or `'platform'` (`AccessScope` in Access.Contracts), and
`ScopeId` is the tenant id or the fixed platform id
`00000000-0000-0000-0000-000000000001`:

| Table | Scope key | Treatment |
|---|---|---|
| `ACCESS_Roles` | `ScopeType` + `ScopeId` | Policy (b) |
| `ACCESS_Assignments` | `ScopeType` + `ScopeId` | Policy (b) |
| `ACCESS_AuditEntries` | `ScopeType` + `ScopeId` | Policy (b) |
| `CacheInvalidations` | `ScopeType` + `ScopeId` | Policy (b) |
| `ACCESS_RolePermissions` | none — `RoleId` FK to `ACCESS_Roles` | Policy (c): `EXISTS` over the parent role's scope |
| `ACCESS_PlatformMembers` | `PlatformId` | Policy (d): platform/system branches only |

**Schema `subscription`**:

| Table | Tenant key | Treatment |
|---|---|---|
| `SUB_Plans`, `SUB_PlanVersions`, `SUB_Features`, `SUB_PlanEntitlements` | none | **Excluded** — the global plan catalog; the public listing is anonymous by design (D-030) |
| `SUB_Subscriptions` | `TenantId` | Policy (a) |
| `SUB_Invoices` | `TenantId` | Policy (a) |
| `SUB_ManualPayments` | `TenantId` | Policy (a) |
| `SUB_AuditLogs` | `TenantId` (**nullable** — platform actions record tenant-less rows) | Policy (a); see the NULL note in §3 |
| `SUB_Overrides` | none — `SubscriptionId` FK | Policy (c): `EXISTS` over the parent subscription |
| `SUB_InvoiceLines` | none — `InvoiceId` FK | Policy (c): `EXISTS` over the parent invoice |

Child tables need their own policies: PostgreSQL RLS is per-table and does **not**
follow foreign keys. Without policy (c), `SUB_InvoiceLines` and `SUB_Overrides` are an
unguarded side door for any direct SQL that skips the parent.

---

## 3. Policy pattern

One predicate shape everywhere. `current_setting(name, true)` (missing-ok) returns an
empty string when the variable was never set, `nullif(..., '')` turns that into `NULL`,
and every comparison against `NULL` is not-true — so **a session with no context set sees
and writes nothing**. That fail-closed property is the point; do not "fix" empty results
by loosening a predicate.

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
or move a row stamped with another tenant's id. This is the database counterpart of the
EF-side write enforcement in `TenantAwareDbContext` and D-030.

**NULL note (`SUB_AuditLogs`):** tenant-less audit rows (`TenantId IS NULL`) match only
the system/platform branches — the tenant branch compares by equality and `NULL` never
equals. That is the intended visibility: platform-action records are platform data.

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
uses the same shape over `ACCESS_Roles` with the scope predicate from (b). The §7 suite
must cover the child tables explicitly — they are the easiest place for this pattern to
silently under- or over-match.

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

**Excluded tables** (no policy, by design — see §2.3): all of schema `identity`,
`TENANT_Tenants`, and the subscription catalog tables `SUB_Plans`, `SUB_PlanVersions`,
`SUB_Features`, `SUB_PlanEntitlements`.

---

## 4. Role model

Today there is exactly one role: `dastarkhwan` (the compose `POSTGRES_USER`) **owns**
`dastarkhwan_db`, and both the runtime and the migration step connect as it. Table owners
are not bound by RLS unless the table is `FORCE`d — which is why this pass needs both
halves: `FORCE` on every policy table (§3) **and** a runtime role that is not the owner.

| Role | Used by | Properties |
|---|---|---|
| `dastarkhwan` (existing) | Migrations only (`docs/DEPLOYMENT.md` §3 step) and operator DDL | Owner of the four schemas and their tables. Never used by the running application after this pass. |
| `dastarkhwan_app` (new) | The web application at runtime | `LOGIN`, no superuser / createdb / createrole, **no `BYPASSRLS`**, owns nothing. `USAGE` on the four schemas; `SELECT, INSERT, UPDATE, DELETE` on all tables; `USAGE, SELECT` on all sequences (defensive — keys are client-generated Guids today). `ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan` so tables created by future owner-run migrations receive the same grants automatically. |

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
- **Local development:** the Development host auto-migrates and normally connects as the
  local owner. Once the policy migrations exist, a policy-bearing database combined with
  `Access:Rls:Enabled=false` returns no tenant rows (fail-closed) — that combination is
  unsupported. The pass therefore also sets `Access:Rls:Enabled=true` in
  `appsettings.Development.json`, so local requests and workers set real GUCs and behave
  exactly as production does. Sqlite-based tests are unaffected: they use
  `EnsureCreated` and never run the PostgreSQL policy migrations.

---

## 5. Platform & system paths

**Platform requests.** Platform-host routing marks the request as platform scope, and
`RlsContext.Current` folds that into `IsPlatformAdmin`; where the token carries the
platform-admin claim, `RlsMiddleware` additionally confirms it against the database
before trusting it (§2.1). Platform operations — the operator payment queue, payment
verification and cash recording (D-029), tenant administration — then take the
`app.is_platform_admin` branch of every policy.

*Accepted trade-off, recorded:* the flag is set by the application, so RLS cannot
distinguish a genuine platform request from a compromised application asserting the
flag. That is inherent to session-variable RLS and is why RLS here is defence-in-depth
behind endpoint authorization and the D-030 service guards — never their replacement.
Platform actions remain audit-logged per module, which is what makes the flag auditable.

**Background and system work.** `RlsContext.EnterSystem()` sets `app.is_system='true'`,
the third branch of every policy. The pass must audit and wrap each of these paths
(verify in code during implementation; do not assume this list is exhaustive — grep for
hosted services and outbox dispatchers):

- `SubscriptionLifecycleWorker` — lifecycle processing across all tenants.
- Identity outbox dispatcher and Tenant outbox publisher — claim scans span tenants.
- Integration event handlers that run outside a request (tenant provisioning and role
  reconciliation into Access).
- Startup bootstrap and the opt-in seed (`AccessBootstrap`, `StartupComposition`).
- `AccessCacheInvalidationRetentionService` — **already wrapped**; copy its
  optional-`RlsContext` injection pattern where a service must also run in
  RLS-disabled compositions.

Standing rule for future code (already written in `RlsOptions`): every hosted service
that touches tenant tables enters `EnterSystem()`, or `Enter(...)` with an explicit
tenant for single-tenant jobs. Note that `RlsContext` is only registered when RLS is
enabled — background services must take it as optional and the audit above must confirm
each path actually receives it in the production composition.

*Not the same scope:* `SubscriptionSystemCall` (D-030) bypasses the **service-layer
permission guard**; `EnterSystem` sets the **database session context**. The
Subscription lifecycle worker needs both, for different layers — the pass audits it
for each separately.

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
    `SUB_ManualPayments`, `SUB_AuditLogs`, `SUB_Overrides`, `SUB_InvoiceLines`.
  - Identity: **no migration** — no tenant tables (§2.3).
- Each migration's `Up` runs, per table: `ENABLE` → `FORCE` → `CREATE POLICY`.
  `Down` runs the reverse: `DROP POLICY` → `DISABLE ROW LEVEL SECURITY`. Policies are
  not EF-modeled (the same situation as the D-030 query filters and the D-031 index),
  so the model snapshot does not change — the implementation report must record
  `dotnet ef migrations has-pending-model-changes` staying clean for all three
  contexts.
- **Role creation is not an EF migration.** Roles are cluster-level and migrations are
  per-module/per-database. Ship `docs/sql/create-app-role.sql` instead: an idempotent
  script (role creation inside a `DO` block, grants and `ALTER DEFAULT PRIVILEGES`
  re-runnable) that the operator runs once as the owner, supplying the app password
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
remain the application-logic suites, untouched. Add a PostgreSQL-only test class in
`Dastarkhwan.Integration.Tests`, gated on a live database the same way the existing
`COREKIT_REQUIRE_POSTGRES` tests are, connecting as `dastarkhwan_app` and driving the
session variables the way `RlsSession` does. Required proofs:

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
   `ACCESS_RolePermissions`).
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
   application connecting as `dastarkhwan_app` and `Access:Rls:Enabled=true`.

The suite is a gate criterion (§1): all eight proofs green in CI, where the PostgreSQL
service container is available.

---

## 8. Rollout checklist, rollback, risks

### Rollout (go-live sequence)

1. Take a backup of the target database (`docs/DEPLOYMENT.md` §5).
2. Rehearse steps 3–7 on the staging stack with production-shaped dummy data; the §7
   suite must be green there first.
3. Apply the three policy migrations (DEPLOYMENT §3 procedure, owner connection).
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

…repeated for every table in §2.3, then set `Access:Rls:Enabled=false` and, if the role
split is implicated, point the web connection string back at the owner. The migrations'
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
  GUCs — it is not in the current stack, and introducing one makes the §2.2
  transaction-local behaviour a prerequisite, not an option.
