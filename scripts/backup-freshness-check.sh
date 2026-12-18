#!/usr/bin/env bash
# Dastarkhwan backup freshness check + go-live gate (CTO-05).
#
# backup.sh already fails loudly when a run fails — but if the
# scheduler itself stops (cron removed, host rebuilt, timer disabled)
# nothing runs and nobody is told. This check is the watcher: run it
# on its own schedule (hourly) and it alerts when the newest backup
# is older than the allowed age, missing, or unrecorded.
#
#   scripts/backup-freshness-check.sh              # freshness (hourly)
#   scripts/backup-freshness-check.sh --go-live-gate
#   scripts/backup-freshness-check.sh --force-fail # test the alert path
#   scripts/backup-freshness-check.sh --dry-run    # decide, send nothing
#
# Fresh means BOTH, so a half-finished run cannot look healthy:
#   * $BACKUP_DIR/last-success.txt (written by backup.sh only after
#     dump + media + off-host copy + retention all succeeded) is
#     within BACKUP_MAX_AGE_HOURS (default 26 = nightly 02:30 + grace);
#   * a non-empty set file exists in $BACKUP_DIR/daily/ at least that
#     fresh (last-success without a set, or a set without
#     last-success, both fail).
#
# --go-live-gate additionally REFUSES (exit 2) when the newest set is
# unencrypted (.tar, not .tar.enc) or no off-host destination is
# configured (BACKUP_OFFHOST_RCLONE_REMOTE / BACKUP_OFFHOST_SCP_TARGET
# in the sourced backup env) — unless the owner has recorded a waiver
# in BACKUP_OWNER_WAIVER_FILE: a non-empty file OUTSIDE the repo
# stating what is waived, why, and until when. The gate logs that a
# waiver was used; it never reads waiver contents into logs/alerts.
#
# Alerts go through scripts/backup-alert.sh (email via the existing
# SMTP_* config, webhook, or command hook). Every run appends one
# result line to $BACKUP_DIR/freshness-check.log (override:
# BACKUP_FRESHNESS_RESULT_LOG; suppress: --no-record).
#
# Exit: 0 fresh/gate passed · 2 stale, missing, or gate refused ·
#       1 usage/config error. Test hooks: BACKUP_FRESHNESS_NOW_EPOCH
#       overrides "now" (fixtures only — never set in production).
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
BACKUP_DIR="${BACKUP_DIR:-$REPO_ROOT/backups}"
MAX_AGE_HOURS="${BACKUP_MAX_AGE_HOURS:-26}"
RESULT_LOG="${BACKUP_FRESHNESS_RESULT_LOG:-$BACKUP_DIR/freshness-check.log}"
NOW_EPOCH="${BACKUP_FRESHNESS_NOW_EPOCH:-$(date +%s)}"

GO_LIVE_GATE=0; FORCE_FAIL=0; DRY_RUN=0; RECORD=1
for arg in "$@"; do
  case "$arg" in
    --go-live-gate) GO_LIVE_GATE=1 ;;
    --force-fail)   FORCE_FAIL=1 ;;
    --dry-run)      DRY_RUN=1 ;;
    --no-record)    RECORD=0 ;;
    -h|--help)      sed -n '2,40p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown argument: $arg (see --help)" >&2; exit 1 ;;
  esac
done

case "$MAX_AGE_HOURS" in
  ''|*[!0-9]*) echo "BACKUP_MAX_AGE_HOURS must be a positive integer, got '$MAX_AGE_HOURS'" >&2; exit 1 ;;
esac
[ "$MAX_AGE_HOURS" -gt 0 ] || { echo "BACKUP_MAX_AGE_HOURS must be > 0" >&2; exit 1; }
MAX_AGE_SECONDS=$((MAX_AGE_HOURS * 3600))

log() { echo "[$(date -u +%FT%TZ)] $*"; }

record() { # result detail
  [ "$RECORD" -eq 1 ] || return 0
  mkdir -p "$(dirname "$RESULT_LOG")" 2>/dev/null || return 0
  printf '%s result=%s gate=%s detail=%s\n' \
    "$(date -u +%FT%TZ)" "$1" "$GO_LIVE_GATE" "$2" >> "$RESULT_LOG" 2>/dev/null || true
}

alert() { # subject body
  if [ "$DRY_RUN" -eq 1 ]; then
    BACKUP_ALERT_DRY_RUN=1 bash "$SCRIPT_DIR/backup-alert.sh" "$1" "$2" || true
  else
    bash "$SCRIPT_DIR/backup-alert.sh" "$1" "$2" \
      || log "WARNING: alert could not be delivered (see above) — the check result below still stands."
  fi
}

fail_check() { # reason
  log "BACKUP FRESHNESS FAILED: $1"
  record "FAIL" "$1"
  alert "Backup freshness check FAILED" \
    "Reason: $1
Backup dir: $BACKUP_DIR
Allowed age: ${MAX_AGE_HOURS}h
Action: check the backup scheduler (cron/systemd), $BACKUP_DIR/backup.log, disk space and the off-host destination, then run deploy/backup/backup.sh manually and re-run this check. Runbook: docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md"
  exit 2
}

# --- Forced failure: proves the alert path end-to-end on demand. ---
if [ "$FORCE_FAIL" -eq 1 ]; then
  fail_check "FORCED FAILURE (alert-path test, --force-fail) — no real backup problem is implied"
fi

# --- 1. last-success.txt ---
LAST_SUCCESS_FILE="$BACKUP_DIR/last-success.txt"
[ -f "$LAST_SUCCESS_FILE" ] \
  || fail_check "no last-success.txt in $BACKUP_DIR — backup.sh has never completed here, or BACKUP_DIR is wrong"
LAST_SUCCESS_RAW="$(tr -d '[:space:]' < "$LAST_SUCCESS_FILE")"
case "$LAST_SUCCESS_RAW" in
  ''|*[!0-9]*)
    LAST_SUCCESS_EPOCH="$(date -u -d "$LAST_SUCCESS_RAW" +%s 2>/dev/null)" \
      || fail_check "last-success.txt is unparseable ('$LAST_SUCCESS_RAW')"
    ;;
  *) LAST_SUCCESS_EPOCH="$LAST_SUCCESS_RAW" ;;  # epoch form (fixtures)
esac
LAST_SUCCESS_AGE=$((NOW_EPOCH - LAST_SUCCESS_EPOCH))
[ "$LAST_SUCCESS_AGE" -ge -3600 ] \
  || fail_check "last-success.txt is more than 1h in the future — host clock skew? ($(date -u -d "@$LAST_SUCCESS_EPOCH" +%FT%TZ))"
[ "$LAST_SUCCESS_AGE" -le "$MAX_AGE_SECONDS" ] \
  || fail_check "last successful backup was $((LAST_SUCCESS_AGE / 3600))h ago (allowed ${MAX_AGE_HOURS}h) at $(date -u -d "@$LAST_SUCCESS_EPOCH" +%FT%TZ)"

# --- 2. Newest set file must exist, be non-empty, and be fresh. ---
NEWEST_SET=""
# shellcheck disable=SC2012
NEWEST_SET="$(ls -1t "$BACKUP_DIR/daily"/dastarkhwan-*.tar "$BACKUP_DIR/daily"/dastarkhwan-*.tar.enc 2>/dev/null | head -n1)"
[ -n "$NEWEST_SET" ] \
  || fail_check "last-success.txt is fresh but no backup set exists in $BACKUP_DIR/daily — sets were deleted or BACKUP_DIR moved"
[ -s "$NEWEST_SET" ] || fail_check "newest backup set is empty: $NEWEST_SET"
SET_MTIME="$(stat -c %Y "$NEWEST_SET")"
SET_AGE=$((NOW_EPOCH - SET_MTIME))
[ "$SET_AGE" -le "$MAX_AGE_SECONDS" ] \
  || fail_check "newest backup set $(basename "$NEWEST_SET") is $((SET_AGE / 3600))h old (allowed ${MAX_AGE_HOURS}h) although last-success.txt is fresh — inconsistent state, investigate before trusting either"

log "Backup fresh: last success $(date -u -d "@$LAST_SUCCESS_EPOCH" +%FT%TZ) ($((LAST_SUCCESS_AGE / 3600))h ago, allowed ${MAX_AGE_HOURS}h); newest set $(basename "$NEWEST_SET") ($(stat -c %s "$NEWEST_SET") bytes)."

# --- 3. Go-live gate: encryption + off-host, or a recorded waiver. ---
if [ "$GO_LIVE_GATE" -eq 1 ]; then
  GATE_PROBLEMS=""
  case "$NEWEST_SET" in
    *.tar.enc) log "Gate: newest set is encrypted." ;;
    *) GATE_PROBLEMS="${GATE_PROBLEMS} newest set is UNENCRYPTED ($(basename "$NEWEST_SET"));" ;;
  esac
  if [ -n "${BACKUP_OFFHOST_RCLONE_REMOTE:-}" ] || [ -n "${BACKUP_OFFHOST_SCP_TARGET:-}" ]; then
    log "Gate: off-host destination configured."
  else
    GATE_PROBLEMS="${GATE_PROBLEMS} no off-host destination configured (BACKUP_OFFHOST_RCLONE_REMOTE / BACKUP_OFFHOST_SCP_TARGET unset in the backup env);"
  fi

  if [ -n "$GATE_PROBLEMS" ]; then
    WAIVER="${BACKUP_OWNER_WAIVER_FILE:-}"
    if [ -n "$WAIVER" ] && [ -s "$WAIVER" ]; then
      case "$(cd "$(dirname "$WAIVER")" 2>/dev/null && pwd)/$(basename "$WAIVER")" in
        "$REPO_ROOT"/*)
          fail_check "go-live gate refused:${GATE_PROBLEMS} waiver file must live OUTSIDE the repo (it is an operations record, not source): $WAIVER" ;;
      esac
      log "Gate: OWNER WAIVER in use ($WAIVER) covering:${GATE_PROBLEMS} Waiver contents are the owner's record — review its expiry."
      record "PASS-WAIVED" "gate problems waived:${GATE_PROBLEMS}"
      alert "Backup go-live gate passed ONLY via owner waiver" \
        "Waived:${GATE_PROBLEMS}
Waiver file: $WAIVER
This alert repeats on every gate run until encryption/off-host are configured or the waiver is removed. Runbook: docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md"
      exit 0
    fi
    fail_check "go-live gate refused:${GATE_PROBLEMS} configure encryption + off-host (deploy/backup/backup.env.example) or record an owner waiver in BACKUP_OWNER_WAIVER_FILE (non-empty file outside the repo: what is waived, why, until when)"
  fi
  log "Gate: encryption + off-host both present."
fi

record "PASS" "last_success_age_h=$((LAST_SUCCESS_AGE / 3600)) newest=$(basename "$NEWEST_SET")"
if [ "${BACKUP_FRESHNESS_ALERT_ON_SUCCESS:-0}" = "1" ]; then
  alert "Backup freshness check passed" \
    "Last success $(date -u -d "@$LAST_SUCCESS_EPOCH" +%FT%TZ); newest set $(basename "$NEWEST_SET"). (Success alerts are opt-in via BACKUP_FRESHNESS_ALERT_ON_SUCCESS=1, for wiring tests.)"
fi
exit 0
