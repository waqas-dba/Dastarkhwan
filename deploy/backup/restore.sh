#!/usr/bin/env bash
# Dastarkhwan restore — database + media from one backup set produced by
# backup.sh. See deploy/backup/README.md and DEPLOYMENT.md §6/§7.
#
# Restoring OVERWRITES the target database and media root. It therefore
# refuses to run without an explicit confirmation naming the target
# database, and takes a safety backup of the current state first
# (unless --skip-safety-backup is given for a drill into an empty
# target). Project Owner approval + positively identified target are
# house rules for production restores.
#
# Usage:
#   RESTORE_CONFIRM=dastarkhwan_db deploy/backup/restore.sh <set.tar[.enc]>
#   BACKUP_MODE=direct PGHOST=… MEDIA_DIR=… RESTORE_CONFIRM=<db> \
#     deploy/backup/restore.sh <set.tar[.enc]> [--skip-safety-backup]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

MODE="${BACKUP_MODE:-compose}"
MEDIA_DIR="${MEDIA_DIR:-/app/media}"          # direct mode only
COMPOSE_FILE="${COMPOSE_FILE:-$REPO_ROOT/docker-compose.yml}"
TARGET_DB="${PGDATABASE:-dastarkhwan_db}"
[ "$MODE" = "compose" ] && TARGET_DB="dastarkhwan_db"

ARCHIVE="${1:-}"
SKIP_SAFETY=0
[ "${2:-}" = "--skip-safety-backup" ] && SKIP_SAFETY=1

log() { echo "[$(date -u +%FT%TZ)] $*"; }
fail() { log "RESTORE FAILED: $*"; exit 1; }

[ -n "$ARCHIVE" ] && [ -f "$ARCHIVE" ] || fail "usage: restore.sh <backup-set.tar[.enc]> [--skip-safety-backup]"
[ "${RESTORE_CONFIRM:-}" = "$TARGET_DB" ] \
  || fail "refusing: set RESTORE_CONFIRM=$TARGET_DB to confirm overwriting that database (mode=$MODE)"


# FA-DB-05 fresh-cluster restore: psql against the target, either mode.
psql_target() {
  if [ "$MODE" = "compose" ]; then
    docker compose -f "$COMPOSE_FILE" exec -T db psql -U dastarkhwan -d dastarkhwan_db -v ON_ERROR_STOP=1 "$@"
  else
    psql -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
      -U "${PGUSER:-dastarkhwan}" -d "$TARGET_DB" -v ON_ERROR_STOP=1 "$@"
  fi
}
WEB_STOPPED=0
fail_state() {
  if [ "$WEB_STOPPED" -eq 1 ]; then
    fail "$1 — FAILURE STATE: web is LEFT STOPPED and the database may be partially restored. Do not start web against it; fix the cause and re-run this restore (it is idempotent: --clean --if-exists), or restore the safety backup."
  else
    fail "$1 — nothing was overwritten (failure before the restore step)."
  fi
}

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

# --- 1. Decrypt (if needed) + unpack + verify checksums ---
SET_TAR="$WORK_DIR/set.tar"
case "$ARCHIVE" in
  *.enc)
    [ -n "${BACKUP_ENCRYPTION_PASSPHRASE_FILE:-}" ] \
      || fail "archive is encrypted: set BACKUP_ENCRYPTION_PASSPHRASE_FILE"
    openssl enc -d -aes-256-cbc -pbkdf2 \
      -in "$ARCHIVE" -out "$SET_TAR" \
      -pass "file:$BACKUP_ENCRYPTION_PASSPHRASE_FILE" \
      || fail "decryption failed (wrong passphrase?)"
    ;;
  *) cp "$ARCHIVE" "$SET_TAR" ;;
esac
tar xf "$SET_TAR" -C "$WORK_DIR" || fail "unpacking backup set failed"
SET_DIR="$(find "$WORK_DIR" -mindepth 1 -maxdepth 1 -type d -name 'dastarkhwan-*' | head -n1)"
[ -n "$SET_DIR" ] || fail "backup set directory not found in archive"
log "Restoring set: $(basename "$SET_DIR")"
cat "$SET_DIR/manifest.txt" 2>/dev/null | sed 's/^/  /' || true
(cd "$SET_DIR" && sha256sum -c SHA256SUMS) || fail "checksum verification failed — do not restore this set"
pg_restore --list "$SET_DIR/database.dump" >/dev/null \
  || fail "database dump is not a readable pg_restore archive"
tar tzf "$SET_DIR/media.tar.gz" >/dev/null || fail "media archive is unreadable"

# --- 2. Safety backup of the current state ---
if [ "$SKIP_SAFETY" -eq 0 ]; then
  log "Taking safety backup of current state first…"
  BACKUP_DIR="${BACKUP_DIR:-$REPO_ROOT/backups}" \
    bash "$SCRIPT_DIR/backup.sh" || fail "safety backup failed; restore aborted"
else
  log "WARNING: safety backup skipped (--skip-safety-backup; drill/empty target only)"
fi

# --- 2b. Fresh-cluster preflight (FA-DB-05) ---
# A dump taken post-RLS-activation carries ACLs for dastarkhwan_app;
# on a fresh cluster that role does not exist and pg_restore used to
# abort mid-restore, leaving web stopped over a half-restored DB.
# Preflight BEFORE stopping web or touching data: ensure the role
# exists (created NOLOGIN if absent — no password is invented here;
# the operator sets LOGIN+password via docs/database/sql/
# create-app-role.sql before RLS activation). If the restoring user
# cannot create it, abort now with nothing overwritten. The restore
# itself also runs --no-privileges and re-grants explicitly below, so
# old backup sets (dumped with ACLs) restore cleanly too.
APP_ROLE_STATE="$(psql_target -Atc "SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname='dastarkhwan_app') THEN 'present' ELSE 'absent' END" 2>/dev/null || echo unreachable)"
[ "$APP_ROLE_STATE" != "unreachable" ] || fail_state "cannot reach target database $TARGET_DB for the app-role preflight"
if [ "$APP_ROLE_STATE" = "absent" ]; then
  log "dastarkhwan_app role absent (fresh cluster): creating it NOLOGIN so grants have a target…"
  psql_target -qc "CREATE ROLE dastarkhwan_app NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS" \
    || fail_state "cannot create dastarkhwan_app (restoring user lacks CREATEROLE?) — create it first via docs/database/sql/create-app-role.sql, then re-run"
  log "WARNING: dastarkhwan_app created NOLOGIN with no password. Before RLS activation run docs/database/sql/create-app-role.sql to set LOGIN + password."
fi

# --- 3. Restore database ---
# --clean --if-exists: drop existing objects first, idempotently.
# --no-owner --no-privileges: objects end up owned by the restoring
# role and no dump ACL is replayed (FA-DB-05); least-privilege grants
# for dastarkhwan_app are re-applied explicitly in step 3b, mirroring
# docs/database/sql/create-app-role.sql.
log "Restoring database $TARGET_DB (mode=$MODE)…"
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" stop web || true
  WEB_STOPPED=1
  docker compose -f "$COMPOSE_FILE" exec -T db \
    pg_restore -U dastarkhwan -d dastarkhwan_db --clean --if-exists --no-owner --no-privileges \
    < "$SET_DIR/database.dump" || fail_state "pg_restore (compose) failed"
else
  pg_restore -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
    -U "${PGUSER:-dastarkhwan}" -d "$TARGET_DB" --clean --if-exists --no-owner --no-privileges \
    "$SET_DIR/database.dump" || fail_state "pg_restore (direct) failed"
fi

# --- 3b. Re-grant least-privilege runtime access (FA-DB-05) ---
log "Re-granting dastarkhwan_app least-privilege access…"
psql_target -q <<'SQL' || fail_state "re-granting dastarkhwan_app access failed"
GRANT USAGE ON SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications TO dastarkhwan_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications TO dastarkhwan_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications TO dastarkhwan_app;
DO $$
DECLARE t text;
BEGIN
  -- Append-only / read-only tightening, mirroring create-app-role.sql;
  -- skipped for tables a given backup predates.
  FOREACH t IN ARRAY ARRAY[
    'identity."Identity_AuditLogs"','tenant."TENANT_AuditEntries"','access."ACCESS_AuditEntries"',
    'subscription."SUB_AuditLogs"','store."STO_StoreAuditLogs"','catalog."CAT_AuditLogs"',
    'orders."ORD_OrderStatusHistory"','orders."ORD_OrderPayments"','delivery."DEL_DeliveryAuditLogs"',
    'payments."PAY_PaymentsAuditLogs"','payments."PAY_CodPaymentHistory"','orders."ORD_DataErasureLogs"',
    'printing."PRN_PrintingAuditLogs"','flags."FLG_AuditLogs"']
  LOOP
    IF to_regclass(t) IS NOT NULL THEN
      EXECUTE format('REVOKE UPDATE, DELETE ON %s FROM dastarkhwan_app', t);
    END IF;
  END LOOP;
  FOREACH t IN ARRAY ARRAY['delivery."DEL_DeliveryHistory"','delivery."DEL_DeliveryAssignmentHistory"',
    'store."STO_CustomerPolicyVersions"']
  LOOP
    IF to_regclass(t) IS NOT NULL THEN
      EXECUTE format('REVOKE UPDATE ON %s FROM dastarkhwan_app', t);
    END IF;
  END LOOP;
  FOREACH t IN ARRAY ARRAY[
    'identity."__IdentityMigrationsHistory"','tenant."__TenantMigrationsHistory"',
    'access."__AccessMigrationsHistory"','subscription."__SubscriptionMigrationsHistory"',
    'store."__StoreMigrationsHistory"','catalog."__CatalogMigrationsHistory"',
    'orders."__OrdersMigrationsHistory"','delivery."__DeliveryMigrationsHistory"',
    'payments."__PaymentsMigrationsHistory"','printing."__PrintingMigrationsHistory"','flags."__FeatureFlagsMigrationsHistory"','notifications."__NotificationsMigrationsHistory"']
  LOOP
    IF to_regclass(t) IS NOT NULL THEN
      EXECUTE format('REVOKE INSERT, UPDATE, DELETE ON %s FROM dastarkhwan_app', t);
    END IF;
  END LOOP;
  FOREACH t IN ARRAY ARRAY['subscription."SUB_Plans"','subscription."SUB_PlanVersions"','flags."FLG_Features"']
  LOOP
    IF to_regclass(t) IS NOT NULL THEN
      EXECUTE format('REVOKE DELETE ON %s FROM dastarkhwan_app', t);
    END IF;
  END LOOP;
END
$$;
SQL

# --- 4. Restore media (replace, so deleted files do not resurrect) ---
log "Restoring media…"
if [ "$MODE" = "compose" ]; then
  # web is stopped; a one-off container with the same volumes does the
  # extraction so the volume layout matches exactly.
  docker compose -f "$COMPOSE_FILE" run --rm --no-deps \
    --entrypoint sh web -c 'rm -rf /app/media/* /app/media/.[!.]* 2>/dev/null; tar xzf - -C /app' \
    < "$SET_DIR/media.tar.gz" || fail_state "media restore (compose) failed"
else
  [ -n "$MEDIA_DIR" ] && [ "$MEDIA_DIR" != "/" ] || fail "unsafe MEDIA_DIR"
  mkdir -p "$MEDIA_DIR"
  find "$MEDIA_DIR" -mindepth 1 -delete
  # The tar root is the source media dir's basename, which need not
  # equal the target's (drill into /tmp/drill-media): extract to a
  # scratch dir and move the single root's CONTENTS into MEDIA_DIR.
  MEDIA_TMP="$(mktemp -d)"
  tar xzf "$SET_DIR/media.tar.gz" -C "$MEDIA_TMP" \
    || fail_state "media restore (direct) failed"
  MEDIA_ROOT="$(find "$MEDIA_TMP" -mindepth 1 -maxdepth 1 -type d | head -n1)"
  [ -n "$MEDIA_ROOT" ] || fail_state "media archive has no root directory"
  cp -a "$MEDIA_ROOT"/. "$MEDIA_DIR"/ || fail_state "media restore (direct) failed"
  rm -rf "$MEDIA_TMP"
fi

# --- 5. Verification (asserted, FA-DB-05 — not merely printed) ---
log "Verifying restore…"
SCHEMAS="$(psql_target -Atc "SELECT count(DISTINCT schemaname) FROM pg_tables WHERE schemaname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications')")" \
  || fail_state "post-restore schema check could not run"
POLICIED="$(psql_target -Atc "SELECT count(DISTINCT schemaname || '.' || tablename) FROM pg_policies WHERE schemaname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications')")" \
  || fail_state "post-restore policy check could not run"
TABLES="$(psql_target -Atc "SELECT count(*) FROM pg_tables WHERE schemaname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications')")" \
  || fail_state "post-restore table check could not run"
log "Restored: schemas=$SCHEMAS/12 tables=$TABLES policied_tables=$POLICIED"
[ "$SCHEMAS" = "12" ] || fail_state "expected 12 module schemas after restore, found $SCHEMAS"
[ "$TABLES" -gt 0 ] 2>/dev/null || fail_state "no module tables after restore"
[ "$POLICIED" -ge 88 ] 2>/dev/null || fail_state "expected at least 88 RLS-policied tables after restore, found $POLICIED (backup predates the policy migrations?)"
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" up -d web || fail_state "verification passed but web could not be restarted"
  WEB_STOPPED=0
  log "Web restarted. Verify: curl -fsS https://\$APP_HOST/health/ready (via Caddy) and sign in as tenant + platform admin."
else
  log "Media files restored: $(find "$MEDIA_DIR" -type f | wc -l)"
fi
log "Restore succeeded: $(basename "$SET_DIR")"
log "Reminder: secrets (.env) are NOT in the backup set. A restore without the matching TOTP_ENCRYPTION_KEY loses platform MFA; keep .env in the secrets manager."
