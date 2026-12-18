#!/usr/bin/env bash
# Dastarkhwan backup alert hook (CTO-05) — one place that delivers a
# backup/restore-test alert over whichever channels the owner has
# configured. Used by scripts/backup-freshness-check.sh and
# scripts/restore-test.sh; also callable directly to test wiring:
#
#   scripts/backup-alert.sh "test subject" "test body"
#
# Channels (all environment-only; no secret or destination in git —
# see deploy/backup/backup.env.example, keep the filled copy 0600
# outside the repo):
#   BACKUP_ALERT_COMMAND      executable run as: $cmd "<subject>" "<body>"
#                             (monitoring integration hook)
#   BACKUP_ALERT_WEBHOOK_URL  JSON POST {"text": "..."} (existing channel)
#   BACKUP_ALERT_EMAIL_TO     recipient; sent via the EXISTING SMTP
#                             config (SMTP_HOST/PORT/USERNAME/PASSWORD/
#                             ENABLE_SSL/FROM_EMAIL — same names as
#                             docker-compose.env.example). The password
#                             is read from the environment by python3
#                             and is never printed or logged.
#   BACKUP_ALERT_DRY_RUN=1    print which channels WOULD fire, send none.
#
# Exit: 0 = at least one channel delivered (or would, in dry-run);
#       3 = no channel configured / every channel failed. Callers keep
#       their own primary exit code and report alert failure separately.
set -uo pipefail

SUBJECT="${1:-}"
BODY="${2:-}"
[ -n "$SUBJECT" ] || { echo "usage: backup-alert.sh \"<subject>\" \"<body>\"" >&2; exit 1; }
HOST_NAME="$(hostname 2>/dev/null || echo unknown)"
FULL_SUBJECT="[Dastarkhwan backup] $SUBJECT"
FULL_BODY="$BODY
Host: $HOST_NAME
Time (UTC): $(date -u +%FT%TZ)"

channels=()
[ -n "${BACKUP_ALERT_COMMAND:-}" ] && channels+=("command")
[ -n "${BACKUP_ALERT_WEBHOOK_URL:-}" ] && channels+=("webhook")
if [ -n "${BACKUP_ALERT_EMAIL_TO:-}" ] && [ -n "${SMTP_HOST:-}" ]; then
  channels+=("email")
elif [ -n "${BACKUP_ALERT_EMAIL_TO:-}" ]; then
  echo "ALERT WARNING: BACKUP_ALERT_EMAIL_TO is set but SMTP_HOST is not — email channel disabled." >&2
fi

if [ "${#channels[@]}" -eq 0 ]; then
  echo "ALERT UNDELIVERED: no channel configured (set BACKUP_ALERT_EMAIL_TO+SMTP_*, BACKUP_ALERT_WEBHOOK_URL, or BACKUP_ALERT_COMMAND in the backup env file)." >&2
  echo "ALERT SUBJECT: $FULL_SUBJECT" >&2
  exit 3
fi

if [ "${BACKUP_ALERT_DRY_RUN:-0}" = "1" ]; then
  echo "ALERT DRY-RUN: would send via ${channels[*]}: $FULL_SUBJECT"
  exit 0
fi

delivered=0
for channel in "${channels[@]}"; do
  case "$channel" in
    command)
      if "$BACKUP_ALERT_COMMAND" "$FULL_SUBJECT" "$FULL_BODY"; then
        delivered=1; echo "Alert delivered via command hook."
      else
        echo "ALERT WARNING: BACKUP_ALERT_COMMAND failed." >&2
      fi
      ;;
    webhook)
      # python3 builds the JSON so quotes/newlines in the body cannot
      # break (or inject into) the payload. URL may carry a token:
      # environment-only, never echoed.
      if ALERT_TEXT="$FULL_SUBJECT
$FULL_BODY" python3 -c '
import json, os, sys, urllib.request
req = urllib.request.Request(
    os.environ["BACKUP_ALERT_WEBHOOK_URL"],
    data=json.dumps({"text": os.environ["ALERT_TEXT"]}).encode(),
    headers={"Content-Type": "application/json"}, method="POST")
urllib.request.urlopen(req, timeout=10).read()
' 2>/dev/null; then
        delivered=1; echo "Alert delivered via webhook."
      else
        echo "ALERT WARNING: webhook POST failed." >&2
      fi
      ;;
    email)
      # Existing SMTP config names (docker-compose.env.example). Port
      # 465 = implicit TLS; otherwise STARTTLS when SMTP_ENABLE_SSL=true
      # (the 587 submission default). Credentials stay in the env.
      if ALERT_SUBJECT="$FULL_SUBJECT" ALERT_BODY="$FULL_BODY" python3 -c '
import os, smtplib, ssl, sys
from email.message import EmailMessage
host = os.environ["SMTP_HOST"]
port = int(os.environ.get("SMTP_PORT") or "587")
user = os.environ.get("SMTP_USERNAME") or ""
password = os.environ.get("SMTP_PASSWORD") or ""
sender = os.environ.get("SMTP_FROM_EMAIL") or user
if not sender:
    sys.exit("SMTP_FROM_EMAIL/SMTP_USERNAME not set")
msg = EmailMessage()
msg["Subject"] = os.environ["ALERT_SUBJECT"]
msg["From"] = sender
msg["To"] = os.environ["BACKUP_ALERT_EMAIL_TO"]
msg.set_content(os.environ["ALERT_BODY"])
ctx = ssl.create_default_context()
if port == 465:
    server = smtplib.SMTP_SSL(host, port, timeout=20, context=ctx)
else:
    server = smtplib.SMTP(host, port, timeout=20)
    if (os.environ.get("SMTP_ENABLE_SSL") or "true").lower() == "true":
        server.starttls(context=ctx)
with server:
    if user:
        server.login(user, password)
    server.send_message(msg)
' 2>/dev/null; then
        delivered=1; echo "Alert delivered via email to $BACKUP_ALERT_EMAIL_TO."
      else
        echo "ALERT WARNING: email send failed (check SMTP_* in the backup env file; details suppressed so credentials cannot leak into logs)." >&2
      fi
      ;;
  esac
done

[ "$delivered" -eq 1 ] || exit 3
exit 0
