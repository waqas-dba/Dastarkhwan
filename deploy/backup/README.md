# Backup & restore

One backup **set** = PostgreSQL custom-format dump + media archive +
manifest + SHA-256 checksums, packaged as one timestamped tar
(optionally encrypted). Database and media are always captured together:
a database-only restore points at media URLs that 404, which is exactly
the failure this replaces.

## Run a backup

```bash
# Production stack (default mode): dump inside the db container,
# media streamed from the web container's persistent volume.
deploy/backup/backup.sh

# Direct mode (drills, stack-down recovery, sandbox test):
BACKUP_MODE=direct PGHOST=localhost PGUSER=dastarkhwan \
  PGDATABASE=dastarkhwan_db MEDIA_DIR=/path/to/media \
  deploy/backup/backup.sh
```

Configuration is environment-only — see `backup.env.example` (keep the
filled copy outside git, mode 600). Highlights:

| Variable | Meaning |
|---|---|
| `BACKUP_DIR` | Where sets land (`daily/`, `weekly/`, `backup.log`, `last-success.txt`). Default `<repo>/backups` |
| `BACKUP_KEEP_DAILY` / `BACKUP_KEEP_WEEKLY` | Retention counts (default 7 / 4) |
| `BACKUP_ENCRYPTION_PASSPHRASE_FILE` | If set, the set is AES-256 encrypted (openssl, PBKDF2) with the passphrase in that 0600 file. **Set this before any off-host copy** — dumps contain password hashes and customer PII |
| `BACKUP_OFFHOST_RCLONE_REMOTE` | rclone destination (credentials in rclone's config) |
| `BACKUP_OFFHOST_SCP_TARGET` | scp destination (credentials = SSH key) |
| `BACKUP_ALERT_WEBHOOK_URL` | POSTed a JSON failure message; success/failure also logged to `backup.log` |

Every dump is verified readable (`pg_restore --list`), every media
archive is listed, and checksums are written before the set is called a
backup. A backup with no off-host destination logs a loud warning: a
backup that only exists on the deployment host is not a backup.

## Schedule it

Nightly, plus manually before every deployment/migration. Install ONE
of `dastarkhwan-backup.cron.example` or the systemd
`.service`/`.timer` examples. RPO is therefore up to 24 h (accepted
trade-off, DEPLOYMENT.md §8); RTO is minutes for a dump of this size.

## Restore

Restoring overwrites the target. Production restores need Project Owner
approval and a positively identified target (house rules). The script
enforces a typed confirmation and takes a safety backup first:

```bash
RESTORE_CONFIRM=dastarkhwan_db \
  deploy/backup/restore.sh backups/daily/dastarkhwan-<stamp>.tar[.enc]
```

It verifies checksums before touching anything, stops the web
container (compose mode), restores DB (`--clean --if-exists
--no-owner`) and media (replace, so deleted files do not resurrect),
checks the nine module schemas, restarts web, and prints the
`dastarkhwan_app` role presence. **Post-RLS-activation restores** must
additionally re-verify the app role's grants and the RLS policies
(DEPLOYMENT.md §6) — the script reports, it never changes roles.

Secrets are **not** in the set: keep `.env` in the secrets manager. A
restore without the matching `TOTP_ENCRYPTION_KEY` loses platform MFA.

## Freshness watch + automated drill (CTO-05)

Two scheduled watchers close the "nobody notices" gap — full runbook:
`docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md`.

```bash
scripts/backup-freshness-check.sh            # hourly: alert if last success >26h old
scripts/restore-test.sh                      # weekly: restore newest set into a
                                             # scratch DB + integrity checks, recorded
scripts/backup-freshness-check.sh --go-live-gate
                                             # refuses unencrypted / no-off-host
                                             # unless a recorded owner waiver exists
scripts/backup-freshness-check.sh --force-fail
                                             # prove the alert path (email via the
                                             # existing SMTP_* config, webhook, or hook)
```

The drill never touches the production database or media (scratch
name `dastarkhwan_restore_test` is enforced; production names are
refused), records every result in `$BACKUP_DIR/restore-test-results.log`,
and alerts on failure. A failed drill is a P1 against the backup
policy, not a footnote. The manual quarterly drill (known tenant
sign-in, known media file, off-host set spot-check) still applies —
see DEPLOYMENT.md §7.
