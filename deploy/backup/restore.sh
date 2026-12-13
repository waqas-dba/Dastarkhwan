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

# --- 3. Restore database ---
# --clean --if-exists: drop existing objects first, idempotently.
# --no-owner: objects end up owned by the restoring role (the compose
# owner). POST-ACTIVATION (RLS) restores must afterwards re-verify the
# dastarkhwan_app role + grants + policies (DEPLOYMENT.md §6) — this
# script prints the check result below but never changes roles itself.
log "Restoring database $TARGET_DB (mode=$MODE)…"
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" stop web || true
  docker compose -f "$COMPOSE_FILE" exec -T db \
    pg_restore -U dastarkhwan -d dastarkhwan_db --clean --if-exists --no-owner \
    < "$SET_DIR/database.dump" || fail "pg_restore (compose) failed"
else
  pg_restore -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
    -U "${PGUSER:-dastarkhwan}" -d "$TARGET_DB" --clean --if-exists --no-owner \
    "$SET_DIR/database.dump" || fail "pg_restore (direct) failed"
fi

# --- 4. Restore media (replace, so deleted files do not resurrect) ---
log "Restoring media…"
if [ "$MODE" = "compose" ]; then
  # web is stopped; a one-off container with the same volumes does the
  # extraction so the volume layout matches exactly.
  docker compose -f "$COMPOSE_FILE" run --rm --no-deps \
    --entrypoint sh web -c 'rm -rf /app/media/* /app/media/.[!.]* 2>/dev/null; tar xzf - -C /app' \
    < "$SET_DIR/media.tar.gz" || fail "media restore (compose) failed"
else
  [ -n "$MEDIA_DIR" ] && [ "$MEDIA_DIR" != "/" ] || fail "unsafe MEDIA_DIR"
  mkdir -p "$MEDIA_DIR"
  find "$MEDIA_DIR" -mindepth 1 -delete
  tar xzf "$SET_DIR/media.tar.gz" -C "$(dirname "$MEDIA_DIR")" \
    || fail "media restore (direct) failed"
fi

# --- 5. Verification ---
log "Verifying restore…"
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" exec -T db \
    psql -U dastarkhwan -d dastarkhwan_db -Atc \
    "SELECT 'schemas=' || count(DISTINCT schemaname) FROM pg_tables WHERE schemaname IN ('identity','tenant','access','subscription','delivery','store','catalog','orders','payments');" \
    || fail "post-restore schema check failed"
  docker compose -f "$COMPOSE_FILE" exec -T db \
    psql -U dastarkhwan -d dastarkhwan_db -Atc \
    "SELECT 'app_role=' || COALESCE((SELECT rolname FROM pg_roles WHERE rolname='dastarkhwan_app'),'absent');" \
    || true
  docker compose -f "$COMPOSE_FILE" up -d web
  log "Web restarted. Verify: curl -fsS https://\$APP_HOST/health/ready (via Caddy) and sign in as tenant + platform admin."
else
  psql -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
    -U "${PGUSER:-dastarkhwan}" -d "$TARGET_DB" -Atc \
    "SELECT 'tables=' || count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema');" \
    || fail "post-restore check failed"
  log "Media files restored: $(find "$MEDIA_DIR" -type f | wc -l)"
fi
log "Restore succeeded: $(basename "$SET_DIR")"
log "Reminder: secrets (.env) are NOT in the backup set. A restore without the matching TOTP_ENCRYPTION_KEY loses platform MFA; keep .env in the secrets manager."
