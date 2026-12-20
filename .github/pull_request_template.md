<!-- Dastarkhwan PR template. Policy: docs/release/deployment-rollback.md
     (§5 expand-and-contract, §6 compatibility). Delete sections that
     genuinely do not apply; do not delete the migration section when
     the change touches the schema. -->

## What and why

<!-- One paragraph: the change, the decision/issue it serves, and what
     a shop/platform user sees differently. Name any binding decision
     (D-xxx) this implements or touches. -->

## Verification

<!-- Scoped tests/builds actually run, with results. Say plainly what
     was NOT run (full suite, CI, live retest) instead of implying it. -->

- [ ] Scoped tests run and green (list them):
- [ ] CI green / pending / not run (say which):

## Migration classification (required when schema changes)

<!-- One block per migration. Migrations are owner-applied; this
     classification is how the owner judges apply + rollback safety. -->

- [ ] No schema change in this PR (then delete the rest of this section)

For each migration (`<DbContext>` / `<migration name>`):

- Phase: <!-- expand (additive only) / transition (dual read-write,
  backfill) / contract (drop old shape — later release, separately
  approved, point of no return) -->
- Lock level: <!-- e.g. none / SHARE UPDATE EXCLUSIVE / ACCESS
  EXCLUSIVE, and on which tables. CREATE INDEX CONCURRENTLY with
  suppressTransaction for indexes on existing tables; FK/CHECK added
  NOT VALID then VALIDATE CONSTRAINT. -->
- Estimated duration at 100-store volume: <!-- rows touched, table
  rewrite yes/no, backfill batching (bounded + idempotent, guarded) -->
- Rollback compatibility: <!-- old app on new schema: yes/no. If no,
  rollback is restore-from-backup — say so and name the backup step. -->
- RLS/grants: <!-- new tables carry ENABLE+FORCE + policies + app-role
  grants/revokes in the creating migration; policied-table count,
  probe schema list, create-app-role.sql and PostgresSecurity pins
  updated in this same change -->
- Apply order: <!-- schema before code (startup refuses pending
  migrations outside Development); owner-applied, never auto-migrated
  in production -->
- Data risk: <!-- destructive/backfill semantics, legacy-row handling,
  what happens if apply is interrupted halfway -->

## Compatibility and release

- [ ] API change is additive-only, or the deprecation window (one full
      release, FE no longer reading the old shape) is named here:
- [ ] FE/BE pair impact: <!-- old tab + new BE, new FE + old BE;
      X-App-Release minimum needs raising? (default: no) -->
- [ ] New user-visible behaviour ships dark behind a feature flag, or
      why it does not need one:
- [ ] Owner acts required before/with deploy (migration apply, plan
      values, config, secrets) are listed here, not buried:
