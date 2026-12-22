# Backup freshness + automated restore test — runbook (CTO-05)

`deploy/backup/backup.sh` makes the nightly set (DB dump + media +
manifest + checksums) and `deploy/backup/restore.sh` is the manual,
owner-approved production restore. This runbook covers the two
watchers that were missing: **somebody noticing when backups stop**,
and **proof on a schedule that a set actually restores**. Neither
watcher touches the production database or media root, and neither
holds secrets — all configuration is environment, from the same
0600 backup env file outside git (`deploy/backup/backup.env.example`).

| Piece | What it proves | Cadence |
|---|---|---|
| `scripts/backup-freshness-check.sh` | The newest backup completed recently (scheduler alive, off-host copy done, set present) | Hourly |
| `scripts/restore-test.sh` | The newest set decrypts, checksums verify, restores into a scratch DB, and passes schema/history/row/media integrity checks | Weekly (and before go-live) |
| `scripts/backup-freshness-check.sh --go-live-gate` | Go-live refuses an unencrypted set or no off-host destination, unless the owner recorded a waiver | Before go-live, then weekly |
| `scripts/backup-alert.sh` | Alert delivery: email via the existing `SMTP_*` config, webhook, or a monitoring command hook | On failure |
| `scripts/backup-restore-test.test.sh` | Fixture tests for all of the above (throwaway PostgreSQL cluster) | After changing any of these scripts |

## 1. Configure alerts (owner, once)

In `/etc/dastarkhwan/backup.env` (0600, outside git) set at least one
alert channel — email reuses the app's existing SMTP names, so the
same provider account can serve both; the password never enters git
and is never logged:

```bash
BACKUP_ALERT_EMAIL_TO=owner@example.com     # recipient (owner's choice)
SMTP_HOST=... SMTP_PORT=587 SMTP_ENABLE_SSL=true
SMTP_USERNAME=... SMTP_PASSWORD=... SMTP_FROM_EMAIL=...
# and/or:
BACKUP_ALERT_WEBHOOK_URL=...                # existing failure ping
BACKUP_ALERT_COMMAND=/path/to/monitoring-hook   # run as: hook "<subject>" "<body>"
```

Prove delivery before trusting it — both must arrive. Source the env
file with `set -a` so its plain assignments are **exported** to the
scripts (a bare `. file` sets shell variables only, and the child
scripts would see none of them):

```bash
set -a; . /etc/dastarkhwan/backup.env; set +a
scripts/backup-alert.sh "alert wiring test" "If you can read this, backup alerts work."
scripts/backup-freshness-check.sh --force-fail   # exits 2 on purpose, alert says FORCED
```

## 2. Schedule the watchers (owner, once)

Cron (adjust user/paths; the freshness check is read-only, the
restore test needs `CREATEDB` for its scratch database — in compose
mode it runs inside the stack's db container, in direct mode point
`PGHOST/PGUSER` at a spare PostgreSQL for full isolation from the
production server):

```cron
# Freshness: hourly, alerts if the last successful backup is >26h old
# (BACKUP_MAX_AGE_HOURS; nightly 02:30 backup + grace).
# set -a exports the env file's assignments to the script; without it
# the script runs with no configuration at all.
15 * * * * dastarkhwan set -a; . /etc/dastarkhwan/backup.env && set +a && /srv/dastarkhwan/scripts/backup-freshness-check.sh >> /var/log/dastarkhwan-backup-checks.log 2>&1
# Restore drill: weekly, off-peak (it loads the DB server it runs on).
30 4 * * 0 dastarkhwan set -a; . /etc/dastarkhwan/backup.env && set +a && /srv/dastarkhwan/scripts/restore-test.sh >> /var/log/dastarkhwan-backup-checks.log 2>&1
# Go-live gate: weekly reminder until encryption + off-host are real.
45 4 * * 0 dastarkhwan set -a; . /etc/dastarkhwan/backup.env && set +a && /srv/dastarkhwan/scripts/backup-freshness-check.sh --go-live-gate >> /var/log/dastarkhwan-backup-checks.log 2>&1
```

systemd equivalent: one `Type=oneshot` service per line above with
`EnvironmentFile=/etc/dastarkhwan/backup.env` and a matching `.timer`
(`OnCalendar=hourly` / `Sun 04:30`), modelled on
`deploy/backup/dastarkhwan-backup.service.example`. A failed unit
shows in `systemctl --failed` in addition to the alert.

## 3. What each check verifies

**Freshness** (exit 0 fresh / 2 stale-or-missing / 1 config error):
`last-success.txt` (written by `backup.sh` only after dump + media +
off-host + retention succeed) within `BACKUP_MAX_AGE_HOURS`, **and**
a non-empty set in `daily/` at least that fresh. Either one alone is
not trusted. Every run appends to `$BACKUP_DIR/freshness-check.log`.

**Restore test** (exit 0 pass / 2 verification failed / 1 refusal):
newest set (or the path given) → decrypt if `.enc` → SHA-256
checksums → `pg_restore --list` has table data → media archive
extracts to scratch with the manifest's file count → restore into
scratch DB `dastarkhwan_restore_test` (any other name, above all
`dastarkhwan_db`, is refused by construction) → all twelve module
schemas present with tables → every module's
`__<Module>MigrationsHistory` has ≥1 applied migration → exact
per-schema row counts recorded (`RESTORE_TEST_MIN_TOTAL_ROWS` can
enforce a floor once live data exists) → scratch DB dropped
(`RESTORE_TEST_KEEP_DB=1` keeps it for inspection). Result lines go
to `$BACKUP_DIR/restore-test-results.log`; success stamps
`last-restore-test-success.txt`. `--dry-run` verifies the set and
prints the plan without contacting any database.

**Go-live gate**: refuses (exit 2) when the newest set is
unencrypted or no off-host destination is configured. The only way
past it without fixing those is a recorded owner waiver:
`BACKUP_OWNER_WAIVER_FILE` pointing at a non-empty file **outside
the repo** stating what is waived, why, and until when. Every gate
run under a waiver logs loudly and alerts, so a waiver cannot be
forgotten. Run the gate as part of the production-activation
checklist (DEPLOYMENT.md §9) — a green gate, or a waiver the owner
consciously signed, is a go-live requirement.

## 4. When an alert fires

1. **Freshness failed** — backups have stopped or aged out. Check
   the scheduler (`crontab -l` / `systemctl list-timers`), disk
   space, `$BACKUP_DIR/backup.log`, and the off-host destination.
   Run `deploy/backup/backup.sh` manually, then re-run the freshness
   check; it must pass before you consider it resolved. Data-loss
   exposure grows from the last-success timestamp in the alert.
2. **Restore test failed** — treat as P1: the newest set may not be
   restorable. Keep the set (do not let retention prune it — copy it
   aside), read the recorded reason in `restore-test-results.log`,
   try the previous set (`scripts/restore-test.sh <older-set>`), and
   take a fresh backup once the cause is known. Do not declare the
   backup policy healthy until a drill passes again.
3. **Gate refused / waiver alert** — configure encryption
   (`BACKUP_ENCRYPTION_PASSPHRASE_FILE`) and an off-host destination,
   take a fresh backup so the newest set is encrypted and copied,
   then re-run `--go-live-gate`. Remove the waiver file when done.

## 5. Limits (honest)

- The drill restores the **newest daily set**; weekly sets and the
  off-host copy itself are not separately drilled. Spot-check an
  off-host set by downloading it and passing its path to
  `restore-test.sh` before go-live and quarterly.
- Compose-mode drills load the production DB **server** (scratch
  database only). Direct mode against a spare PostgreSQL avoids even
  that.
- Row counts are recorded, not compared against production (the
  drill deliberately never reads production). A sudden drop between
  drill records is visible in `restore-test-results.log`.
- Secrets (`.env`, `TOTP_ENCRYPTION_KEY`, backup passphrase) are not
  in any set — keep them in the secrets manager (DEPLOYMENT.md §5/§6).
