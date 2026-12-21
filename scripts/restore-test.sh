#!/usr/bin/env bash
# Dastarkhwan automated restore test (CTO-05) — proves a backup set
# actually restores, on a schedule, without touching production.
#
#   scripts/restore-test.sh [set.tar[.enc]]     # default: newest daily
#   scripts/restore-test.sh --dry-run           # verify set + plan only
#
# What it does:
#   1. Picks the newest set in $BACKUP_DIR/daily (or the argument),
#      decrypts if .enc, unpacks to a temp dir, verifies SHA256SUMS,
#      the manifest, pg_restore --list readability and the media
#      archive listing.
#   2. Restores the dump into a SCRATCH database and the media into a
#      scratch directory. The scratch DB name must match
#      dastarkhwan_restore_test[_suffix] — any other target (above all
#      the production dastarkhwan_db) is refused before anything runs.
#      The scratch DB is dropped afterwards unless
#      RESTORE_TEST_KEEP_DB=1.
#   3. Integrity checks on the restored copy: all twelve module schemas
#      present with tables; every module's EF migrations-history table
#      present with >= 1 applied migration; exact per-schema row
#      counts recorded; media file count matches the manifest and
#      every extracted file is readable. Unvalidated constraints and
#      RLS policy counts are reported (warnings, not failures — RLS
#      activation is a separate owner act).
#   4. Records the result (one line per run) in
#      $BACKUP_DIR/restore-test-results.log and, on success,
#      $BACKUP_DIR/last-restore-test-success.txt. Failure alerts via
#      scripts/backup-alert.sh (email/webhook/command hook).
#
# Modes (same convention as backup.sh/restore.sh):
#   BACKUP_MODE=direct   (default here) PGHOST/PGPORT/PGUSER +
#                        PGPASSWORD or ~/.pgpass; the role needs
#                        CREATEDB on that server (scratch DB only).
#   BACKUP_MODE=compose  scratch DB inside the stack's db container;
#                        media still extracted to a host temp dir.
#                        NOTE: this loads the production DB *server*
#                        (not the production database) — schedule it
#                        off-peak, or point direct mode at a spare
#                        PostgreSQL for full isolation.
#
# This script never writes to the production database or media root,
# never changes roles/grants, and holds no secrets: the encryption
# passphrase comes from BACKUP_ENCRYPTION_PASSPHRASE_FILE, DB and SMTP
# credentials from the environment (backup.env, 0600, outside git).
#
# Exit: 0 pass · 2 verification failed · 1 usage/safety refusal.
# Runbook: docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
BACKUP_DIR="${BACKUP_DIR:-$REPO_ROOT/backups}"
MODE="${BACKUP_MODE:-direct}"
SCRATCH_DB="${RESTORE_TEST_DB:-dastarkhwan_restore_test}"
COMPOSE_FILE="${COMPOSE_FILE:-$REPO_ROOT/docker-compose.yml}"
RESULT_LOG="${RESTORE_TEST_RESULT_LOG:-$BACKUP_DIR/restore-test-results.log}"
TIMEOUT_SECONDS="${RESTORE_TEST_TIMEOUT_SECONDS:-1800}"
SCHEMAS="identity tenant access subscription delivery printing store catalog orders payments flags notifications"

DRY_RUN=0; ARCHIVE=""
for arg in "$@"; do
  case "$arg" in
    --dry-run) DRY_RUN=1 ;;
    -h|--help) sed -n '2,46p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    -*) echo "unknown argument: $arg (see --help)" >&2; exit 1 ;;
    *) [ -z "$ARCHIVE" ] || { echo "only one backup set may be given" >&2; exit 1; }
       ARCHIVE="$arg" ;;
  esac
done

log() { echo "[$(date -u +%FT%TZ)] $*"; }

record() { # result detail
  mkdir -p "$(dirname "$RESULT_LOG")" 2>/dev/null || return 0
  printf '%s result=%s set=%s scratch_db=%s mode=%s detail=%s\n' \
    "$(date -u +%FT%TZ)" "$1" "${SET_NAME:-unknown}" "$SCRATCH_DB" "$MODE" "$2" \
    >> "$RESULT_LOG" 2>/dev/null || true
}

WORK_DIR=""
DB_CREATED=0
cleanup() {
  if [ "$DB_CREATED" -eq 1 ] && [ "${RESTORE_TEST_KEEP_DB:-0}" != "1" ]; then
    psql_admin -qc "DROP DATABASE IF EXISTS \"$SCRATCH_DB\" WITH (FORCE)" >/dev/null 2>&1 \
      || log "WARNING: could not drop scratch database $SCRATCH_DB — drop it manually."
  elif [ "$DB_CREATED" -eq 1 ]; then
    log "Keeping scratch database $SCRATCH_DB (RESTORE_TEST_KEEP_DB=1) — drop it when done inspecting."
  fi
  [ -n "$WORK_DIR" ] && rm -rf "$WORK_DIR"
}
trap cleanup EXIT

fail() { # verification failure: record + alert + exit 2
  log "RESTORE TEST FAILED: $*"
  record "FAIL" "$*"
  bash "$SCRIPT_DIR/backup-alert.sh" "Restore test FAILED" \
    "Reason: $*
Set: ${ARCHIVE:-unknown}
Scratch DB: $SCRATCH_DB (mode=$MODE) — production was not touched.
A backup that does not restore is not a backup: treat as P1, keep the set, and follow docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md before the next backup overwrites retention." \
    || log "WARNING: alert could not be delivered (see above)."
  exit 2
}
refuse() { log "RESTORE TEST REFUSED: $*"; exit 1; }

# --- Safety: scratch target can never be a real database. ---
case "$SCRATCH_DB" in
  dastarkhwan_restore_test|dastarkhwan_restore_test_[a-z0-9_]*) ;;
  *) refuse "RESTORE_TEST_DB='$SCRATCH_DB' is not a scratch name. It must be dastarkhwan_restore_test or dastarkhwan_restore_test_<suffix> (lowercase/digits/underscore). Production and staging databases are refused by construction." ;;
esac
case "$MODE" in direct|compose) ;; *) refuse "unknown BACKUP_MODE '$MODE' (direct|compose)" ;; esac

# --- DB helpers (admin = postgres db; scratch = restored copy). ---
psql_admin() {
  if [ "$MODE" = "compose" ]; then
    docker compose -f "$COMPOSE_FILE" exec -T db psql -U dastarkhwan -d postgres "$@"
  else
    psql -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
      -U "${PGUSER:-dastarkhwan}" -d postgres "$@"
  fi
}
psql_scratch() {
  if [ "$MODE" = "compose" ]; then
    docker compose -f "$COMPOSE_FILE" exec -T db psql -U dastarkhwan -d "$SCRATCH_DB" "$@"
  else
    psql -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
      -U "${PGUSER:-dastarkhwan}" -d "$SCRATCH_DB" "$@"
  fi
}
run_timed() { # long commands get a ceiling so a hung drill alerts instead of hanging forever
  if command -v timeout >/dev/null 2>&1; then timeout "$TIMEOUT_SECONDS" "$@"; else "$@"; fi
}

# --- 1. Select + unpack + verify the set (no DB touched yet). ---
if [ -z "$ARCHIVE" ]; then
  # shellcheck disable=SC2012
  ARCHIVE="$(ls -1t "$BACKUP_DIR/daily"/dastarkhwan-*.tar "$BACKUP_DIR/daily"/dastarkhwan-*.tar.enc 2>/dev/null | head -n1)"
  [ -n "$ARCHIVE" ] || fail "no backup set found in $BACKUP_DIR/daily (run backup.sh first, or pass a set path)"
fi
[ -f "$ARCHIVE" ] || refuse "backup set not found: $ARCHIVE"
log "Restore test: set=$ARCHIVE mode=$MODE scratch_db=$SCRATCH_DB dry_run=$DRY_RUN"

WORK_DIR="$(mktemp -d)"
SET_TAR="$WORK_DIR/set.tar"
case "$ARCHIVE" in
  *.enc)
    [ -n "${BACKUP_ENCRYPTION_PASSPHRASE_FILE:-}" ] \
      || fail "set is encrypted but BACKUP_ENCRYPTION_PASSPHRASE_FILE is not set"
    openssl enc -d -aes-256-cbc -pbkdf2 -in "$ARCHIVE" -out "$SET_TAR" \
      -pass "file:$BACKUP_ENCRYPTION_PASSPHRASE_FILE" \
      || fail "decryption failed (wrong passphrase file?)"
    ;;
  *) cp "$ARCHIVE" "$SET_TAR" ;;
esac
tar xf "$SET_TAR" -C "$WORK_DIR" || fail "unpacking backup set failed"
SET_DIR="$(find "$WORK_DIR" -mindepth 1 -maxdepth 1 -type d -name 'dastarkhwan-*' | head -n1)"
[ -n "$SET_DIR" ] || fail "backup set directory not found in archive"
SET_NAME="$(basename "$SET_DIR")"
[ -f "$SET_DIR/manifest.txt" ] && sed 's/^/  manifest: /' "$SET_DIR/manifest.txt"
(cd "$SET_DIR" && sha256sum -c SHA256SUMS >/dev/null) \
  || fail "checksum verification failed for $SET_NAME — do not trust this set"
log "Checksums OK: $SET_NAME"

command -v pg_restore >/dev/null 2>&1 \
  || refuse "pg_restore not on PATH (install postgresql-client matching the server major version)"
pg_restore --list "$SET_DIR/database.dump" > "$WORK_DIR/database.list" \
  || fail "database.dump is not a readable pg_restore archive"
grep -q "TABLE DATA" "$WORK_DIR/database.list" \
  || fail "database.dump contains no TABLE DATA entries (empty database backed up?)"
tar tzf "$SET_DIR/media.tar.gz" > "$WORK_DIR/media.list" \
  || fail "media.tar.gz is unreadable"
MANIFEST_MEDIA_FILES="$(sed -n 's/^media_files=//p' "$SET_DIR/manifest.txt" 2>/dev/null | head -n1)"
LISTED_MEDIA_FILES="$(grep -vc '/$' "$WORK_DIR/media.list" || true)"
log "Dump readable ($(grep -c 'TABLE DATA' "$WORK_DIR/database.list") table-data entries); media archive lists $LISTED_MEDIA_FILES file(s), manifest says ${MANIFEST_MEDIA_FILES:-unknown}."

# Media into scratch dir + count/readability check (also in dry-run:
# it proves the archive extracts, which a listing alone does not).
mkdir -p "$WORK_DIR/media-extract"
tar xzf "$SET_DIR/media.tar.gz" -C "$WORK_DIR/media-extract" \
  || fail "media archive extraction failed"
EXTRACTED_MEDIA_FILES="$(find "$WORK_DIR/media-extract" -type f | wc -l | tr -d ' ')"
[ "$EXTRACTED_MEDIA_FILES" = "$LISTED_MEDIA_FILES" ] \
  || fail "media extraction produced $EXTRACTED_MEDIA_FILES file(s) but the archive lists $LISTED_MEDIA_FILES"
if [ -n "$MANIFEST_MEDIA_FILES" ] && [ "$EXTRACTED_MEDIA_FILES" != "$MANIFEST_MEDIA_FILES" ]; then
  fail "media file count $EXTRACTED_MEDIA_FILES does not match manifest media_files=$MANIFEST_MEDIA_FILES"
fi
UNREADABLE="$(find "$WORK_DIR/media-extract" -type f ! -readable | head -n1)"
[ -z "$UNREADABLE" ] || fail "extracted media file is unreadable: $UNREADABLE"
log "Media OK: $EXTRACTED_MEDIA_FILES file(s) extracted to scratch and readable."

if [ "$DRY_RUN" -eq 1 ]; then
  log "DRY-RUN PASS: set verified (checksums, dump listing, media extraction). Would now: drop/create scratch DB $SCRATCH_DB (mode=$MODE), pg_restore --no-owner --no-privileges, run schema/history/row-count checks, drop scratch DB, record result. No database was contacted."
  record "DRY-RUN-PASS" "set verified; no DB contacted"
  exit 0
fi

# --- 2. Restore into the scratch database. ---
command -v psql >/dev/null 2>&1 || [ "$MODE" = "compose" ] \
  || refuse "psql not on PATH (install postgresql-client)"
psql_admin -Atqc "SELECT 1" >/dev/null 2>&1 \
  || fail "cannot connect to PostgreSQL admin database (mode=$MODE; check PGHOST/PGPORT/PGUSER/PGPASSWORD or the compose db service)"
psql_admin -qc "DROP DATABASE IF EXISTS \"$SCRATCH_DB\" WITH (FORCE)" \
  || fail "could not drop previous scratch database $SCRATCH_DB"
psql_admin -qc "CREATE DATABASE \"$SCRATCH_DB\"" \
  || fail "could not create scratch database $SCRATCH_DB (role needs CREATEDB)"
DB_CREATED=1
log "Restoring into scratch database $SCRATCH_DB…"
if [ "$MODE" = "compose" ]; then
  run_timed docker compose -f "$COMPOSE_FILE" exec -T db \
    pg_restore -U dastarkhwan -d "$SCRATCH_DB" --no-owner --no-privileges --exit-on-error \
    < "$SET_DIR/database.dump" > "$WORK_DIR/pg_restore.log" 2>&1 \
    || { tail -n 20 "$WORK_DIR/pg_restore.log" >&2; fail "pg_restore into scratch DB failed (last log lines above)"; }
else
  run_timed pg_restore -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
    -U "${PGUSER:-dastarkhwan}" -d "$SCRATCH_DB" \
    --no-owner --no-privileges --exit-on-error \
    "$SET_DIR/database.dump" > "$WORK_DIR/pg_restore.log" 2>&1 \
    || { tail -n 20 "$WORK_DIR/pg_restore.log" >&2; fail "pg_restore into scratch DB failed (last log lines above)"; }
fi
log "pg_restore completed without errors."

# --- 3. Integrity checks on the restored copy. ---
# 3a. Twelve module schemas, each with tables.
SCHEMA_REPORT="$(psql_scratch -Atqc "
  SELECT schemaname || '=' || count(*) FROM pg_tables
  WHERE schemaname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications')
  GROUP BY schemaname ORDER BY schemaname;")" \
  || fail "post-restore schema query failed"
log "Tables per schema: $(echo "$SCHEMA_REPORT" | tr '\n' ' ')"
for schema in $SCHEMAS; do
  echo "$SCHEMA_REPORT" | grep -q "^$schema=[1-9]" \
    || fail "schema '$schema' missing or has no tables in restored copy"
done

# 3b. Every module's EF migrations history present with >= 1 row —
# proves the dump carries the migrated schema, not an empty shell.
for pair in "identity __IdentityMigrationsHistory" "tenant __TenantMigrationsHistory" \
            "access __AccessMigrationsHistory" "subscription __SubscriptionMigrationsHistory" \
            "delivery __DeliveryMigrationsHistory" "store __StoreMigrationsHistory" \
            "catalog __CatalogMigrationsHistory" "orders __OrdersMigrationsHistory" \
            "payments __PaymentsMigrationsHistory" "printing __PrintingMigrationsHistory" \
            "flags __FeatureFlagsMigrationsHistory" \
            "notifications __NotificationsMigrationsHistory"; do
  set -- $pair
  COUNT="$(psql_scratch -Atqc "SELECT count(*) FROM \"$1\".\"$2\";" 2>/dev/null)" \
    || fail "migrations history $1.$2 missing/unreadable in restored copy"
  [ "$COUNT" -ge 1 ] 2>/dev/null \
    || fail "migrations history $1.$2 has $COUNT rows — schema was never migrated in this backup"
  log "History $1.$2: $COUNT migration(s) applied."
done

# 3c. Exact row counts per schema (recorded, so drill-to-drill drift
# is visible; a floor can be enforced via RESTORE_TEST_MIN_TOTAL_ROWS).
COUNT_QUERY="$(psql_scratch -Atqc "
  SELECT string_agg(
    format('SELECT %L AS schema, count(*) AS rows FROM %I.%I', schemaname, schemaname, tablename),
    ' UNION ALL ')
  FROM pg_tables
  WHERE schemaname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications');")" \
  || fail "row-count query generation failed"
ROW_REPORT="$(psql_scratch -Atqc "
  SELECT schema || '=' || sum(rows) FROM ($COUNT_QUERY) c GROUP BY schema ORDER BY schema;")" \
  || fail "row-count query failed"
TOTAL_ROWS="$(echo "$ROW_REPORT" | awk -F= '{s += $2} END {print s + 0}')"
log "Rows per schema: $(echo "$ROW_REPORT" | tr '\n' ' ') total=$TOTAL_ROWS"
MIN_ROWS="${RESTORE_TEST_MIN_TOTAL_ROWS:-0}"
[ "$TOTAL_ROWS" -ge "$MIN_ROWS" ] 2>/dev/null \
  || fail "restored total rows $TOTAL_ROWS below RESTORE_TEST_MIN_TOTAL_ROWS=$MIN_ROWS"
[ "$TOTAL_ROWS" -gt 0 ] || log "WARNING: restored database has zero rows in module schemas (pre-launch/empty backup?) — set RESTORE_TEST_MIN_TOTAL_ROWS once live data exists."

# 3d. Reported, not failed: unvalidated constraints, RLS policies.
UNVALIDATED="$(psql_scratch -Atqc "SELECT count(*) FROM pg_constraint WHERE NOT convalidated;" 2>/dev/null || echo unknown)"
RLS_POLICIES="$(psql_scratch -Atqc "SELECT count(*) FROM pg_policies;" 2>/dev/null || echo unknown)"
log "Unvalidated constraints: $UNVALIDATED; RLS policies present: $RLS_POLICIES (activation state is an owner act, DEPLOYMENT.md §9)."

# --- 4. Record + report. ---
mkdir -p "$BACKUP_DIR" 2>/dev/null || true
date -u +%FT%TZ > "$BACKUP_DIR/last-restore-test-success.txt" 2>/dev/null || true
DETAIL="schemas=12 total_rows=$TOTAL_ROWS media_files=$EXTRACTED_MEDIA_FILES unvalidated_constraints=$UNVALIDATED rls_policies=$RLS_POLICIES"
record "PASS" "$DETAIL"
log "RESTORE TEST PASSED: $SET_NAME -> $SCRATCH_DB ($DETAIL). Production was not touched."
if [ "${RESTORE_TEST_ALERT_ON_SUCCESS:-0}" = "1" ]; then
  bash "$SCRIPT_DIR/backup-alert.sh" "Restore test passed" \
    "Set $SET_NAME restored into scratch DB $SCRATCH_DB and verified. $DETAIL" || true
fi
exit 0
