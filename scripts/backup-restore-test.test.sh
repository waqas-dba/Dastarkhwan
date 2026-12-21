#!/usr/bin/env bash
# Fixture tests for CTO-05: scripts/backup-alert.sh,
# scripts/backup-freshness-check.sh, scripts/restore-test.sh.
#
#   bash scripts/backup-restore-test.test.sh
#
# Builds a throwaway PostgreSQL cluster (unix socket in a temp dir,
# no TCP, no production contact) with the twelve module schemas +
# migrations-history tables + rows, packages a backup set exactly as
# deploy/backup/backup.sh does, then exercises: real restore into a
# scratch DB, dry-run, encrypted set, checksum tampering, scratch-name
# guard, freshness fresh/stale/missing, forced-failure alert via the
# command hook, the documented cron env-export pattern (set -a
# sourcing of plain assignments, clean environment), go-live gate
# (unencrypted/no-off-host refused, waiver honoured, encrypted+off-host
# passes) and alert dry-run/no-channel.
# If initdb is unavailable the DB-backed cases are skipped and the
# rest still run. Exit 0 = all executed cases passed.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FIX="$(mktemp -d)"
PASS=0; FAIL=0; SKIP=0
PG_STARTED=0

cleanup() {
  if [ "$PG_STARTED" -eq 1 ]; then
    "${PG_RUN[@]}" "$PG_BIN/pg_ctl" -D "$FIX/pgdata" -m immediate stop >/dev/null 2>&1 || true
  fi
  rm -rf "$FIX"
}
trap cleanup EXIT

ok()   { PASS=$((PASS + 1)); echo "ok   - $1"; }
bad()  { FAIL=$((FAIL + 1)); echo "FAIL - $1"; }
skip() { SKIP=$((SKIP + 1)); echo "skip - $1"; }
# expect_exit <wanted> <name> <cmd...>
expect_exit() {
  local wanted="$1" name="$2"; shift 2
  "$@" > "$FIX/last.out" 2>&1; local got=$?
  if [ "$got" -eq "$wanted" ]; then ok "$name (exit $got)";
  else bad "$name (wanted exit $wanted, got $got)"; sed 's/^/       /' "$FIX/last.out" | tail -n 15; fi
}
expect_grep() { # pattern name
  if grep -q "$1" "$FIX/last.out"; then ok "$2"; else bad "$2 (pattern '$1' not in output)"; fi
}

# ---------- Fixture backup set (media + manifest; dump added below) ----------
BACKUP_DIR="$FIX/backups"
mkdir -p "$BACKUP_DIR/daily" "$BACKUP_DIR/weekly" "$FIX/media/tenant-a"
printf 'fake-logo-bytes' > "$FIX/media/tenant-a/logo.png"
printf 'fake-proof-bytes' > "$FIX/media/tenant-a/proof.jpg"
printf 'purpose=logo\n' > "$FIX/media/tenant-a/logo.png.meta"

package_set() { # stamp dumpfile [encrypt]
  local stamp="$1" dump="$2" encrypt="${3:-}"
  local set="dastarkhwan-$stamp" work="$FIX/pkg-$stamp"
  mkdir -p "$work/$set"
  cp "$dump" "$work/$set/database.dump"
  tar czf "$work/$set/media.tar.gz" -C "$FIX" media
  tar tzf "$work/$set/media.tar.gz" > "$work/$set/media.list"
  {
    echo "set=$set"; echo "created_utc=$(date -u +%FT%TZ)"; echo "host=fixture"
    echo "mode=direct"
    echo "database_bytes=$(stat -c %s "$work/$set/database.dump")"
    echo "media_bytes=$(stat -c %s "$work/$set/media.tar.gz")"
    echo "media_files=$(grep -vc '/$' "$work/$set/media.list")"
  } > "$work/$set/manifest.txt"
  (cd "$work/$set" && sha256sum database.dump media.tar.gz manifest.txt > SHA256SUMS)
  tar cf "$work/$set.tar" -C "$work" "$set"
  if [ "$encrypt" = "encrypt" ]; then
    openssl enc -aes-256-cbc -pbkdf2 -salt -in "$work/$set.tar" \
      -out "$BACKUP_DIR/daily/$set.tar.enc" -pass "file:$FIX/passphrase"
    echo "$BACKUP_DIR/daily/$set.tar.enc"
  else
    cp "$work/$set.tar" "$BACKUP_DIR/daily/$set.tar"
    echo "$BACKUP_DIR/daily/$set.tar"
  fi
}
printf 'fixture-passphrase-not-a-secret\n' > "$FIX/passphrase"; chmod 600 "$FIX/passphrase"

# ---------- Throwaway PostgreSQL cluster ----------
PG_BIN=""
if command -v initdb >/dev/null 2>&1; then
  PG_BIN="$(dirname "$(command -v initdb)")"
else
  # Debian/Ubuntu layout: server binaries are not on PATH.
  for candidate in /usr/lib/postgresql/*/bin; do
    [ -x "$candidate/initdb" ] && PG_BIN="$candidate"
  done
fi
HAVE_PG=0
if [ -n "$PG_BIN" ] && command -v pg_dump >/dev/null && command -v psql >/dev/null; then
  PG_RUN=()
  if [ "$(id -u)" -eq 0 ]; then
    # initdb/postgres refuse to run as root.
    if id postgres >/dev/null 2>&1; then PG_RUN=(runuser -u postgres --); fi
  fi
  mkdir -p "$FIX/pgdata" "$FIX/pgsock"
  [ "${#PG_RUN[@]}" -gt 0 ] && chown -R postgres "$FIX"
  if "${PG_RUN[@]}" "$PG_BIN/initdb" -D "$FIX/pgdata" -U dastarkhwan --auth=trust >/dev/null 2>&1 \
     && "${PG_RUN[@]}" "$PG_BIN/pg_ctl" -D "$FIX/pgdata" -l "$FIX/pg.log" \
          -o "-k $FIX/pgsock -c listen_addresses='' -p 55439" start >/dev/null 2>&1; then
    PG_STARTED=1; HAVE_PG=1
    export PGHOST="$FIX/pgsock" PGPORT=55439 PGUSER=dastarkhwan
    psql -d postgres -qc "CREATE DATABASE fixture_source" >/dev/null
    for pair in "identity Identity" "tenant Tenant" "access Access" \
                "subscription Subscription" "delivery Delivery" "store Store" \
                "catalog Catalog" "orders Orders" "payments Payments" "printing Printing" "flags FeatureFlags" "notifications Notifications"; do
      set -- $pair
      psql -d fixture_source -qc "
        CREATE SCHEMA $1;
        CREATE TABLE $1.\"__${2}MigrationsHistory\" (\"MigrationId\" text PRIMARY KEY, \"ProductVersion\" text);
        INSERT INTO $1.\"__${2}MigrationsHistory\" VALUES ('20261217000000_Fixture', '10.0.0');
        CREATE TABLE $1.fixture_rows (id int PRIMARY KEY, label text);
        INSERT INTO $1.fixture_rows VALUES (1, 'a'), (2, 'b');" >/dev/null
    done
    pg_dump -d fixture_source -Fc > "$FIX/database.dump"
  else
    echo "note: could not start fixture PostgreSQL; DB cases will skip"
    [ -f "$FIX/pg.log" ] && tail -n 5 "$FIX/pg.log"
  fi
fi
[ "$HAVE_PG" -eq 1 ] || printf 'not-a-real-dump' > "$FIX/database.dump"

SET_PLAIN="$(package_set 2026-12-17-023000 "$FIX/database.dump")"
date -u +%FT%TZ > "$BACKUP_DIR/last-success.txt"
export BACKUP_DIR BACKUP_MODE=direct

# ---------- Alert hook ----------
expect_exit 3 "alert with no channel configured is undelivered" \
  env -u BACKUP_ALERT_COMMAND -u BACKUP_ALERT_WEBHOOK_URL -u BACKUP_ALERT_EMAIL_TO \
  bash "$SCRIPT_DIR/backup-alert.sh" "subject" "body"
cat > "$FIX/hook.sh" <<'HOOK'
#!/usr/bin/env bash
printf '%s\n%s\n' "$1" "$2" >> "$HOOK_CAPTURE"
HOOK
chmod +x "$FIX/hook.sh"
export HOOK_CAPTURE="$FIX/hook-capture.txt"; : > "$HOOK_CAPTURE"
expect_exit 0 "alert via command hook" \
  env BACKUP_ALERT_COMMAND="$FIX/hook.sh" bash "$SCRIPT_DIR/backup-alert.sh" "hello" "world"
grep -q "hello" "$HOOK_CAPTURE" && ok "hook received subject/body" || bad "hook received subject/body"
expect_exit 0 "alert dry-run sends nothing" \
  env BACKUP_ALERT_DRY_RUN=1 BACKUP_ALERT_EMAIL_TO=owner@example.com SMTP_HOST=smtp.example.com \
  bash "$SCRIPT_DIR/backup-alert.sh" "s" "b"
expect_grep "would send via email" "dry-run names email channel (existing SMTP_* config)"

# ---------- Freshness ----------
expect_exit 0 "fresh backup passes" bash "$SCRIPT_DIR/backup-freshness-check.sh"
expect_grep "Backup fresh" "freshness reports age and set"
STALE_NOW=$(( $(date +%s) + 72 * 3600 ))
expect_exit 2 "stale backup fails" \
  env BACKUP_FRESHNESS_NOW_EPOCH="$STALE_NOW" BACKUP_ALERT_COMMAND="$FIX/hook.sh" \
  bash "$SCRIPT_DIR/backup-freshness-check.sh"
grep -q "freshness check FAILED" "$HOOK_CAPTURE" \
  && ok "stale backup alerted via hook" || bad "stale backup alerted via hook"
expect_exit 2 "forced failure (alert-path test)" \
  env BACKUP_ALERT_COMMAND="$FIX/hook.sh" bash "$SCRIPT_DIR/backup-freshness-check.sh" --force-fail
grep -q "FORCED FAILURE" "$HOOK_CAPTURE" \
  && ok "forced failure alert delivered" || bad "forced failure alert delivered"

# Cron env-export regression (runbook §2): the backup env file holds
# PLAIN assignments, so the documented cron line must source it under
# set -a or the child script sees none of them. Run the exact pattern
# in a clean environment (env -i, POSIX sh like cron): the freshness
# pass proves BACKUP_DIR was exported (the default repo/backups has no
# last-success.txt), and --force-fail proves BACKUP_ALERT_COMMAND was.
cat > "$FIX/backup.env" <<EOF
BACKUP_DIR=$BACKUP_DIR
BACKUP_ALERT_COMMAND=$FIX/hook.sh
HOOK_CAPTURE=$HOOK_CAPTURE
EOF
: > "$HOOK_CAPTURE"
expect_exit 0 "cron pattern (set -a sourcing) exports env file to freshness check" \
  env -i PATH="$PATH" HOME="$FIX" sh -c \
  'set -a; . "$1" && set +a && bash "$2"' sh "$FIX/backup.env" \
  "$SCRIPT_DIR/backup-freshness-check.sh"
expect_exit 2 "cron pattern (set -a sourcing) exports alert hook" \
  env -i PATH="$PATH" HOME="$FIX" sh -c \
  'set -a; . "$1" && set +a && bash "$2" --force-fail' sh "$FIX/backup.env" \
  "$SCRIPT_DIR/backup-freshness-check.sh"
grep -q "FORCED FAILURE" "$HOOK_CAPTURE" \
  && ok "cron-pattern alert delivered via exported hook" \
  || bad "cron-pattern alert delivered via exported hook"
mkdir -p "$FIX/empty-backups"
expect_exit 2 "missing last-success fails" \
  env BACKUP_DIR="$FIX/empty-backups" bash "$SCRIPT_DIR/backup-freshness-check.sh" --dry-run

# ---------- Go-live gate ----------
expect_exit 2 "gate refuses unencrypted + no off-host" \
  env -u BACKUP_OFFHOST_RCLONE_REMOTE -u BACKUP_OFFHOST_SCP_TARGET -u BACKUP_OWNER_WAIVER_FILE \
  bash "$SCRIPT_DIR/backup-freshness-check.sh" --go-live-gate --dry-run
printf 'Owner waiver (fixture): unencrypted/no-off-host until 2027-01-31, reason recorded.\n' > "$FIX/waiver.txt"
expect_exit 0 "gate honours recorded owner waiver" \
  env BACKUP_OWNER_WAIVER_FILE="$FIX/waiver.txt" \
  bash "$SCRIPT_DIR/backup-freshness-check.sh" --go-live-gate --dry-run
expect_grep "OWNER WAIVER" "waiver use is loudly logged"

# ---------- Restore-test guards + dry-run ----------
expect_exit 1 "production DB name refused as scratch target" \
  env RESTORE_TEST_DB=dastarkhwan_db bash "$SCRIPT_DIR/restore-test.sh" "$SET_PLAIN"
expect_exit 1 "arbitrary DB name refused as scratch target" \
  env RESTORE_TEST_DB=some_other_db bash "$SCRIPT_DIR/restore-test.sh" "$SET_PLAIN"

# Tampered set: checksum must catch it before any DB work.
TAMPER_DIR="$FIX/tamper"; mkdir -p "$TAMPER_DIR"
tar xf "$SET_PLAIN" -C "$TAMPER_DIR"
echo "tampered" >> "$TAMPER_DIR"/*/manifest.txt
tar cf "$FIX/tampered.tar" -C "$TAMPER_DIR" "$(basename "$TAMPER_DIR"/*)"
expect_exit 2 "tampered set fails checksum verification" \
  env BACKUP_ALERT_COMMAND="$FIX/hook.sh" bash "$SCRIPT_DIR/restore-test.sh" "$FIX/tampered.tar"

if [ "$HAVE_PG" -eq 1 ]; then
  expect_exit 0 "restore-test dry-run verifies set, contacts no DB" \
    bash "$SCRIPT_DIR/restore-test.sh" --dry-run "$SET_PLAIN"
  expect_grep "DRY-RUN PASS" "dry-run reports plan"

  expect_exit 0 "real restore into scratch DB + integrity checks" \
    bash "$SCRIPT_DIR/restore-test.sh" "$SET_PLAIN"
  expect_grep "RESTORE TEST PASSED" "restore-test passed"
  expect_grep "total=30" "row counts recorded (10 schemas x 3 rows)"
  SCRATCH_LEFT="$(psql -d postgres -Atqc "SELECT count(*) FROM pg_database WHERE datname='dastarkhwan_restore_test'")"
  [ "$SCRATCH_LEFT" = "0" ] && ok "scratch DB dropped after drill" || bad "scratch DB dropped after drill"
  [ -f "$BACKUP_DIR/last-restore-test-success.txt" ] \
    && ok "last-restore-test-success recorded" || bad "last-restore-test-success recorded"
  grep -q "result=PASS" "$BACKUP_DIR/restore-test-results.log" \
    && ok "result line recorded" || bad "result line recorded"

  # Encrypted set becomes newest: gate passes with off-host configured,
  # and the drill restores it with the passphrase file.
  SET_ENC="$(package_set 2026-12-17-033000 "$FIX/database.dump" encrypt)"
  touch "$SET_ENC"; date -u +%FT%TZ > "$BACKUP_DIR/last-success.txt"
  expect_exit 0 "gate passes encrypted + off-host configured" \
    env BACKUP_OFFHOST_SCP_TARGET="backup@second-host:/srv/backups/" \
    bash "$SCRIPT_DIR/backup-freshness-check.sh" --go-live-gate --dry-run
  expect_exit 0 "encrypted set restores with passphrase file" \
    env BACKUP_ENCRYPTION_PASSPHRASE_FILE="$FIX/passphrase" \
    bash "$SCRIPT_DIR/restore-test.sh" "$SET_ENC"
  expect_exit 2 "encrypted set without passphrase fails cleanly" \
    env -u BACKUP_ENCRYPTION_PASSPHRASE_FILE bash "$SCRIPT_DIR/restore-test.sh" "$SET_ENC"
  expect_exit 2 "row-count floor enforced when configured" \
    env RESTORE_TEST_MIN_TOTAL_ROWS=100000 bash "$SCRIPT_DIR/restore-test.sh" "$SET_PLAIN"
else
  skip "restore-test DB cases (no fixture PostgreSQL)"
fi

echo
echo "passed=$PASS failed=$FAIL skipped=$SKIP"
[ "$FAIL" -eq 0 ]
