# SEC-03 — Explicit-tenant resolver RLS rehearsal (pre-ceremony)

Purpose: before the owner RLS activation ceremony (D-033, plan §9),
prove that the explicit-tenant resolvers — `IgnoreQueryFilters` /
`AsPlatformAdmin` reads that name their tenant in the predicate, plus
`GetBranchByIdAsync` which carries no tenant predicate — stay
tenant-bounded under a real RLS session as the `dastarkhwan_app`
runtime role, and that callers without a session fail closed.

This rehearsal does **not** activate RLS anywhere. Production config
(`Access:Rls:Enabled`, compose `RLS_ENABLED`) is untouched; activation
remains the owner's checklist act. Note the current wiring:
`Access:Rls:Enabled` no longer gates scope declaration — `RlsContext`,
the session-sync interceptors and the request middleware are registered
unconditionally on all twelve module contexts, and migrated FORCE
policies bind the restricted runtime role whether or not the flag is
set. The flag gates only the D-033 §9 startup activation probe (and
the RequireInProduction gate).

## What is pinned

`CoreKit.PostgresSecurity.Tests/ExplicitTenantResolverRlsTests.cs`
(real migrations, runtime role, seeded two-tenant fixture):

1. Tenant session A: `GetStoreByTenantAsync(A)` / `GetBranchAsync(A, …)`
   answer; the same reads naming tenant B answer `null`.
2. `GetBranchByIdAsync` (no tenant predicate): under session A, B's
   branch is invisible — RLS is the bound.
3. No session: every resolver read answers `null` (fail closed, no
   exception). `EnterTenant(resolved)` answers for that tenant only;
   `EnterSystem()` answers cross-tenant. Background/public callers
   must enter one of those scopes explicitly — that is the contract
   the ceremony relies on.

## Run it

Against any throwaway PostgreSQL 18 (never production):

```bash
export ConnectionStrings__Default="Host=localhost;Database=postgres;Username=dastarkhwan;Password=<owner-password>"
export COREKIT_REQUIRE_POSTGRES=1   # unavailable PG = loud failure, never a skip
dotnet test CoreKit.PostgresSecurity.Tests \
  --filter ExplicitTenantResolverRlsTests
```

The harness creates a scratch database, applies all twelve modules'
real migrations, applies `docs/database/sql/create-app-role.sql`,
seeds tenants A/B, runs as `dastarkhwan_app`, and drops the scratch
database. CI already runs this suite with the gate set; a green run
there is the rehearsal evidence to record before the ceremony.

## Reading a failure

- A read naming B answering under session A = policy or interceptor
  regression: stop, do not proceed to the ceremony.
- A read answering `null` under its own tenant session = a caller
  path that will break at activation: find the caller and give it an
  explicit `EnterTenant`/`EnterSystem` scope before the ceremony.
