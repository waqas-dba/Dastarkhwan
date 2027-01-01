#!/usr/bin/env bash
# Dastarkhwan backup — PostgreSQL (custom format) + uploaded media,
# as ONE timestamped, checksummed set. See deploy/backup/README.md.
#
# Modes:
#   compose (default)  pg_dump inside the db container, media tar streamed
#                      from the web container's volume. No host ports, no
#                      local PostgreSQL install needed.
#   direct             pg_dump against PGHOST/PGPORT/PGUSER/PGDATABASE
#                      (PGPASSWORD via environment or ~/.pgpass) and tar
#                      of $MEDIA_DIR. Used for drills and the sandbox
#                      restore test; also the escape hatch if the stack
#                      itself is down but the database host is reachable.
#
# Configuration is environment-only (deploy/backup/backup.env.example);
# no credential or destination is ever written into this script.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

MODE="${BACKUP_MODE:-compose}"
BACKUP_DIR="${BACKUP_DIR:-$REPO_ROOT/backups}"
KEEP_DAILY="${BACKUP_KEEP_DAILY:-7}"
KEEP_WEEKLY="${BACKUP_KEEP_WEEKLY:-4}"
WEEKLY_DOW="${BACKUP_WEEKLY_DOW:-7}"          # 1=Mon … 7=Sun (date +%u)
MEDIA_DIR="${MEDIA_DIR:-/app/media}"          # direct mode only
COMPOSE_FILE="${COMPOSE_FILE:-$REPO_ROOT/docker-compose.yml}"
LOG_FILE="${BACKUP_LOG_FILE:-$BACKUP_DIR/backup.log}"

mkdir -p "$BACKUP_DIR/daily" "$BACKUP_DIR/weekly"

log() {
  local line="[$(date -u +%FT%TZ)] $*"
  echo "$line"
  echo "$line" >> "$LOG_FILE" 2>/dev/null || true
}

fail() {
  log "BACKUP FAILED: $*"
  if [ -n "${BACKUP_ALERT_WEBHOOK_URL:-}" ]; then
    # Best-effort failure ping (any webhook that accepts a JSON POST;
    # the URL itself may carry a token, so it comes from the
    # environment/backup.env, never from this script).
    curl -fsS -m 10 -H 'Content-Type: application/json' \
      -d "{\"text\":\"Dastarkhwan backup FAILED on $(hostname): $*\"}" \
      "$BACKUP_ALERT_WEBHOOK_URL" >/dev/null 2>&1 || true
  fi
  exit 1
}
trap 'fail "unexpected error at line $LINENO"' ERR

STAMP="$(date +%F-%H%M%S)"
SET_NAME="dastarkhwan-$STAMP"
WORK_DIR="$(mktemp -d "$BACKUP_DIR/.tmp-$SET_NAME.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT
mkdir -p "$WORK_DIR/$SET_NAME"

log "Backup started: mode=$MODE set=$SET_NAME"

# --- 1. Database dump (custom format: compressed, selective restore) ---
# FA-DB-05: --no-privileges so the dump carries no ACLs referencing
# dastarkhwan_app (absent on a fresh cluster, where those GRANTs abort
# pg_restore mid-restore). restore.sh re-grants least-privilege access
# after restoring; ownership is likewise normalised there (--no-owner).
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" exec -T db \
    pg_dump -U dastarkhwan -d dastarkhwan_db -Fc --no-privileges \
    > "$WORK_DIR/$SET_NAME/database.dump" \
    || fail "pg_dump (compose) failed"
elif [ "$MODE" = "direct" ]; then
  pg_dump -h "${PGHOST:-localhost}" -p "${PGPORT:-5432}" \
    -U "${PGUSER:-dastarkhwan}" -d "${PGDATABASE:-dastarkhwan_db}" -Fc --no-privileges \
    > "$WORK_DIR/$SET_NAME/database.dump" \
    || fail "pg_dump (direct) failed"
else
  fail "unknown BACKUP_MODE '$MODE' (compose|direct)"
fi
[ -s "$WORK_DIR/$SET_NAME/database.dump" ] || fail "database dump is empty"

# Verify the archive is readable BEFORE calling this a backup.
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" exec -T db pg_restore --list \
    < "$WORK_DIR/$SET_NAME/database.dump" > "$WORK_DIR/$SET_NAME/database.list" \
    || fail "pg_restore --list verification failed"
else
  pg_restore --list "$WORK_DIR/$SET_NAME/database.dump" \
    > "$WORK_DIR/$SET_NAME/database.list" \
    || fail "pg_restore --list verification failed"
fi
grep -q "TABLE DATA" "$WORK_DIR/$SET_NAME/database.list" \
  || log "WARNING: dump contains no TABLE DATA entries (empty database?)"

# --- 2. Media (logos, menu photos, payment proofs + .purpose/.meta.json sidecars) ---
# The tar root is the media directory itself, so restore extracts the
# same {tenantScope}/{guid}.{ext} layout the URLs reference.
if [ "$MODE" = "compose" ]; then
  docker compose -f "$COMPOSE_FILE" exec -T web \
    tar czf - -C /app media \
    > "$WORK_DIR/$SET_NAME/media.tar.gz" \
    || fail "media tar (compose) failed"
else
  [ -d "$MEDIA_DIR" ] || fail "MEDIA_DIR '$MEDIA_DIR' does not exist"
  tar czf "$WORK_DIR/$SET_NAME/media.tar.gz" \
    -C "$(dirname "$MEDIA_DIR")" "$(basename "$MEDIA_DIR")" \
    || fail "media tar (direct) failed"
fi
tar tzf "$WORK_DIR/$SET_NAME/media.tar.gz" > "$WORK_DIR/$SET_NAME/media.list" \
  || fail "media archive verification failed"

# --- 3. Manifest + checksums ---
{
  echo "set=$SET_NAME"
  echo "created_utc=$(date -u +%FT%TZ)"
  echo "host=$(hostname)"
  echo "mode=$MODE"
  if git -C "$REPO_ROOT" rev-parse HEAD >/dev/null 2>&1; then
    echo "git_head=$(git -C "$REPO_ROOT" rev-parse HEAD)"
  fi
  echo "database_bytes=$(stat -c%s "$WORK_DIR/$SET_NAME/database.dump")"
  echo "media_bytes=$(stat -c%s "$WORK_DIR/$SET_NAME/media.tar.gz")"
  echo "media_files=$(grep -vc '/$' "$WORK_DIR/$SET_NAME/media.list" || true)"
} > "$WORK_DIR/$SET_NAME/manifest.txt"

(cd "$WORK_DIR/$SET_NAME" && sha256sum database.dump media.tar.gz manifest.txt > SHA256SUMS)

# --- 4. Optional encryption (passphrase file, never a value in git) ---
# Dumps contain password hashes, customer PII and order history; an
# off-host copy should be encrypted. openssl is used because it is
# present on every host that runs this stack; the passphrase lives in a
# 0600 file outside the repo (BACKUP_ENCRYPTION_PASSPHRASE_FILE).
ARCHIVE="$BACKUP_DIR/daily/$SET_NAME.tar"
tar cf "$WORK_DIR/$SET_NAME.tar" -C "$WORK_DIR" "$SET_NAME" \
  || fail "packaging backup set failed"
if [ -n "${BACKUP_ENCRYPTION_PASSPHRASE_FILE:-}" ]; then
  [ -r "$BACKUP_ENCRYPTION_PASSPHRASE_FILE" ] \
    || fail "BACKUP_ENCRYPTION_PASSPHRASE_FILE is not readable"
  openssl enc -aes-256-cbc -pbkdf2 -salt \
    -in "$WORK_DIR/$SET_NAME.tar" -out "$WORK_DIR/$SET_NAME.tar.enc" \
    -pass "file:$BACKUP_ENCRYPTION_PASSPHRASE_FILE" \
    || fail "encryption failed"
  ARCHIVE="$ARCHIVE.enc"
  mv "$WORK_DIR/$SET_NAME.tar.enc" "$ARCHIVE"
else
  mv "$WORK_DIR/$SET_NAME.tar" "$ARCHIVE"
fi
chmod 600 "$ARCHIVE"
log "Backup set written: $ARCHIVE ($(stat -c%s "$ARCHIVE") bytes)"

# --- 5. Weekly snapshot (hardlink when possible: free) ---
if [ "$(date +%u)" = "$WEEKLY_DOW" ]; then
  WEEKLY="$BACKUP_DIR/weekly/$(basename "$ARCHIVE")"
  cp -al "$ARCHIVE" "$WEEKLY" 2>/dev/null || cp -a "$ARCHIVE" "$WEEKLY"
  log "Weekly snapshot: $WEEKLY"
fi

# --- 6. Off-host copy (destination + credentials stay outside git) ---
if [ -n "${BACKUP_OFFHOST_RCLONE_REMOTE:-}" ]; then
  command -v rclone >/dev/null || fail "rclone not installed but BACKUP_OFFHOST_RCLONE_REMOTE is set"
  rclone copy "$ARCHIVE" "$BACKUP_OFFHOST_RCLONE_REMOTE" \
    || fail "off-host copy (rclone) failed"
  log "Off-host copy done: rclone:$BACKUP_OFFHOST_RCLONE_REMOTE"
elif [ -n "${BACKUP_OFFHOST_SCP_TARGET:-}" ]; then
  scp -q "$ARCHIVE" "$BACKUP_OFFHOST_SCP_TARGET" \
    || fail "off-host copy (scp) failed"
  log "Off-host copy done: scp:$BACKUP_OFFHOST_SCP_TARGET"
else
  log "WARNING: no off-host destination configured (BACKUP_OFFHOST_RCLONE_REMOTE / BACKUP_OFFHOST_SCP_TARGET) — this backup exists only on the deployment host."
fi

# --- 7. Retention (count-based: newest N daily / weekly sets) ---
prune() {
  local dir="$1" keep="$2"
  # shellcheck disable=SC2012
  { ls -1t "$dir"/dastarkhwan-*.tar "$dir"/dastarkhwan-*.tar.enc 2>/dev/null || true; } \
    | tail -n "+$((keep + 1))" \
    | while IFS= read -r old; do
        log "Retention: removing $old"
        rm -f "$old"
      done
}
prune "$BACKUP_DIR/daily" "$KEEP_DAILY"
prune "$BACKUP_DIR/weekly" "$KEEP_WEEKLY"

date -u +%FT%TZ > "$BACKUP_DIR/last-success.txt"
trap - ERR
log "Backup succeeded: $SET_NAME"
