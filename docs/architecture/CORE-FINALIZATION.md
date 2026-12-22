# Dastarkhwan — Core Finalization Design

**Status:** Design (pre-implementation). No code in this document is implemented yet.
**Baseline:** branch `fix/core-hardening-roles-2026-12-02`, HEAD `5d705cf`
("feat: tenant-member sync, owner-role reconciliation, and TOTP hardening").
**Source of findings:** `Dastarkhwan-Deep-Review-2026-12-02.md` (Deep Review #2).
Finding IDs below (S1–S7, R1–R8, P1–P8, B1–B8) refer to that review.
**Scope:** CoreKit foundation only (Identity, Tenant, Access/RBAC, Integration, Web host, CI).
No product modules (Store, Menu, Orders, Kitchen, Billing) are built by this work; §1.6 only
registers the permissions and role templates those modules will later enforce.

**Ground rules for every change in this design**

- Minimal, idiomatic changes that reuse existing infrastructure (advisory locks, the atomic
  `ExecuteUpdate` pattern, the existing options classes, the existing publisher loops) rather
  than new subsystems.
- Every behaviour change ships with a test in the test project that already covers the area
  (see the per-item "Tests" notes). Where a test project cannot express the change (CI YAML),
  the verification is stated explicitly instead.
- No secret value is ever written to code, config, tests, or this document. Secrets are
  referenced by file name, config key, and credential type only, with placeholder or
  environment-variable references in examples.
- Nothing in this design rotates a live secret, rewrites git history, or enables RLS.
  Those are owner actions; see §5.

---

## 1. Role customization model

### 1.1 Scope model — what exists today, stated plainly

Access has exactly two scope types today: `platform` (fixed id) and `tenant:{tenantId}`
(`AccessScope`). Roles, assignments, and the permission catalog are all per-scope rows.

**Roles are per-tenant scope today, and a tenant is the business/store.** A tenant Owner
tailoring roles is therefore tailoring roles *for their one business/store*. There is no
store/branch sub-scope inside a tenant, no branch-level role, and no per-branch assignment.
**A true per-store scope (one business, several stores/branches, different staff per store)
is a future Store-module step**: it will need either a third scope type or a store dimension
on assignments, plus membership-per-store. Nothing in this design pre-builds that; the new
permissions in §1.6 are tenant-scoped and will be re-scoped or supplemented when the Store
module lands. This limitation must be visible in product copy: "roles apply to your whole
business", not "roles apply to this store".

### 1.2 Who can do what after this change

| Actor | Scope | Capability |
|---|---|---|
| Platform **Administrator** (platform owner) | `platform` | Manages platform roles and the platform scope; is the only actor for platform members, tenant lifecycle, and identity administration. Protected role (see §1.3). Unchanged in power; this design only re-affirms its protection and adds the new templates' platform side effects = none (new permissions are TenantOnly). |
| Tenant **Owner** | own `tenant:{id}` | Gains `access.roles.manage` and `access.audit.read` in the Owner template (§1.5). With those, the Owner can create, edit, re-permission, and delete **custom roles in their own tenant scope** and assign them, using the already-existing `AccessRoleService` / `AccessAssignmentService` endpoints — no new endpoints are needed. Can also read the Access audit log for their scope. |
| Tenant **Manager** | own tenant | Keeps `access.roles.manage` / assignments permissions it already has from the Web-host template, gains read access to tenant members/settings (§1.5). A Manager can therefore also tailor roles, but is bounded by the last-owner guard (§1.4) and the fresh-authority escalation check that already exists (an actor can only grant permissions they freshly hold). |
| Tenant **Cashier / Waiter / Kitchen** | own tenant | Operational permissions only (§1.6). No `access.*` permissions. |

Why no new endpoints: `CoreKit.Access/Endpoints/AccessEndpointExtensions.MapAccess` already
exposes `GET/POST /access/roles`, `PUT /access/roles/{id}`, `PUT /access/roles/{id}/permissions`,
`DELETE /access/roles/{id}`, `GET/PUT /access/users/{userId}/roles`, `GET /access/permissions`,
and `GET /access/audit`. Every one of them is gated inside the service layer by
`AccessGuard.RequireAsync(...)` on `access.roles.read` / `access.roles.manage` /
`access.assignments.*` / `access.audit.read`. The only reason a tenant Owner cannot use them
today is that the Owner template does not grant `access.roles.manage` or `access.audit.read`
(review §2, "Owner cannot tailor roles"). Granting the permissions *is* the feature.

Existing safety properties that make this safe to grant, and which must not be weakened:

- **Fresh-authority escalation check.** `AccessRoleService.CreateAsync` (and the update paths)
  require `AccessGuard.Holds(access, permissions)` — the actor must freshly hold every
  permission being put into a role. An Owner cannot mint a role containing a permission they
  do not themselves hold.
- **Catalog scope check.** `AccessValidation.ValidatePermissions` + `AccessCatalog.IsAllowedInScope`
  reject PlatformOnly permissions in tenant roles (also enforced by a DB check). An Owner
  cannot create a tenant role containing e.g. `platform.members.manage` or any
  `identity.*` permission.
- **Per-scope isolation.** All role reads/writes are keyed by the caller's resolved scope;
  an Owner in tenant A cannot see or edit tenant B's roles. `CrossTenantAuthorizationTests`
  already cover this shape.
- **Role-count and assignment caps** (`AccessOptions.MaxRolesPerScope`,
  `MaxRolesPerUser`) already bound custom-role sprawl.

What the Owner still cannot do: edit the protected Owner role itself (§1.3), remove the
last owner (§1.4), grant PlatformOnly permissions, or touch any other tenant's or the
platform's roles.

### 1.3 Protected roles: platform Administrator **and** tenant Owner (fixes R7)

Today `AccessRoleService.IsProtectedRole` is scope-inverted (review R7):

```csharp
private static bool IsProtectedRole(AccessScope scope, AccessRole role)
    => scope.Type != AccessScope.TenantType
        && string.Equals(role.NormalizedName, ProtectedPlatformRoleNormalizedName, StringComparison.Ordinal);
```

It protects `Administrator` only in non-tenant scopes. The tenant `Owner` role can be
renamed, re-permissioned, or deleted by anyone who obtains `access.roles.manage` in that
tenant — which §1.2 is about to grant deliberately. Protection must therefore land **in the
same change** as the Owner grant, not after it.

Design:

- Add a second normalized-name constant for `Owner`, next to the existing
  `ProtectedPlatformRoleNormalizedName` in `AccessRoleService`.
- `IsProtectedRole(scope, role)` returns true when **either**:
  - scope is non-tenant (platform) and the role is `Administrator`, **or**
  - scope is tenant and the role is `Owner`.
- The existing call sites already enforce the consequences and need no new branches:
  rename/update returns Conflict, permission replacement returns Conflict, delete returns
  Conflict ("The built-in … role cannot be …"). Update the message wording to name the
  actual role instead of hard-coding "Administrator" where the message is role-specific.
- Protection is by normalized name + scope type, matching the existing mechanism — no new
  `IsProtected` column, no migration. (A template role that a tenant legitimately renamed
  in the past is an edge case: after this change, any tenant role *named* Owner is protected.
  That is the intended semantics — "Owner" is a system role name in tenant scope, in the
  same way "Administrator" already is in platform scope.)
- Custom roles (any other name) remain fully editable/deletable by the Owner, subject to
  the existing "role still held by N people" delete guard.
- The platform `Administrator` role's existing sync (`AccessBootstrap` +
  `PlatformAdministratorRoleSyncService`) is untouched.

Tests (`CoreKit.Access.Tests`): tenant Owner role cannot be renamed, re-permissioned, or
deleted; platform Administrator still cannot; a custom tenant role with another name still
can be edited and deleted; an Owner-named role in a *platform* scope is not treated as the
tenant system role (and vice versa).

### 1.4 Last-owner guard on the Access side (fixes R1)

Today sole-administrator protection exists only for the platform scope:
`AccessAssignmentService.SetRolesAsync` checks, inside the per-user advisory lock,
`scope.Type == PlatformType && !keepsAdministratorRole && IsSoleAdministratorAsync(...)`
and returns Conflict. The tenant path has no equivalent, so anyone with
`access.assignments.manage` (Owner *and* Manager) can strip the `Owner` role from the last
owner via `PUT /access/users/{id}/roles`, leaving a tenant whose `TenantMember.IsOwner`
says "owner" but whose effective access is nothing (review R1 + R2).

Design — mirror the platform invariant, in the same place, with the same mechanics:

- Add `AccessPlatformInvariants.IsSoleTenantOwnerAsync(assignments, scope, userId)` beside
  the existing `IsSoleAdministratorAsync`: true when the user holds the tenant scope's
  `Owner` role and no *other* user in that scope holds it. (Naming note: the helper class is
  platform-named for historical reasons; if implementers prefer, the tenant helper can live
  in the same file as a sibling static class — but no new service, no new abstraction.)
- In `AccessAssignmentService.SetRolesAsync`, inside the existing
  `SaveWithAdvisoryLockAsync(AssignmentLockKey(scope, userId), …)` block (the check must be
  inside the lock, exactly like the platform check, so two concurrent strippings cannot both
  pass): if scope is tenant, the new role set does **not** contain the tenant `Owner` role,
  the user currently holds it, and `IsSoleTenantOwnerAsync` is true → Conflict:
  "The last owner cannot lose the Owner role." No partial write.
- Also guard the system path: `AccessMaintenance.SetSystemRoleAsync(scope, userId, "Owner",
  shouldHaveRole: false)` must refuse to remove the Owner role from the sole remaining
  Owner holder **when the removal is not corroborated by Tenant membership** — see §1.7 for
  how reconciliation distinguishes "demoted in Tenant" from "stale event". The interactive
  path above is the primary guard; the maintenance path guard is defence-in-depth for direct
  handler bugs, and it must log at Warning when it refuses so drift is visible.
- Explicitly out of scope for the guard: deleting a tenant, removing a *member* from the
  tenant (Tenant-side last-owner rules already exist there and membership removal removes
  access via `RemoveUserAsync`, which is a different, already-governed path), and the
  platform Administrator invariant (unchanged).

Tests (`CoreKit.Access.Tests` + `Dastarkhwan.Integration.Tests`): stripping Owner from the
sole owner via `SetRolesAsync` → Conflict and assignment unchanged; stripping Owner when a
second owner exists → succeeds; stripping a non-Owner role from the sole owner → succeeds;
concurrent double-strip still leaves one owner (advisory-lock test where the harness allows).

### 1.5 Template changes for existing roles (fixes R6 interaction + Manager gap)

Templates are registered in **two** places today and the catalog builder silently unions
same name+scope templates (`AccessCatalogBuilder.AddRoleTemplate` merges permissions).
That union behaviour is why Owner currently has 14 permissions from two partial definitions.
This design keeps both registration sites (removing the split is a refactor, not a fix) and
is explicit about which site gains what:

**Owner** — gains, in the Web-host registration (`Dastarkhwan.Web/Program.cs`,
`AddAccessPermissions` callback), alongside its existing
`RolesRead, AssignmentsRead, AssignmentsManage`:

- `AccessPermissionNames.RolesManage` (`access.roles.manage`)
- `AccessPermissionNames.AuditRead` (`access.audit.read`)

The Integration registration (`IntegrationServiceCollectionExtensions`) keeps contributing
the `tenants.*` set. Union result: Owner = previous 14 + these 2 = 16 permissions.
Owner deliberately does **not** gain any PlatformOnly permission.

**Manager** — gains, in the Web-host `Manager` template:

- `tenants.members.read` (`TenantPermissionNames.MembersRead`)
- `tenants.settings.read` (`TenantPermissionNames.SettingsRead`)

Both are `Both`-scope, non-platform-only permissions, already in the catalog via the
Integration registration, so the Web-host template can reference them by their literal names
(the Web host already references cross-module permission strings such as `sales.create`
directly; follow that pattern, or reference the constants if the reference direction allows —
implementer to match existing practice in `Program.cs`, which uses literals for sales/products
and `AccessPermissionNames` constants for Access). This fixes the review's "Manager cannot
view members or settings" gap. Manager gains no `tenants.*.update/manage` permission:
day-to-day *visibility*, not tenant administration.

**Template-customization persistence (R6) — decision.** `ProvisionScopeAsync` currently
re-adds any missing template permission to existing template roles on every
startup/activation when `AccessOptions.AddMissingTemplateRolesToExistingScopes` is `true`
(the default). That silently resurrects permissions a tenant deliberately removed, which is
incompatible with §1.2's promise that Owners can tailor roles. Decision for this
finalization:

- Template roles are **provision-once**: provisioning creates a role from its template only
  when the role does not exist in the scope. For an existing role, provisioning adds
  **nothing** — no missing-permission backfill.
- Concretely: `AccessMaintenance.ProvisionScopeAsync` drops its "missing permissions"
  backfill branch for existing roles; `ProvisionMissingScopesAsync` keeps using it only to
  create wholly missing roles/scopes. `AddMissingTemplateRolesToExistingScopes` is kept as
  an option but its meaning narrows to "create missing template *roles* in existing scopes"
  (which `ProvisionMissingScopesAsync` already does) — or, if the implementer prefers the
  smaller diff, the option is removed and role-creation-on-missing becomes unconditional.
  Either way the *permission-resurrection* behaviour ends. The chosen variant must be
  recorded in `decisions.md` by the implementer.
- Consequence, stated honestly: existing tenants will **not** automatically receive the new
  Owner/Manager permissions from §1.5/§1.6 on upgrade, because backfill is off. §1.8 covers
  the one-time grant mechanism for the new Owner permissions. New tenants get the full new
  templates at creation.
- Custom roles are never touched by provisioning (already true; keep it true).

Tests (`CoreKit.Access.Tests`): provisioning an existing scope whose Manager role had
`sales.refund` removed leaves it removed; provisioning a fresh scope creates all templates
with the new permission sets; provisioning is idempotent across two runs.

### 1.6 New permissions and new templates: Waiter, Kitchen, Cashier/Manager additions

New permissions are **catalog-registered, `TenantOnly`**, declared in the same Web-host
`AddAccessPermissions` callback in `Program.cs` where `sales.*` and `products.*` already
live. They are permission *names* only — no Orders/Kitchen/Billing module exists yet to
enforce them; registering them now lets roles be tailored ahead of those modules and is
exactly what the review's prioritized list asks to sequence *after* R1–R4 (§1.3, §1.4, §1.7
land first or together).

| Permission | Description (catalog text, implementer may polish) |
|---|---|
| `orders.view` | See orders |
| `orders.create` | Create orders |
| `orders.update` | Change orders |
| `kitchen.view` | See the kitchen queue |
| `kitchen.update` | Update kitchen item status |
| `tables.view` | See tables |
| `tables.manage` | Create and edit tables |
| `billing.view` | See bills and invoices |
| `discounts.approve` | Approve discounts above the standard limit |
| `payments.confirm` | Confirm a payment was received |

None gets `platformAdministratorGrant: true`; all are `AccessPermissionScope.TenantOnly`,
so they can never appear in a platform role (catalog build will throw if a platform template
tries — existing validation).

Template assignments (all tenant scope, registered beside the existing templates in
`Program.cs`):

| Template | Permissions |
|---|---|
| **Waiter** (new) | `orders.view`, `orders.create`, `orders.update`, `tables.view`, `products.view` |
| **Kitchen** (new) | `kitchen.view`, `kitchen.update`, `orders.view`, `products.view` |
| **Cashier** (changed) | existing `sales.create`, `products.view` **+** `billing.view`, `payments.confirm` |
| **Manager** (changed) | existing set **+** `orders.view`, `tables.manage`, `discounts.approve` (plus §1.5's `tenants.members.read`, `tenants.settings.read`) |
| **Owner** | unchanged by this section (Owner's operational coverage already spans sales/products; orders/kitchen permissions can be granted by the Owner into custom roles, and Owner template additions for the new modules are a product-module decision, not a foundation one — recorded here as a deliberate non-change so it is not mistaken for an omission). |

Waiter deliberately gets no `tables.manage` (seating plan is a Manager function), no
`sales.refund`, and no `discounts.approve` — discount approval is the PRD-sensitive
permission and sits with Manager only. Kitchen gets `orders.view` (read the ticket) but not
`orders.create/update` (kitchen mutates via `kitchen.update`, not by editing the order).

Tests (`CoreKit.Access.Tests` / Web-host catalog tests where they exist): catalog builds
with all 10 new permissions as TenantOnly; each template resolves to exactly the sets above;
a tenant template containing a PlatformOnly permission still fails catalog build; Waiter and
Kitchen appear in `GET /access/roles` provisioning output for a fresh scope.

### 1.7 Two-directional owner reconciliation (fixes R3, hardens R2/R4)

Today reconciliation only grants: `TenantRoleReconciliation.ReconcileTenantRolesAsync` and
`TenantActivatedToAccessMaintenance` iterate *current* owners and call
`SetSystemRoleAsync(..., "Owner", true)`. A user demoted in Tenant whose
`TenantMemberOwnershipChanged(IsOwner=false)` event was lost keeps the Access Owner role
forever (R3). The event handler itself
(`TenantMemberOwnershipChangedToAccessMaintenance`) is already two-directional — it passes
`integrationEvent.IsOwner && current?.IsOwner == true` — so the gap is the *reconciliation*
safety net, not the handler.

Design:

- **Reconciliation becomes symmetric.** In `TenantRoleReconciliation`, per tenant, after the
  existing owner-grant pass, add a revoke pass: list the tenant scope's current `Owner`
  role holders in Access (via `IAccessMaintenance`/assignment repository surface — add a
  read method to the maintenance contract if none exists, e.g. listing user ids holding a
  named system role in a scope), and for every holder who is **not** a current active owner
  per a *fresh* Tenant membership read (`ITenantMembershipReader.FindFreshAsync`, the same
  fresh read the grant pass already performs per owner), call
  `SetSystemRoleAsync(scope, userId, "Owner", false)`.
- **Fresh-read-before-revoke is mandatory** (same principle as R4's fix): never revoke on
  the strength of a cached membership list or a stale event. If the fresh read errors or
  returns "is owner", do not revoke; log and continue. Revocation on uncertainty is the
  dangerous direction (it can lock a business out of its own tenant, §1.4), so the bias is:
  grant eagerly, revoke only on positive fresh evidence of non-ownership.
- **Last-owner interplay.** If the revoke pass would remove the *only* Access Owner holder
  and Tenant fresh reads say that user is also not an owner (true drift — Tenant and Access
  disagree about who owns the tenant at all), do **not** silently leave it and do not
  silently revoke: log at Error with tenant id and user id. That state means Tenant-side
  ownership data itself is broken and needs the owner (§5-adjacent operational alert), not a
  heuristic. In all other cases §1.4's guard and this pass agree.
- **`SetSystemRoleAsync` takes the assignment advisory lock.** Review R4 notes it is the
  only assignment writer that does not. Wrap its mutation section in
  `SaveWithAdvisoryLockAsync(AccessPlatformInvariants.AssignmentLockKey(scope, userId), …)`
  like `AccessAssignmentService.SetRolesAsync` does, so sync, reconciliation, and interactive
  assignment cannot interleave on the same user+scope.
- **MemberRemoved recheck (R4, included here because it is the same code path family).**
  `TenantMemberRemovedToAccessMaintenance` currently calls `RemoveUserAsync`
  unconditionally; a delayed outbox `MemberRemoved` can delete assignments created after a
  re-add. Change the handler to first do a fresh membership read
  (`ITenantMembershipReader.FindFreshAsync`, injecting the reader as the OwnershipChanged
  handler already does): if the user is currently an active member, skip `RemoveUserAsync`
  and log at Information. Only remove when fresh state confirms non-membership.
- **Durability note for R2.** With §1.4's guard, two-directional reconciliation, and the
  lock, the remaining R2 risk (Owner role never provisioned because `TenantCreated` raced
  `MemberAdded`, or outbox disabled via `PersistOutboxMessages=false`) is mitigated by the
  startup reconciliation pass, which provisions missing scopes *and* now repairs both
  directions. Reconciliation failures stay log-only at startup (B8 is not changed by this
  design beyond the Error log above) — blocking host startup on one bad tenant is worse.
  This is a deliberate acceptance, recorded here: implicit owner permissions are **not**
  re-added as a floor; the sync + reconciliation design above is the guarantee.

Tests (`Dastarkhwan.Integration.Tests`, `CoreKit.Access.Tests`): demoted user loses Owner
on reconciliation; current owner keeps it; fresh-read failure → no revocation; MemberRemoved
for a re-added member does not delete their (new) assignments; `SetSystemRoleAsync` under
the lock serializes against `SetRolesAsync` (where the test harness supports concurrency).

### 1.8 Rollout of the new Owner permissions to existing tenants

Because §1.5 turns off permission backfill, existing tenants' Owner roles will not gain
`access.roles.manage` / `access.audit.read` automatically. Options considered:

1. *One-time data migration* that adds exactly these two permissions to existing tenant
   `Owner` roles. Deterministic, auditable, runs once. **Chosen.**
2. *Special-case backfill in provisioning for protected roles only.* Reintroduces the R6
   mechanism for exactly the roles §1.3 protects. Rejected: two backfill regimes is how R6
   happened.

The migration is an EF Core migration in CoreKit.Access (raw SQL `INSERT … SELECT` against
the Access role/permission tables is acceptable and matches how the repo has shipped data
fixes — implementer to follow the existing migration style), idempotent by construction
(`WHERE NOT EXISTS` on the role-permission pair), and limited to roles named `Owner` in
tenant scopes. It grants nothing to any other role. New templates for Waiter/Kitchen and the
Cashier/Manager additions are **not** backfilled into existing tenants: Owners can create
Waiter/Kitchen as custom roles immediately (they hold all needed permissions freshly), and
the next *new* scope provisioning is not forced onto existing scopes — this matches the
provision-once decision in §1.5. State this in the release notes the implementer writes.

---

## 2. Security fix designs

### 2.1 Refresh-grace ordering (fixes S5)

Problem: `AuthService.RefreshAsync` checks `token.RevokedAt is not null` first and revokes
the whole family as replay, before rotation is ever attempted. But
`RefreshTokenRepository.TryRotateAsync` already implements the correct semantics: if the
old token was revoked with reason `Rotated` within `RefreshReuseGraceSeconds` (30s since B-6, from
`JwtOptions`) it returns `ConcurrentRotation` and leaves the family alone; only other
revocations / out-of-grace reuse become `ReplayDetected`. The service-level pre-check makes
that grace unreachable from HTTP.

Design — delete the pre-emption, don't duplicate the logic:

- In `AuthService.RefreshAsync`, remove the blanket `RevokedAt is not null → revoke family`
  block. Keep, in order: token-not-found → invalid; expiry check; `User.IsActive` check;
  confirmed-email check. Then let the existing rotation path
  (`SessionIssuer.RotateAsync` → `TryRotateAsync`) be the single place that adjudicates
  revoked-token presentation, because it alone sees `RevokedReason` + `RevokedAt` +
  grace atomically inside its transaction.
- One nuance the implementer must preserve: tokens revoked for reasons *other* than
  `Rotated` (logout, password change, deactivation, admin action) must remain hard failures
  with family revocation. `TryRotateAsync` already does exactly this (non-`Rotated` reason
  or out-of-grace → `ReplayDetected` → family revoked), so no new branch is needed — but a
  test must pin it (below), because this is the behaviour a naive "just remove the check"
  could silently lose if the rotation call is ever bypassed for already-revoked tokens.
  Verify the call chain actually reaches `TryRotateAsync` for a revoked token; if
  `SessionIssuer` short-circuits before calling it, move the adjudication there — the rule
  is *one* adjudicator, inside the transaction, not two.
- Result mapping is unchanged: `ConcurrentRotation` → `InvalidRefreshToken` for this call
  (the client already has, or will retry with, the rotated token) with **no** family
  revocation and no replay warning log; `ReplayDetected` → family revoked + warning log
  (move/keep the existing log line at this layer).

Tests (`CoreKit.Identity.Tests`): double-submit of the same refresh token within grace →
second call fails but the rotated successor still refreshes (family alive); reuse after
grace expires → family revoked; presentation of a logout-revoked token → family revoked;
normal rotation still works.

### 2.2 secver cache must not skip `IsActive` (fixes S6)

Problem: in `ServiceCollectionExtensions.ConfigureJwtBearer`'s `OnTokenValidated`, the
`IMemoryCache` hit path compares only `SecurityVersion`; the
`user is null || !user.IsActive` check sits in the cache-miss branch. A deactivated user
whose secver happens not to change keeps authenticating for up to
`SecurityVersionCacheSeconds` (30s) per instance.

Design — cache the pair, check both, every time:

- Change the cached value from `int` (secver only) to a small immutable record/struct
  `(int SecurityVersion, bool IsActive)` under the same `SecurityVersionCacheKeys.For(userId)`
  key. No new cache, no new dependency.
- On **every** validation (hit or miss): if `!cached.IsActive` → `context.Fail("User not
  found or inactive.")`; then compare secver as today. On miss, populate from
  `FindByIdAsync` exactly as today (null user → fail, and do not cache the null).
- This does not fix cross-instance staleness (each instance has its own `IMemoryCache`;
  invalidation is local). That is accepted for this finalization and stated plainly: worst
  case remains ~30s per instance for both secver and active state, now *consistently* for
  both, instead of active-state being unbounded-by-cache-design. A distributed cache is a
  production-readiness item (§5-adjacent, not in this scope).

Tests (`CoreKit.Identity.Tests`, `CredentialVersionTests` area): token validated, then user
deactivated without secver change, second validation within cache window → fails; secver
bump still fails as before; active user with matching secver still passes on a cache hit.

### 2.3 TOTP per-account throttling (fixes S3)

Problem: `PlatformAuthService` runs a full password login per attempt
(`AuthenticateAndRevokeAsync` → `AuthService.LoginAsync`). A *correct* password resets
`AccessFailedCount` to 0, and a wrong TOTP code is recorded nowhere — no counter, no
lockout, no audit. The only throttle is 8/min per IP on the `platform.auth` rate-limit
policy, which is per-IP and distributable. ±1-step acceptance = 3 valid codes per window.

Design — a dedicated TOTP failure counter on the user row, reusing existing patterns:

- Add two columns to `User` beside the existing `PlatformTotp*` fields (EF migration in
  CoreKit.Identity): `PlatformTotpFailedCount` (`int`, default 0) and
  `PlatformTotpLockoutEnd` (`DateTime?`, nullable). Separate from the password
  `AccessFailedCount`/`LockoutEnd` on purpose: the two factors must not reset or consume
  each other's budgets.
- Add options to the existing lockout configuration shape: a small
  `PlatformTotpLockout` section (or two properties on the options type the implementer
  finds closest — keep it next to `IdentityLockoutOptions` conventions) with defaults
  **Threshold = 5, DurationMinutes = 15**, mirroring password lockout.
- Flow change in `PlatformAuthService` (applies to the MFA *login* path and the *confirm*
  path, i.e. everywhere `TryConsumeStoredCodeAsync` is the gate):
  1. After password authentication succeeds and the user is loaded for update, **before**
     evaluating the code: if `PlatformTotpLockoutEnd` is in the future → return the same
     generic `InvalidCredentials` error (no oracle about which factor failed), log at
     Warning with the user id.
  2. On code failure (no matching step, or the atomic consume updates 0 rows): increment
     `PlatformTotpFailedCount` with an atomic conditional `ExecuteUpdate` in the style of
     the existing replay-protection update; when the count reaches Threshold, set
     `PlatformTotpLockoutEnd = now + Duration` and reset the count to 0. Persist even though
     the request fails — this write must not ride on the success path's `SaveChanges`.
     Log the failure (user id, resulting count / lockout set) — today it is recorded
     nowhere; the log line is the audit trail, matching the existing MFA-reset warning log.
  3. On code success: reset `PlatformTotpFailedCount = 0` and clear
     `PlatformTotpLockoutEnd` as part of the same atomic update that consumes the step
     (extend the existing `ExecuteUpdate` setters in `TryConsumeStoredCodeAsync`).
- **Stop the password-side reset from laundering TOTP attempts:** the deeper defect is that
  each TOTP guess first performs a successful password login, which resets
  `AccessFailedCount`. With a separate TOTP counter this no longer matters for TOTP
  security (the TOTP budget is independent and is *not* reset by password success — rule 3
  resets it only on TOTP success). Password lockout semantics are otherwise unchanged; do
  not refactor `AuthService.LoginAsync` for this fix.
- The per-IP `platform.auth` rate limit stays as a first layer; this adds the per-account
  layer it cannot provide.

Tests (`CoreKit.Identity.Tests`): 5 wrong codes → 6th attempt (even with a *correct* code)
rejected during lockout; correct code before threshold → counter resets; password login
success between wrong codes does **not** reset the TOTP counter; lockout expiry → correct
code works again; failure is logged/counted on both login and confirm paths.

### 2.4 TOTP key separation with backward compatibility (fixes S4)

Problem: `PlatformTotpAuthenticator` derives its AES-GCM key as
`SHA256("Dastarkhwan.PlatformMfa.v1:" + JwtOptions.SigningKey)`. Signing-key compromise +
DB read = every platform TOTP seed decryptable; signing-key rotation (required by S1)
bricks every enrollment.

Design — dedicated optional key, versioned envelope, legacy fallback:

- **New optional config:** `PlatformTotp:EncryptionKey` — a new options class
  (e.g. `PlatformTotpOptions`, section `PlatformTotp`) with a single nullable string
  property `EncryptionKey`, bound the same way as the other Identity options. The value is
  a base64-encoded 32-byte key supplied via environment variable / secrets manager
  (e.g. `PlatformTotp__EncryptionKey`). **Never** committed; `appsettings*.json` gets at
  most the key name with an empty/placeholder value. Validation: if present, it must decode
  to exactly 32 bytes, else startup fails with a clear (value-free) error. If absent, the
  legacy behaviour below applies and a startup Warning is logged that TOTP is using the
  legacy JWT-derived key.
- **Envelope versioning.** `ProtectSecret` output gains a version prefix. Today the stored
  value is bare base64 of `nonce ‖ tag ‖ cipher`. New format: the string `"v2."` prepended
  to the base64 of `nonce ‖ tag ‖ cipher` produced with the dedicated key. (A prefix on the
  string, not a byte inside the payload, so version detection is a cheap, unambiguous
  string check that survives the existing `Convert.FromBase64String` storage.)
  - `UnprotectSecret`: if the value starts with `v2.` → strip prefix, decrypt with the
    dedicated key. If the dedicated key is not configured and a `v2.` value is encountered
    → throw a clear `InvalidOperationException` (misconfiguration), caught by the existing
    error handling in `TryConsumeStoredCodeAsync` as a failed verification + error log.
  - If there is no prefix → legacy value: decrypt with the legacy JWT-derived key, exactly
    as today. **Existing enrollments keep working with zero migration.**
  - `ProtectSecret` uses the dedicated key + `v2.` prefix **when the key is configured**;
    when it is not configured, it keeps producing legacy-format values with the legacy key
    (so a deployment that hasn't provisioned the key yet behaves byte-identically to today).
- **Opportunistic upgrade (re-encryption on use).** When a legacy value is successfully
  unprotected during a successful verification *and* a dedicated key is configured, the
  service re-protects the secret in `v2.` format and persists it as part of the same atomic
  consume update (add the secret column to the existing `ExecuteUpdate` setters,
  conditioned on the same secret snapshot the update already matches on — the conditional
  update pattern makes this race-safe for free). Failed verifications never rewrite the
  secret. Effect: enrollments migrate themselves as admins sign in; no bulk job, no flag day.
- **Versioned re-encryption later.** The `v{n}.` prefix is the extension point: a future
  `v3.` (new key, key rotation, algorithm change) adds a branch in `UnprotectSecret` and
  switches `ProtectSecret`'s output; old prefixes remain readable until a cleanup pass
  confirms none remain. Key *rotation* runbook (owner-operated, §5-adjacent): provision new
  key → deploy → admins' secrets upgrade on next sign-in → the JWT signing key can then be
  rotated without bricking `v2.` enrollments (only never-upgraded legacy enrollments would
  need `ResetMfaAsync`, which is why rotation should wait until upgrade coverage is
  confirmed in logs/metrics — implementer adds a log line on each legacy→v2 upgrade so
  coverage is observable).
- Constructor change: `PlatformTotpAuthenticator` takes `IOptions<PlatformTotpOptions>`
  in addition to `IOptions<JwtOptions>` and `TimeProvider`; it holds up to two keys
  (dedicated, legacy) instead of one. No other call sites change.

Tests (`CoreKit.Identity.Tests`): legacy-format secret (produced by the old derivation)
unprotects and verifies after the change; with a dedicated key configured, new enrollments
are `v2.` and verify; a legacy secret upgrades to `v2.` on first successful use and still
verifies on the next use; `v2.` secret cannot be decrypted by the legacy key (wrong-key
failure is a clean verification failure, not an exception leak); malformed configured key
fails startup validation; no key configured → behaviour identical to today.

### 2.5 CSP + `Cache-Control: no-store` on auth responses (fixes review §1 "Low")

- **CSP:** `Dastarkhwan.Web/Middleware/SecurityHeadersMiddleware` already sets the other
  headers and is registered early via `UseSecurityHeaders()`. Add one header there:
  `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'`.
  This is an API-only host (no HTML UI is served), so a deny-all policy is correct and
  breaks nothing; if a future frontend is served from this host, the policy is revisited
  then. Do not add `style-src`/`script-src` allowances speculatively.
- **`no-store` on auth responses:** token-bearing and credential responses must not be
  cached by browsers or intermediaries. Apply `Cache-Control: no-store` (and `Pragma:
  no-cache` for legacy clients) to the auth surface only — not globally (health/ready and
  other GETs keep their current behaviour). Implementation: a small endpoint filter /
  middleware branch in the Web host keyed on path prefixes for the Identity auth groups
  (`/identity/auth/*` public group and the `/platform` auth group — implementer to match
  the exact mapped prefixes in `IdentityEndpointExtensions` and `Program.cs`), setting the
  headers via `Response.OnStarting` so they are present on error responses too. Prefer one
  place (the Web host, where route prefixes are known) over touching every endpoint.
  Login, refresh, logout, change-password, platform login, and MFA setup/confirm are the
  in-scope routes; MFA setup returns a TOTP secret and is the most sensitive of them.

Tests: where the Web host has test coverage, assert both headers on a login response and
CSP on an arbitrary response; otherwise this is verified by the composed smoke/integration
run in §4.1 plus a manual curl check recorded by the implementer (no `WebApplicationFactory`
exists in the repo today — do not build one just for two headers).

### 2.6 Production `RequireConfirmedEmail = true` (fixes S7, config half)

- Set, in `Dastarkhwan.Web/appsettings.Production.json` only:
  `"Identity": { "EmailVerification": { "RequireConfirmedEmail": true } }`
  (section name `Identity:EmailVerification`, per `IdentityEmailVerificationOptions.SectionName`).
  Enforcement code already exists in both login (`AuthService.cs`) and refresh paths, so
  this is a one-block config change. Development and base `appsettings.json` keep `false`
  (seeded/dev flows depend on it), and the class default stays `false` — the production
  *file* is the decision, so the choice is visible in review.
- Note the existing mitigant stays true and should be stated in release notes: business
  creation already gates on confirmed email; after this change, unverified accounts cannot
  authenticate at all in Production.
- **Captcha is explicitly not changed** by this design: `Captcha: Mode = Off` remains a
  deployment decision (it needs a provider and site keys provisioned by the owner, §5).
  The review lists it beside S7; this design records it as owner-gated, not code-gated.
- `ForwardedHeaders:KnownProxies` (review §1 Low) is likewise deployment config, not code:
  it must list the real load balancer in the production environment's configuration when
  one exists. Not changed in the repo's Production file, because the correct value is the
  owner's infrastructure fact, not a code fact.

Tests: none possible for a JSON value in the test projects; verification = config diff
review + a Production-environment boot check by the implementer (host starts, login with
an unconfirmed account is refused with the existing email-not-confirmed error).

---

## 3. Performance / bug designs

### 3.1 CI fix (fixes B1, B2)

`.github/workflows/ci.yml`, `composed-smoke-test` job: the filter
`FullyQualifiedName~ComposedSmokeTest` matches zero types in the repo (the only class in
`Dastarkhwan.Integration.Tests` is `IntegrationRegistrationTests`), so the job passes
vacuously. And no job runs `CoreKit.Architecture.Tests`.

Design:

- Change the composed-smoke-test step to run the **whole** `Dastarkhwan.Integration.Tests`
  project with **no name filter**. (Do not invent a `ComposedSmokeTest` class to satisfy
  the old filter; the project's registration tests are the smoke test that exists.)
- Add a fail-on-zero-tests guard to that step: run with a TRX logger
  (`--logger "trx;LogFileName=integration.trx"`) and a follow-up shell step that fails the
  job if the TRX reports zero executed tests (parse `Counters total="0"` / `executed="0"`),
  or equivalently use `dotnet test`'s exit behaviour plus an explicit count assertion in
  bash. The guard is the actual fix for the *class* of bug — a filter typo must never again
  be able to produce a green job. Apply the same guard pattern to the new Architecture step.
- Add a step (in `build-and-test`, after the Tenant tests) running
  `dotnet test CoreKit.Architecture.Tests/CoreKit.Architecture.Tests.csproj --no-build`
  with the same zero-test guard. Architecture tests need no Postgres service.
- Do not restructure the rest of the workflow (job split, Postgres service, env) — the
  ready Dec 2 patch direction is followed: correct filter, run Architecture + full
  Integration, fail on zero. The hard-coded test-DB password already in `ci.yml` is a
  *test-only* credential for the ephemeral CI Postgres service; replacing it is part of the
  owner's S1 rotation work (§5), not this fix — do not churn it here.

Verification (no unit test exists for YAML): the implementer runs the exact new commands
locally with the .NET SDK and records the executed-test counts (> 0 for both projects) in
their report; a deliberately wrong filter must be shown to fail the guard once, locally.

### 3.2 Tenant outbox adaptive backoff (fixes P4)

Problem: `TenantOutboxPublisherService` delays a fixed `TenantOutboxOptions.PollInterval`
(2s) whenever a batch processed 0 messages — ~43,200 claim queries/day/instance idle.
`IdentityOutboxPublisherService` already solved this: idle interval doubles from
`PollInterval` up to `MaxIdlePoll = 30s`, resets on a full batch.

Design — port the Identity pattern, don't invent a second one:

- Add `private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromSeconds(30);` to
  `TenantOutboxPublisherService` (same value, same name as Identity's).
- Track `idle` across loop iterations exactly as Identity does: processed a full batch
  (`processed >= BatchSize`) → reset to `PollInterval` and loop immediately; processed
  some but less than a batch → delay `PollInterval`; processed 0 (or the dispatcher threw)
  → `idle = min(idle * 2, MaxIdlePoll)` and delay `idle`.
- Keep the Tenant publisher's existing `TimeProvider`-based `Task.Delay(_options.PollInterval,
  _time, …)` shape — pass `idle` instead of `_options.PollInterval` (the Tenant loop's use
  of the injected `TimeProvider` is a Tenant-side improvement over Identity's; keep it, it
  is what makes the backoff testable).
- No options changes, no dispatcher changes. This narrows, but does not close, the B5
  divergence between the two outbox implementations; full consolidation stays out of scope.

Tests (`CoreKit.Tenant.Tests`, `TenantOutbox…Tests` area, using the fake `TimeProvider`
the Tenant tests already use): consecutive empty polls produce delays 2s → 4s → 8s → … →
30s cap; a processed batch resets the next delay to `PollInterval`.

### 3.3 Startup reconciliation: Id-only projection (fixes the P1 half in scope)

Problem (review P1): `Program.cs` awaits `ReconcileTenantRolesAsync()` before `app.Run()`.
Its tenant enumeration, `TenantSlugLookup.ListAllTenantIdsAsync`, pages
`ITenantRepository.ListAsync(...)` at 200/page and materializes **full tenant entities**,
using only `t.Id`. (The per-tenant/per-owner Access work after enumeration is real work
that reconciliation must do; this design only removes the wasteful part named in the task:
the full-entity projection. Batching the per-owner writes is a larger change and is
explicitly deferred — see "Deferred" below.)

Design:

- Add an Id-only query at the Tenant repository layer: a method on `ITenantRepository`
  (e.g. `ListAllIdsAsync`) implemented with a projected query —
  `_db.Tenants.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Id)` with keyset or
  offset paging over the **projection**, so no entity is ever materialized. Follow the
  repository's existing paging conventions; the projection, not the paging style, is the fix.
- `TenantSlugLookup.ListAllTenantIdsAsync` switches to the new method, keeping its public
  contract (`ITenantSlugLookup` in `CoreKit.Tenant.Contracts`) unchanged so
  `TenantRoleReconciliation` and any other caller are untouched.
- Ordering guarantee: reconciliation is order-insensitive (per-tenant work is independent),
  so ordering by Id for stable paging is sufficient.
- Deferred, recorded honestly: the O(tenants × owners) sequential Access writes in the
  reconciliation loop remain. At current scale (foundation, pre-product) this is accepted;
  the follow-up (batch owner reads per tenant, parallelize with a bounded degree, or move
  reconciliation off the startup path into a background pass after `app.Run()`) is a
  scale decision for the owner when tenant counts justify it. This design does not claim
  P1 is fully fixed — it fixes the projection waste that is in this task's scope.

Tests (`CoreKit.Tenant.Tests`): `ListAllTenantIdsAsync` returns exactly the ids of seeded
tenants across a page boundary (> 200 tenants or a lowered page size in test); existing
reconciliation tests in `Dastarkhwan.Integration.Tests` still pass unchanged.

### 3.4 Delete dead `TenantProjectionRecovery` (fixes B3)

`CoreKit.Tenant/Outbox/TenantProjectionRecovery.cs` (~450 LOC, leftover of the superseded
D-019 design): its DI registration `AddTenantProjectionRecovery()` is never called, and its
gateway has no production implementation (test fake only). It misleads anyone tracing
Access sync.

Design — deletion, completely:

- Delete `CoreKit.Tenant/Outbox/TenantProjectionRecovery.cs` (service, gateway interface,
  and the `TenantProjectionRecoveryExtensions` registration in the same file).
- Delete `CoreKit.Tenant.Tests/TenantProjectionRecoveryTests.cs` — the tests exist only to
  test the dead subsystem; keeping them would keep the subsystem. (This is the one place in
  this design where tests are removed rather than added, and it is because the code under
  test is being removed.)
- Before deleting, grep the whole solution for references (`TenantProjectionRecovery`,
  `AddTenantProjectionRecovery`, the gateway interface name) and confirm the only hits are
  the file itself and its tests; if any doc references it as live behaviour, correct the doc
  line in the same change. `decisions.md` already records D-020 as its replacement — no new
  decision entry needed, but the implementer's report should cite D-019/D-020.
- `TenantAwareDbContext` (B4) is **not** deleted by this design: it is a smaller, separate
  call (test fake usage + doc overstatement) and is left as a named follow-up so this
  deletion stays reviewable on its own.

Verification: solution builds with zero references; full Tenant test suite passes with the
one test file removed (test count drops by exactly that file's tests — the implementer
reports before/after counts so the drop is explained, not silent).

---

## 4. Implementation sequencing

Order matters where the review warns about building on a broken base:

1. **Access safety first:** §1.3 (protect Owner) + §1.4 (last-owner guard) + §1.7
   (two-directional reconciliation, locking, MemberRemoved recheck). §1.3 must not ship
   after §1.2's grant.
2. **Role model:** §1.5 (template changes + provision-once) + §1.8 (one-time Owner
   migration) + §1.6 (new permissions/templates).
3. **Security:** §2.1, §2.2 (small, independent), §2.3 + §2.4 (both touch
   `PlatformAuthService`/`User` — do them in one Identity change-set with one migration
   each), §2.5, §2.6.
4. **Performance/bugs:** §3.1 (CI, independent, do early so later work is actually
   verified by CI), §3.2, §3.3, §3.4.

Every step: build + the affected test projects run green before the next step starts.
No commits or pushes are authorized by this design document itself.

---

## 5. What cannot be done in code — the repo owner's job

These items are **not** implementable by any code change in this finalization, and no
pull request should claim to close them. They are listed here so the boundary is explicit.

### 5.1 Rotate the live secret values (S1 — owner only)

The Dec 1/Dec 2 P0 stands: secret values of the following credential *types* were committed
to this repository and/or its history, in files including `.env.example`,
`setup-env.ps1` / `setup-env.sh`, `Dastarkhwan.postman_environment.json`,
`run-postman*` scripts, `test_*.ps1` scripts, `commands.txt`, `DEVELOPMENT_SETUP.md`,
`.github/workflows/ci.yml` (CI test-database password), `tests/postman/env_tests.json`,
and `tests/e2e/fixtures/testData.ts`:

- the JWT signing key,
- the seeded platform administrator password,
- database passwords (development and CI test database).

Only the owner can rotate them, because rotation means changing the values **where they
are actually deployed** (production/staging hosts, secrets manager, developer machines)
and then updating every consumer. An agent editing files cannot know which of the
committed values are live where, and changing a value in the repo without changing it in
the deployment breaks the deployment; changing it in the deployment is outside the repo.
Sequencing warning (from S4): rotating the JWT signing key **before** §2.4 ships and
enrollments have upgraded to the dedicated TOTP key will brick every platform TOTP
enrollment. Order: ship §2.4 → confirm legacy→`v2.` upgrade coverage → rotate the signing
key → force platform-admin TOTP re-enrollment for any stragglers via `ResetMfaAsync`.
Code-side support in this design: placeholders / `${ENV_VAR}` references in the committed
files and a gitleaks CI step may be *proposed* alongside, but they remediate nothing until
the owner rotates.

### 5.2 Purge git history (S1 — owner only)

The same secret values exist in git history, not just the working tree. Removing them
requires a history rewrite (e.g. `git filter-repo`) plus a force-push of all branches and
tags, after which every clone must be re-cloned and every open PR/branch rebased. That is
destructive, coordination-heavy, and explicitly outside any agent's standing authorization
(this repo's own rules require separate owner approval for history rewriting and
force-push). A `.gitignore` entry or deleting the files at HEAD does not remediate history.
Owner's call, owner's timing — sensibly done together with §5.1 (rotate first, so the
purged values are already dead).

### 5.3 The final RLS enable decision (S2 — owner decision; interim acceptance documented)

State of the code: `RlsOptions.Enabled` defaults to `false`
(`CoreKit.Access/Rls/RlsServiceCollectionExtensions.cs`), no appsettings enables it, and
there are **zero** `ENABLE ROW LEVEL SECURITY` / `CREATE POLICY` statements anywhere —
the GUC plumbing (`RlsContext`, parameterised `set_config`) is consumed by no policy.

Two legitimate end states exist, and choosing between them is an architecture/risk
decision for the owner, not an implementation detail:

- **(a) Implement RLS for real:** author policies per tenant-scoped table, enable RLS in
  Production, add live-Postgres RLS tests. This is a project in itself (policy design for
  every current and future table, interaction with the app-role's table ownership,
  performance validation), and it must be designed against the Store/Order schema that
  does not exist yet — doing it now means doing it twice.
- **(b) Formally accept app-layer-only isolation** and delete the misleading RLS plumbing
  so nobody believes a DB backstop exists.

**Interim position adopted by this design (until the owner decides): app-layer isolation
is accepted as the isolation mechanism for the foundation phase.** The basis: tenant
isolation today is enforced in the service layer (scope-keyed queries, fresh-authority
checks, membership providers) and is covered by cross-tenant tests
(`CrossTenantAuthorizationTests`); there are no product tables yet, so the blast radius is
the foundation's own tables, all of which are only reachable through those services.
The risk is recorded, not hidden: one future `IgnoreQueryFilters()` / raw-SQL /
missing-scope query would leak across tenants with no database backstop — which is why
the decision must be revisited **before the first product module (Store/Orders) ships**,
and why the RLS plumbing is *kept but clearly labelled* in the interim rather than
silently deleted: `Program.cs`'s existing comment admitting RLS is off stays accurate, and
no document (including this one) may claim RLS protection exists. If the owner picks (b)
permanently, deleting the plumbing becomes a small follow-up change; if the owner picks
(a), it is scheduled as its own design, not folded into this finalization.

### 5.4 Smaller owner-gated items referenced above

- **Captcha provider + keys** (§2.6): choosing a provider and provisioning its site/secret
  keys is a deployment act; code already enforces captcha when configured.
- **`ForwardedHeaders:KnownProxies` values** (§2.6): the real load-balancer addresses are
  infrastructure facts only the owner has.
- **Provisioning the `PlatformTotp:EncryptionKey` value** (§2.4): code accepts it; a human
  must generate the 32-byte key and place it in the production secrets store. Generating
  it in a commit, script output, or chat would defeat its purpose.
- **Production deployment pipeline** (migrations job, Dockerfile/IaC, backups — review §5):
  out of scope for this core finalization and unchanged by it.

---

## Appendix A — Finding coverage map

| Review finding | Where addressed | Type |
|---|---|---|
| R1 last-owner (Access side) | §1.4 | Code |
| R2 owner sync single point of failure | §1.4 + §1.7 (mitigation; implicit-owner floor deliberately not restored) | Code + recorded acceptance |
| R3 one-directional reconciliation | §1.7 | Code |
| R4 ordering/locking/MemberRemoved | §1.7 (advisory lock + fresh recheck; full generation-ordering at the transport boundary remains a known residual — events still carry no generation into Access handlers beyond the fresh reads this design mandates) | Code (partial, stated) |
| R6 template resurrection | §1.5 provision-once decision | Code |
| R7 tenant Owner not protected | §1.3 | Code |
| Manager missing `tenants.*` reads | §1.5 | Code |
| Owner cannot tailor roles / no audit read | §1.2 + §1.5 + §1.8 | Code + migration |
| Waiter/Kitchen missing; new permissions | §1.6 | Code (catalog + templates only; enforcement arrives with the product modules) |
| S3 TOTP throttling | §2.3 | Code + migration |
| S4 TOTP key = JWT key | §2.4 | Code (owner provisions the key value, §5.4) |
| S5 refresh grace unreachable | §2.1 | Code |
| S6 secver cache skips `IsActive` | §2.2 | Code (cross-instance staleness accepted, stated) |
| S7 `RequireConfirmedEmail` in Production | §2.6 | Config |
| CSP / `no-store` (Low) | §2.5 | Code |
| B1 vacuous CI smoke filter | §3.1 | CI config |
| B2 Architecture tests not in CI | §3.1 | CI config |
| B3 dead `TenantProjectionRecovery` | §3.4 | Deletion |
| P1 startup reconciliation projection | §3.3 | Code (per-owner write batching deferred, stated) |
| P4 Tenant outbox no backoff | §3.2 | Code |
| S1 secret rotation + history purge | §5.1, §5.2 | **Owner only — not code** |
| S2 RLS decision | §5.3 | **Owner decision — interim app-layer acceptance documented** |

## Appendix B — Explicit non-goals

- No Store/Branch scope, no per-store roles (§1.1) — future Store module.
- No Orders/Kitchen/Billing endpoints or enforcement — §1.6 registers permissions only.
- No new default role for non-owner tenant members (review §2 note) — assignment stays a
  deliberate Owner/Manager act.
- No distributed cache, no outbox consolidation (B5), no `TenantAwareDbContext` decision
  (B4), no Identity migration-folder consolidation (B7), no search/index work (P6–P8).
  Each is a named follow-up, not silently dropped.

---

## Appendix C — Implementation follow-ups (added during the performance/bug pass)

- **P6 — `AccessCacheInvalidation` index: model configuration added, EF migration
  outstanding.** `AccessDbContext` now declares
  `HasIndex(x => new { x.ScopeType, x.ScopeId, x.OccurredAt })` on
  `AccessCacheInvalidation`, matching the `LatestInvalidationSinceAsync` lookup in
  `AccessUnitOfWork`. The corresponding EF Core migration (and the resulting
  `AccessDbContextModelSnapshot` update) has **not** been generated yet — it must be
  created with `dotnet ef migrations add` against `CoreKit.Access` before this index
  reaches any database. Until then the live model and the committed snapshot differ by
  this one index; the existing `MigrationSnapshotTests` stay green because they compare
  table/column shape, not indexes. Generating the migration is a follow-up task — do not
  hand-edit the snapshot.
