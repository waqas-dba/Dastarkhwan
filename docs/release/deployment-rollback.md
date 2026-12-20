# Release, deployment, rollback & compatibility policy

Status: adopted 2026-12-20 (VER-03/04/05 docs; feature flags VER-02
implemented the same day). Owner acts remain owner acts: production
deploy, production migration apply, RLS activation and secrets are
never automated by this document.

## 1. Release identity

- One release train, two artifacts. A release ID is `YYYY.MM.DD.N`
  (N = nth release that day); the FE and BE of one release share the
  ID and each carries its own git SHA + build timestamp.
- The running pair identifies itself: BE `GET /version` and the
  `build` stamp on `/health/live` + `/health/ready` (MVP-01); the FE
  build carries its SHA the same way. Never claim deployed = repo
  HEAD — read `/version`.
- No per-module SemVer. Modules ship inside the one deployable;
  compatibility is "ships in release X". The module inventory
  (`GET /platform/modules`, platform.support.read) lists module,
  schema, DbContext and contracts assembly from the registration
  list.
- Image tags: deploy only an explicit `DK_RELEASE_TAG=<release>`.
  The compose `latest` default exists for local convenience and must
  never be the production tag — rollback needs the previous tag
  retained and named.

## 2. Release manifest

Every production deploy records one manifest (the deploy-pair script
writes `.releases/<tag>/manifest.json`; see
`docs/deployment/DEPLOY-PAIRING.md`):

| Field | Meaning |
|---|---|
| releaseId | `YYYY.MM.DD.N` |
| backendSha / frontendSha | exact commits built |
| imageTag / imageDigest | what actually ran |
| migrationsApplied | per-DbContext migration heads after apply |
| backupRef | pre-deploy backup set identifier |
| deployedAtUtc / deployedBy | when and who |
| outcome | deployed / rolled-back / failed-gate |
| rollbackRef | previous release ID + tag |

No secrets, connection strings or tenant data ever enter a manifest.

## 3. Deployment (single instance, honest downtime)

Capacity floor: 2 dedicated vCPU / 4 GB minimum, 8 GB preferred
(100-store assessment). Two full stacks (blue-green with a second
PostgreSQL) do not fit; app-only blue-green is a later option at
8 GB. The supported shape is **single-instance, artifact-prepared,
health-gated restart** — near-zero, not zero, interruption
(~10–30 s; schedule off-peak):

1. Build/pull the release images first; validate configuration.
2. Apply **expand** migrations (owner step) while the old app runs.
   The API refuses to start outside Development with pending
   migrations, so schema leads code.
3. Recreate `web` with the new `DK_RELEASE_TAG`; Caddy briefly
   returns 502/503.
4. Health gate: `/health/ready` (probes every module DbContext) plus
   smoke checks (`/version` names the new release).
5. Deploy the FE static pair; verify the `/version` pair.
6. Enable feature flags progressively (internal → pilot tenants →
   Released). New user-visible behaviour ships dark behind a flag.

## 4. Rollback

- App rollback = restart the previous retained image tag + FE pair
  (deploy-pair `rollback`); health-gate the same way.
- The database is **never auto-reversed**. Expand-phase schema is
  backward compatible by policy (§5), so the old app runs on the new
  schema. Contract-phase migrations are the point of no return and
  are gated accordingly — after one, rollback is restore-from-backup
  (backup/restore runbook), not pair rollback.
- Feature-flag kill switch is the first rollback lever for a bad
  feature: engage it (platform.feature_flags.manage, reason
  required) — effective immediately in-process, ≤30 s worst case —
  before deciding on an artifact rollback.

## 5. Expand-and-contract migration policy

1. **Expand:** additive only — new tables, nullable columns, new
   indexes. Old code must run on the expanded schema.
2. **Transition:** deploy code reading/writing both shapes where
   needed; backfill in bounded, idempotent batches, guarded
   (`IF EXISTS` precedent), never one giant transaction on hot
   tables.
3. **Contract:** drop old columns/tables only in a later release,
   after the rollback window closes, separately approved. (The
   Printing extraction — backfill, then a later Store drop-columns
   migration — is the worked example.)

PostgreSQL specifics:

- `CREATE INDEX CONCURRENTLY` for large tables (raw SQL,
  `suppressTransaction`).
- Add FK/CHECK as `NOT VALID`, then `VALIDATE CONSTRAINT`.
- Column type changes and `NOT NULL` on big tables are
  table-rewrite/lock risks — expand with a new column instead.
- RLS policy changes ship with PostgresSecurity tests and pin
  updates (policied-table count, schema list) in the same change.
- Every migration is classified in its PR/commit description: lock
  level, estimated duration at 100-store volume, rollback
  compatibility (old app on new schema: yes/no).
- Migrations stay **owner-applied**; no auto-migrate in production.
  Startup readiness fails when required migrations are pending.

## 6. Frontend/backend compatibility

- API evolution is additive-only. Removing/renaming a field requires
  one full release of deprecation with the FE no longer reading it.
  No URL versioning until a genuine breaking redesign.
- Old tab + new BE: supported one release back. An operation known
  to be incompatible with an old client answers a clear
  `client_too_old` error + refresh prompt, never silent corruption.
  Mechanism (implemented): the FE sends `X-App-Release` (its build
  identity release id `YYYY.MM.DD.N`, stamped by deploy-pair as
  `VITE_RELEASE_ID`; unstamped bundles send `unknown`) on every API
  call and the BE carries it in the log scope. The gate is off
  unless the operator sets `Compatibility__MinimumAppRelease`;
  then a mutating request (POST/PUT/PATCH/DELETE) from a client
  below the minimum — missing/unparseable header included — is
  refused `409 { code: "client_too_old", minRelease }`. Reads are
  never blocked. Raise the minimum only for a known-incompatible
  release; an invalid configured value logs a warning and leaves
  the gate off rather than blocking the shop.
- New FE + old BE: the FE feature-detects (absent flag/bootstrap
  payload → hide the new UI). Deployment order BE-then-FE keeps this
  window to minutes.
- No service worker today; Vite hashes static assets and
  `index.html` is served no-cache. If FCM introduces a service
  worker, its update lifecycle joins this policy then.
- Sessions survive deploys (stable signing key); no forced logout
  on release.

### Compatibility matrix (policy template)

| FE \ BE | BE N-1 | BE N | BE N+1 |
|---|---|---|---|
| **FE N-1** | ✅ | ✅ supported (one back) | ⚠️ refresh prompt on incompatible ops |
| **FE N** | ⚠️ feature-detect; deploy order avoids | ✅ | ✅ |
| **FE N+1** | ❌ do not deploy | ⚠️ feature-detect | ✅ |

Schema: BE N runs on schema N and expanded N+1; BE N-1 runs on
expanded N (the contract phase ends rollback). Each release updates
the concrete matrix row in its manifest/PR.

## 7. Module lifecycle checklist (VER-03)

The Printing extraction is the template. A new module, in one
change-set:

1. Purpose/ownership recorded; essential modules (Identity, Access,
   Tenant, Orders, Payments) are never flag-disableable.
2. `CoreKit.X.Contracts` referencing nothing; primary service
   interface in Contracts.
3. `CoreKit.X` with own DbContext/schema, design-time factory,
   pooled-connection rule (FA-DB-08), validators.
4. Additive initial migration with RLS ENABLE+FORCE + policies and
   app-role grants/revokes in the creating migration;
   `create-app-role.sql` updated in the same change.
5. Permissions declared in Integration (scope + template grant);
   entitlement need assessed (usually none — never invent keys).
6. Registration: Web composition root (first-class), RLS context
   list, startup migration + pending list, `/health/ready` probe,
   solution file, module inventory list.
7. Architecture pins: solution inventory, boundary matrix (compiled
   + project-reference), DbContext source scan, primary-contract
   location, pooling pin, policied-table count + probe schema list,
   PostgresSecurity scratch + policy counts.
8. `CoreKit.X.Tests` with scoped tests; CI job for the suite
   (workflow files are owner-landed).
9. User-visible behaviour behind a feature flag, default off:
   deploy dark → internal tenants → pilot Allow overrides →
   Released → monitor → Deprecated → Retired.
10. Tenant-deletion purge port wired in Integration when the module
    holds tenant data.

Disabled module = flag-gated endpoints refuse, no scheduled work,
data preserved. Retirement is a separate approved migration
programme, never a toggle. Compile-time registration only; no
plugin loading.

## 8. Feature-flag governance (summary)

- Effective access = flag ∧ entitlement ∧ permission. A flag never
  grants entitlement; entitlement never bypasses a kill switch.
- Flags never gate authentication, RLS, payment integrity or data
  deletion; owning-module allowlist excludes Identity/Access/Tenant.
- Management is platform-only (`platform.feature_flags.manage`),
  audited append-only; tenants cannot self-enable.
- Evaluation precedence and targeting are defined in
  `CoreKit.FeatureFlags.Contracts` (`FeatureFlagEvaluator`) — that
  code is the specification. No percentage rollout until tenant
  count justifies cohorts.
- `RetiredInRelease` on a registry entry is validated release-train
  metadata (`YYYY.MM.DD.N`) exposed in flag administration; it does
  NOT auto-retire the flag at synchronization — an operator still
  moves the lifecycle to Retired deliberately (after which the flag
  is immutable except an exact no-op write). Lifecycle may jump
  forward to any later stage in one update (one audit row; a
  Disabled flag may restart at any stage; backward moves go through
  Disabled first). Turning a flag on for
  anyone new, engaging the kill switch, per-tenant Allow
  overrides, and removing a per-tenant Block all require an audit
  reason; Allow is refused while the kill switch is engaged; the
  keys `registry` and `audit` are reserved route names and cannot be
  registered. Updates carry the flag's
  concurrency stamp (stale writes are refused, never overwritten).
  Evaluation fails closed (all flags off, uncached) if the flag
  store cannot be read.

Entitlement note (2026-12-20): `reports.advanced` and `catalog.deals`
were added to the known-entitlement registry as definitions only —
no plan values are invented in code. Before/with the release that
carries them, platform administration must create both features and
set an explicit value (on or off) on every sellable plan; launch
readiness prompts until then. Until a tenant's plan grants them,
detailed reports and new-deal creation fail closed (basic summary,
orders export and existing deals keep working).
