# Dastarkhwan — Deployment & Backup/Restore Runbook

**Scope:** single-host production deployment: Caddy (TLS + SPA hosting +
reverse proxy) + `Dastarkhwan.Web` API + PostgreSQL 18, via the
`Dockerfile` and `docker-compose.yml` at the repository root.
Architecture and rationale: `deploy/README.md`. This runbook is the
operator procedure.

**Architecture in one paragraph:** Caddy is the only public ingress
(80/443, automatic HTTPS, on-demand certificates for tenant custom
domains gated by the API). The web container publishes no port and
trusts forwarded headers only from Caddy's fixed compose-network
address. All twelve modules (Identity, Tenant, Access, Subscription,
Delivery, Printing, Store, Catalog, Orders, Payments, FeatureFlags,
Notifications) share one database
(`dastarkhwan_db`), each in its own schema with its own EF Core
migrations history table. Uploaded media lives in the `web-media`
volume. The built frontend (`dist/`) is mounted read-only into both
Caddy (static hosting) and the API (`wwwroot/`, share-preview shell).

---

## 1. Required environment variables

`docker compose` reads these from an uncommitted `.env` in the
repository root (`chmod 600 .env`; ready-to-copy template:
`docker-compose.env.example`). **Never commit a filled-in `.env`, and
never put a real secret in `docker-compose.yml` or any appsettings
file.** Compose fails fast (`${VAR:?…}`) when a required value is
missing, and the application itself validates its configuration at
startup (placeholder email values, weak JWT key, missing TOTP key,
missing trusted proxy and pending migrations all refuse to start).

Every variable below is derived from the actual configuration binding /
startup-validation code; the right column names the application setting
it feeds.

### Hosts, TLS, public URLs

| Variable | Required | Feeds | Notes |
|---|---|---|---|
| `APP_HOST` | Yes | Caddy site + `Cors:AllowedOrigins[0]` | e.g. `app.dastarkhwan.pk`; DNS A/AAAA → this server |
| `PLATFORM_HOST` | Yes | `Platform:Host` + Caddy site + `Cors:AllowedOrigins[1]` | e.g. `admin.dastarkhwan.pk`; `/platform/*` answers only here (D-024) |
| `ACME_EMAIL` | Yes | Caddy `email` | Let's Encrypt account contact |
| `PUBLIC_STOREFRONT_BASE_URL` | Yes | `PublicStorefront:BaseUrl` | Canonical QR payload base, usually `https://<APP_HOST>`, no trailing slash; never derived from the request Host |
| `FE_DIST_PATH` | No | bind mount (Caddy `/srv/spa`, API `/app/wwwroot`) | Built frontend `dist/`; unset = honest placeholder page |

### Database

| Variable | Required | Feeds | Notes |
|---|---|---|---|
| `POSTGRES_PASSWORD` | Yes | db owner role `dastarkhwan` | `openssl rand -base64 24`; migrations run as this role |
| `POSTGRES_APP_PASSWORD` | At activation | runtime role `dastarkhwan_app` | Generate now, keep in the secrets manager |
| `DB_RUNTIME_USER` | No (default `dastarkhwan`) | `ConnectionStrings:Default` username | Switches to `dastarkhwan_app` at RLS activation |
| `DB_RUNTIME_PASSWORD` | Yes | `ConnectionStrings:Default` password | Pre-activation: same value as `POSTGRES_PASSWORD`; at activation: `POSTGRES_APP_PASSWORD` |

### Identity: JWT, cookies, platform MFA

| Variable | Required | Feeds | Notes |
|---|---|---|---|
| `JWT_SIGNING_KEY` | Yes | `Identity:Jwt:SigningKey` | `openssl rand -base64 48` (32+ bytes); placeholder/weak keys refuse startup |
| `TOTP_ENCRYPTION_KEY` | Yes | `Identity:PlatformTotp:EncryptionKey` | `openssl rand -base64 32` (exactly 32 bytes, base64); dedicated key, never the JWT key (IDN-01); startup refuses outside Development without it |
| `PLATFORM_REQUIRE_MFA` | No (default `true`) | `Identity:PlatformTotp:RequireMfa` | D-145 production posture; leave `true` — first-admin enrollment works with it on (§2) |

Fixed by compose (not operator variables): the refresh cookie is
Secure (`Identity:CookieSession:RequireSecure=true`),
`ForwardedHeaders:KnownProxies[0]` is Caddy's fixed address
`172.28.0.10`, media path is `/app/media`, CORS origins are the two
hosts above.

### Email (verification / password-reset)

Production provider is SMTP unless changed; placeholder/example values
are rejected at startup, so every value must be real.

| Variable | Required | Feeds |
|---|---|---|
| `EMAIL_PROVIDER` | No (default `Smtp`) | `Email:Provider` (`Smtp`/`SendGrid`/`Mailgun`) |
| `EMAIL_BASE_URL` | Yes | `Email:BaseUrl` (link base, usually `https://<APP_HOST>`) |
| `SMTP_HOST` / `SMTP_PORT` / `SMTP_ENABLE_SSL` | Yes / 587 / true | `Email:Smtp:Host/Port/EnableSsl` |
| `SMTP_USERNAME` / `SMTP_PASSWORD` | Yes | `Email:Smtp:Username/Password` |
| `SMTP_FROM_EMAIL` / `SMTP_FROM_NAME` | Yes / `Dastarkhwan` | `Email:Smtp:FromEmail/FromName` |
| `SENDGRID_API_KEY` / `SENDGRID_FROM_EMAIL` | If SendGrid | `Email:SendGrid:*` |
| `MAILGUN_DOMAIN` / `MAILGUN_API_KEY` / `MAILGUN_FROM_EMAIL` | If Mailgun | `Email:Mailgun:*` |

### First-admin seed ceremony (one-time, then blank all five)

| Variable | Feeds | Notes |
|---|---|---|
| `SEED_ENABLED` | `Identity:Seed:Enabled` | `true` for the first start only |
| `SEED_ADMIN_EMAIL` / `SEED_ADMIN_MOBILE` | `Identity:Seed:AdminEmail/AdminMobile` | Both mandatory; mobile is a login identifier |
| `SEED_ADMIN_PASSWORD` | `Identity:Seed:AdminPassword` | Operator-chosen, policy-checked; no default exists |
| `SEED_MFA_ENROLLMENT_TOKEN` | `Identity:Seed:MfaEnrollmentToken` | `openssl rand -base64 32`; one-time, hash-only at rest, 24 h expiry (§2) |

### RLS gate, captcha, misc

| Variable | Required | Feeds | Notes |
|---|---|---|---|
| `RLS_ENABLED` | No (default `false`) | `Access:Rls:Enabled` | `true` only as part of the activation act (§4). Scope declaration (RlsContext, interceptors, request middleware) is unconditional either way — this flag gates only the §9 startup activation probe and the RequireInProduction gate; it does not switch policies or GUCs on/off |
| `RLS_REQUIRE_IN_PRODUCTION` | No (default `true`) | `Access:Rls:RequireInProduction` | With RLS off and this `true` the app **refuses to start** outside Development — by design. Pre-activation staging sets it `false` explicitly; production executes activation instead |
| `MEDIA_MAX_BYTES` | No (default 5242880) | `Media:MaxBytes` | Per-file upload ceiling |
| `CAPTCHA_MODE` | No (default `Off`) | `Identity:Captcha:Mode` | `Off`/`OnSuspicious`/`Always`; enabling also needs `CAPTCHA_PROVIDER`, `CAPTCHA_SITE_KEY`, `CAPTCHA_SECRET_KEY`, `CAPTCHA_CLIENT_WIDGET_CONFIGURED=true` — startup refuses half-configured captcha |
| `LOG_LEVEL` | No (default `Information`) | `Logging:LogLevel:Default` | Security/audit Information is kept in Production; EF SQL stays Warning |

Losing `TOTP_ENCRYPTION_KEY` or `JWT_SIGNING_KEY` after go-live is
destructive: platform TOTP seeds become undecryptable (every platform
admin re-enrols) and all access tokens plus JWT-derived reset/email
keys are invalidated. Refresh sessions are opaque DB-stored hashes
and SURVIVE a JWT key change (they silently mint fresh access
tokens) — see the JWT row in §9 before treating rotation as session
eviction. Store both keys, the database passwords and the backup
passphrase in the secrets manager.

---

## 2. Deploy (first time)

Prerequisites: DNS for `APP_HOST` and `PLATFORM_HOST` pointing at the
server, ports 80/443 reachable, Docker with Compose v2, the frontend
built (`npm run build` in Dastarkhwan-Web; set `FE_DIST_PATH` to its
`dist/`).

```bash
git clone <repo> && cd Dastarkhwan
cp docker-compose.env.example .env   # fill in §1 values; chmod 600 .env
docker compose build
docker compose up -d db              # wait until healthy
# apply migrations (§3) — the web app will not start until this is done
docker compose up -d
curl -fsS https://$APP_HOST/health/live    # {"status":"live"}
curl -fsS https://$APP_HOST/health/ready   # {"status":"ready"} = all twelve module contexts reachable
```

`/health/ready` 503 = a module database is unreachable; check
`docker compose logs web db caddy`. Certificates for the two named
hosts are obtained automatically on first start (allow a minute);
tenant custom domains get certificates on first visit after
verification + activation (§4).

### Updating an existing deployment

```bash
deploy/backup/backup.sh              # always, before migrating
git pull && docker compose build
# apply any new migrations (§3) BEFORE starting the new web container
docker compose up -d
```

Rolling back the application is `git checkout <previous-commit>` + the
same steps, but **rolling back a migration (downgrade) is a separate,
destructive operation requiring explicit Project Owner approval** —
prefer rolling the app back only, after confirming the older build
tolerates the newer schema.

Preferred path (OPS-04): `scripts/deploy-pair.sh deploy` takes the
pre-deploy backup itself (refusing to deploy if it fails;
`SKIP_BACKUP=1` only for a first install), health-gates the BE+FE
pair, and rolls both back together. Build artifacts off-host where
possible: `DK_IMAGE=<registry/image:tag> FE_DIST_PREBUILT=<dist-dir>
scripts/deploy-pair.sh deploy` pulls/adopts them instead of compiling
on the production host (registry choice is the owner's). After
applying a release's migrations run `scripts/deploy-pair.sh
mark-migrated` (or declare up front with
`MIGRATIONS_APPLIED=1 scripts/deploy-pair.sh deploy`, which records
the marker on the new release before the health gate); rollback —
including the health-gate auto-rollback, which judges the pending
new release's marker, not the old pair's — then refuses until the
operator confirms schema compatibility
(`ROLLBACK_CONFIRM=schema-compatible`) or restores the pre-deploy
backup — the script never downgrades a migration. Each release
manifest records the pre-deploy backup set and the image id/digest
(digest `unavailable` for local builds).

### First platform administrator (one-time ceremony)

MFA is required before platform sign-in in Production, and enrollment
needs either a platform session or a single-use enrollment token. The
first admin has neither — so the ceremony provisions the token:

1. Generate the one-time token: `openssl rand -base64 32`. Keep the raw
   value; it is shown to nobody by the system and stored hash-only.
2. In `.env` set `SEED_ENABLED=true`, `SEED_ADMIN_EMAIL`,
   `SEED_ADMIN_MOBILE`, `SEED_ADMIN_PASSWORD` (operator-chosen) and
   `SEED_MFA_ENROLLMENT_TOKEN=<the token>`. Start the stack once
   (`docker compose up -d`). The seeder creates the admin, stores only
   the token's hash (24 h expiry, audited), and Access grants platform
   Administrator. If the token is missing while MFA is required, the
   seeder refuses and creates nobody — there is no MFA-off window and
   no password-only enrollment.
3. **Rotate the seed password first (AUTH-PL-04).** The seeded admin is
   created with must-change-password: every platform path (including
   setup-with-token, which preserves the token) refuses with
   `auth.must_change_password` until rotated. Sign in on the tenant/app
   surface with the seed email (or mobile) + seed password and change
   the password. (`Identity__Seed__MustChangePassword` must stay `true`
   — the default — outside Development; the startup posture guard
   refuses otherwise unless the owner acknowledgement in §4 is set.)
4. On `https://<PLATFORM_HOST>` complete enrollment:
   `POST /platform/auth/mfa/setup-with-token` with email + password +
   the token with the NEW password (the portal's authenticator-setup flow), scan the QR /
   enter the setup key in an authenticator app, then confirm with the
   6-digit code (`POST /platform/auth/mfa/setup/confirm`). The token
   is consumed atomically on first use; confirmation enables MFA and
   issues the first platform session.
5. **Blank all five `SEED_*` values in `.env` and restart**
   (`docker compose up -d`). Left set, they are inert (seeding
   self-disables once a platform member exists, and startup logs a
   warning) but they carry a password and must not linger.
6. Verify: sign in on the platform host with password + TOTP code, and
   confirm `/platform/*` does not answer on the app host.

If the token expires unused (24 h) before enrollment, there is no
self-service reissue — that is deliberate. Recovery is an operator act
against the database (clear the expired enrollment token and repeat
the ceremony only if no platform member was created; otherwise another
platform admin issues a fresh token from the portal).

---

## 3. The migrate gate, and how to apply migrations

Outside Development the host **never migrates on startup**. On boot it
checks every module database and refuses to start when the database is
unreachable or any module has pending migrations. (In Development
only, the host auto-migrates all twelve contexts — never rely on that in
a deployed environment.)

**Run migrations as the owner role `dastarkhwan`.** The runtime role's
default-privilege grants attach to the role that creates each table
(RLS plan §4, audit F-17), so a table created by any other role
silently receives no `dastarkhwan_app` grants. After creating the app
role at activation, verify grants with the Activation Checklist §9
step 2 query.

The context order is load-bearing (audit F-03): Delivery's Initial
migration backfills from legacy Store/Orders columns that the later
Store/Orders migrations drop, and Printing's Initial migration
backfills branch print policy from the Store print columns the later
Store migration drops (D-173); running Store first succeeds
silently and **loses that data**:

**Identity → Tenant → Access → Subscription → Delivery → Printing → Store → Catalog → Orders → Payments → FeatureFlags → Notifications**
(Payments after Orders: its initial migration backfills COD rows from delivery orders, D-149; FeatureFlags and Notifications are additive and order-free after that)

Run the shipped script in a one-off SDK container on the stack network
(the database has no host port, by design), from the repository root:

```bash
export ConnectionStrings__Default="Host=db;Port=5432;Database=dastarkhwan_db;Username=dastarkhwan;Password=${POSTGRES_PASSWORD}"

docker run --rm --network dastarkhwan-net -v "$PWD":/src -w /src \
  -e ConnectionStrings__Default \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  bash -c '
    export PATH="$PATH:/root/.dotnet/tools"
    dotnet tool install --global dotnet-ef --version "10.*" &&
    bash scripts/migrate.sh'
```

All twelve must succeed before the web container passes its gate. On a
legacy database, take a backup first (§5) and rehearse against a
restored copy. **Irreversible migrations (F-12):** several drop columns
(Urdu values, manual-transfer toggle, legacy delivery columns); Down
migrations are not a production restore path — restore the backup.
Case-insensitive unique indexes fail loudly on legacy case-variant
duplicates; resolve and re-run, nothing is silently merged.

---

**Identity migration preflight (REV-D-02)** — before applying
`20261213110000_RefreshTokenPurposeConstraintAndEnrollmentTokenIndex`
(purpose CHECK constraint, unique enrollment-token index,
`RevokedReason` → `varchar(64)`), run these read-only queries as the
owner role. Every query must return zero rows; resolve any rows
deliberately first (do not truncate/merge silently):

```sql
-- 1. RevokedReason values that would not fit varchar(64).
--    Code writes only short constants (RefreshTokenRevokedReasons,
--    "platform_login", "EmployeeActivated"), so rows here mean
--    out-of-band data.
SELECT "Id", length("RevokedReason") AS len
FROM identity."Identity_RefreshTokens"
WHERE length("RevokedReason") > 64;

-- 2. Purpose values outside the closed vocabulary.
SELECT "Purpose", count(*) AS rows
FROM identity."Identity_RefreshTokens"
WHERE "Purpose" NOT IN ('tenant', 'platform')
GROUP BY "Purpose";

-- 3. Duplicate live enrollment-token hashes (unique index would fail).
SELECT "EnrollmentToken", count(*) AS rows
FROM identity."Identity_Users"
WHERE "EnrollmentToken" IS NOT NULL
GROUP BY "EnrollmentToken"
HAVING count(*) > 1;
```

## 4. Production checklist

- [ ] `.env` is `chmod 600`, uncommitted, every §1 required value real
      (no `example.com`, no placeholders anywhere).
- [ ] DNS for `APP_HOST`/`PLATFORM_HOST` points here; HTTPS works on
      both; HTTP redirects to HTTPS; `/platform/*` 404s on the app host.
- [ ] `FE_DIST_PATH` points at a real frontend build (not the
      placeholder) and the SPA loads same-origin; a shared
      `/s/<slug>` link shows the store preview.
- [ ] Email: a password-reset mail is received; SPF/DKIM/DMARC records
      for the sender domain are published (deliverability is DNS, not
      code).
- [ ] First admin enrolled MFA (§2) and all `SEED_*` values are blank.
- [ ] Backup scheduled (§5) with encryption + off-host destination,
      and a restore drill (§7) has passed on this stack.
- [ ] External uptime monitor on `https://<APP_HOST>/health/ready`
      and a host disk-usage alert (DB + media + logs share one disk).
- [ ] Custom domains (when tenants use them): tenant DNS points here
      (A/AAAA or CNAME to `APP_HOST`); each host (apex and `www`
      separately) is verified + activated in the portal before it can
      resolve or obtain a certificate.

- [ ] **Proxy contract (WEB-03):** platform-host security relies on the proxy. The proxy
      in front of the platform host must *strip/replace* any client-supplied
      `X-Forwarded-Host` and set it itself, and its address must be listed in
      `ForwardedHeaders:KnownProxies` (env: `ForwardedHeaders__KnownProxies__0=<proxy-ip-or-cidr>`).
      Without this, `/platform/*` must be considered unexposed — do not publish the web
      port directly for platform use.
- [ ] Startup log shows a strong platform security posture and **no**
      `OwnerAcknowledgedInsecurePosture` WARNING. That acknowledgement
      (`Identity:PlatformSecurity:OwnerAcknowledgedInsecurePosture=true`) is a single
      temporary flag covering every posture shortfall at once (RequireMfa off, cookie
      RequireSecure off, seed MustChangePassword off while seeding) — it always logs a
      loud WARNING at startup, even when the posture is currently strong, and must be
      removed as soon as the posture is restored (REV-C-04).

### Go-live gates — hard blockers for real tenant data

Development/staging with non-production data are never gated. The
first production deployment carrying real tenant data must pass all:

- [ ] **RLS implemented and verified (D-033).** Policies applied, web
      connects as `dastarkhwan_app` (`DB_RUNTIME_USER`/`DB_RUNTIME_PASSWORD`
      switched, `RLS_ENABLED=true`), executed as the activation
      checklist §9 in order — not a flag flip. *Verify:* the PostgreSQL
      verification suite is green and a spot check as the runtime role
      with no session variables returns zero rows from a tenant table.
- [ ] **Secrets rotated.** Live `JWT_SIGNING_KEY`,
      `TOTP_ENCRYPTION_KEY`, `POSTGRES_PASSWORD`,
      `POSTGRES_APP_PASSWORD`, seed-admin password and backup
      passphrase are fresh production values, never anything that has
      appeared in Git history. *Verify:* generated at go-live per §1,
      seed variables blank, first admin signs in with production
      credentials + TOTP.
- [ ] **Platform host and first-admin MFA live** (§2 step 5 verified).

---

## 5. Backup

`deploy/backup/backup.sh` captures **database + media as one set**
(custom-format dump, media archive, manifest, SHA-256 checksums,
optional AES-256 encryption, optional off-host copy, retention
7 daily / 4 weekly). A database-only dump is **not** a complete
backup: media URLs would 404 after restore.

```bash
deploy/backup/backup.sh        # manual set (also before every deploy/migration)
```

Schedule it nightly (cron or systemd examples in `deploy/backup/`),
configure encryption + an off-host destination in the backup env file
(outside git — `deploy/backup/backup.env.example`), and schedule the
CTO-05 watchers so a stopped scheduler or an unrestorable set alerts
instead of failing silently: hourly
`scripts/backup-freshness-check.sh`, weekly `scripts/restore-test.sh`,
and `scripts/backup-freshness-check.sh --go-live-gate` before go-live
(refuses unencrypted/no-off-host without a recorded owner waiver) —
runbook `docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md`. Policy: **RPO** up
to 24 h (nightly cadence, accepted trade-off), **RTO** under an hour
including checks. Also keep `.env` in the secrets manager — a restore
without the matching `TOTP_ENCRYPTION_KEY` loses platform MFA.
Detail: `deploy/backup/README.md`.

## 6. Restore

> ⚠️ Restoring **overwrites** the current database and media root.
> Production restores require explicit Project Owner approval and a
> positively identified target. The script enforces a typed
> confirmation, verifies checksums first, and takes a safety backup
> of the current state before overwriting anything.

```bash
RESTORE_CONFIRM=dastarkhwan_db \
  deploy/backup/restore.sh backups/daily/dastarkhwan-<stamp>.tar[.enc]
```

It stops web, restores DB (`--clean --if-exists --no-owner`) and media
(replace — deleted files do not resurrect), checks the twelve module
schemas, restarts web, and reports whether the `dastarkhwan_app` role
exists. **Post-activation restores** must then re-verify the app
role's grants and RLS policies (activation checklist §9) before
serving tenant traffic; the script reports, it never changes roles.
Afterwards sign in as a tenant user and a platform admin and confirm
recent records match the set's timestamp — data is only as fresh as
the backup. **Full-host loss:** fresh clone, recreate `.env` from the
secrets manager, `docker compose up -d db`, restore the newest
off-host set, then `docker compose up -d` (migrations are already in
the dump; do not re-run §3 unless the dump predates the code).

## 7. Restore drill (automated weekly; manual before go-live, then quarterly)

`scripts/restore-test.sh` runs the drill automatically on a schedule:
newest set → checksum/decrypt verification → restore into a scratch
database (`dastarkhwan_restore_test`, production names refused) →
twelve-schema, migrations-history, row-count and media integrity
checks → recorded result + failure alert (runbook:
`docs/deployment/BACKUP-RESTORE-TEST-RUNBOOK.md`). Before go-live and
quarterly, additionally do the manual pass the automation cannot:
restore into a throwaway target (direct mode, see
`deploy/backup/README.md`), verify `/health/ready`, a known tenant
sign-in, plan/invoice counts against the source, a known media file
(logo + a payment proof), and one set fetched back from the off-host
destination. Record date, set, who, result in the operations log. A
failed drill is a P1 against the backup policy.

## 8. Known limits of this minimum stack

- Single host, single PostgreSQL container: no failover, no
  point-in-time recovery (24 h RPO is the accepted trade-off).
- Exactly one proxy hop (Caddy). A CDN or second proxy in front
  changes client-IP attribution and platform ingress — re-review
  forwarded-header trust before adding one.
- No wildcard certificates: each custom-domain host (apex, `www`)
  is verified, activated and certificated individually.
- Logs are container stdout with compose rotation (10 MB × 3 per
  service); no log shipping or metrics export yet — the external
  health/disk alerts in §4 are the minimum operating signal.
- The RLS activation probe stays off (`RLS_ENABLED=false`) until the
  D-033 activation act; scope declaration is unconditional, so migrated
  policies bind the restricted runtime role regardless of the flag.
  The app refuses Production startup with the flag off unless staging
  explicitly sets `RLS_REQUIRE_IN_PRODUCTION=false`.

## Appendix — Release identity, media quota/disk alerting, slow queries, PG18 (MVP-01/03/06/07)

- **Which build is live (MVP-01):** `GET /version` and the `build`
  stamp on `/health/live` + `/health/ready` name the backend commit;
  the platform overview's System health card shows the pair
  (`Release: app <fe-sha> · server <be-sha>`). `scripts/deploy-pair.sh`
  stamps both at build time (Dockerfile `SOURCE_COMMIT`/`BUILD_DATE`
  build args → assembly informational version + `DK_BUILD_SHA`/
  `DK_BUILD_DATE`; `VITE_BUILD_SHA` into the frontend bundle). An
  unstamped build honestly reports `unknown`. Public release facts
  only — never pass a secret as a build arg.
- **Media quota (MVP-03):** each tenant's stored media (originals +
  variants, all purposes) is capped by `Media__TenantQuotaBytes`
  (compose: `MEDIA_TENANT_QUOTA_BYTES`), **default 500 MB per
  tenant** — owner to confirm or change. There is no unlimited
  value: zero/negative refuses startup. Over-quota uploads are
  refused plainly with used/allowed numbers; existing files keep
  serving. Tenants see usage after every upload and via
  `GET /media/usage`.
- **Disk alerting hook (MVP-03):** `GET /platform/operations/health`
  (platform.support.read) carries `media` totals — whole-root bytes,
  tenant count, largest tenant vs quota, and free/total bytes on the
  media volume (null = could not be read, never a healthy zero).
  Crossing 90% of a tenant quota also logs a structured
  `Dastarkhwan.MediaQuota` warning. Wire the external monitor
  (REL-1, owner) to alert on: disk free below 15%, largest tenant
  above 90% of quota, or `media` fields null. The host disk-usage
  alert in §4 stays required — DB, media and logs share one disk.
- **Slow-query visibility (PERF-6):** the compose `db` service runs
  with `log_min_duration_statement` (default 1000 ms,
  `PG_LOG_MIN_DURATION_MS`; `-1` disables) and `log_lock_waits=on`,
  so slow statements appear in `docker compose logs db` with
  durations. Review weekly and after any "app feels slow" report;
  keep DB log access operator-only.
- **PostgreSQL 18 smoke (REL-2):** compose pins `postgres:18.1`;
  CI service containers run `postgres:18` for the Postgres-backed
  suites (`COREKIT_REQUIRE_POSTGRES=1`, fail-loud). The 2026-12-20
  MVP round could not run a PG18 container in its sandbox (no
  Docker; local PostgreSQL 16 only), so no local PG18 pass is
  claimed: the smoke evidence is the CI PG18 service jobs on the
  pushed heads plus the owner restore drill (§7) on the real stack
  before go-live. Migrations + RLS probe + restore on PG18 remain
  part of that drill.

## 9. Centralized configuration & secrets (2026-12-21)

Registry: `Dastarkhwan.Web/Configuration/ConfigRegistry.cs` is the
single list of OPERATOR-FACING settings (public vs secret,
requiredness, operator name, container name). Bound sections with no
operator knob (AntiSpam, Orders, Subscription, Delivery, tenant
resolution, JWT lifetimes, rate limits, …) keep code/appsettings
defaults and deliberately have no registry row; parity therefore
proves registry ↔ compose ↔ env example, not registry ↔ every bound
key. `scripts/check-config-parity.sh` asserts
registry ↔ compose forwarding ↔ `docker-compose.env.example` ↔
Caddy API prefixes ↔ ignore files, and with a publish directory
argument asserts no dev/local/secret/key file shipped.
`scripts/deploy-pair.sh` runs the parity check, refuses
group/world-readable `.env`/secret files, and asserts the built
image contains no forbidden config/key files before deploying.

### VPS layout

- `/srv/dastarkhwan/.env` — operator variables, deploy-user owned,
  mode `0600`. Template: `docker-compose.env.example`.
- `/srv/dastarkhwan/secrets/` — mode `0700`, mounted read-only into
  the web container at `/run/secrets` (`SECRETS_DIR` overrides the
  host path). Files `0600` owned by the container `app` uid, or
  `0640` group-readable. Crown jewels live here as files:
  `firebase-service-account.json` (FIREBASE_SERVICE_ACCOUNT_PATH=
  /run/secrets/firebase-service-account.json), and optionally the
  TOTP key (`TOTP_ENCRYPTION_KEY_FILE=/run/secrets/totp-key`), JWT
  key (`JWT_SIGNING_KEY_FILE=...`), whole DB connection string
  (`CONNECTION_STRING_FILE=...`) and SMTP password
  (`SMTP_PASSWORD_FILE=...`). Every `SecretFileKeys` entry has such a
  forwarded companion — also `SENDGRID_API_KEY_FILE`,
  `MAILGUN_API_KEY_FILE`, `CAPTCHA_SECRET_KEY_FILE`,
  `MONITORING_INGEST_KEY_FILE`, `SEED_ADMIN_PASSWORD_FILE` and
  `SEED_MFA_ENROLLMENT_TOKEN_FILE` (parity-asserted). A
  named-but-unreadable/empty secret file refuses startup; when a file
  is set it wins over the env value AND over command-line values
  (secret-file overrides apply last), which may then stay blank.
- Any secret not supplied from a file is env-only in the protected
  `.env`. Honest
  exposure: host root / docker access can read container environ —
  host access is secret access on a single VPS. File-mounted crown
  jewels at least stay out of `docker inspect` environ dumps.
- Secrets are **not** in the backup set and not in git/GitHub.
  Escrow the `.env` + `secrets/` contents in the owner's secrets
  manager and prove recovery in the restore drill (§7): a restored
  database without the TOTP key cannot decrypt platform MFA seeds.

### Fail-fast contract

Unknown environment names (including `Testing`, refused in the
deployed binary — it would skip Production-only posture legs; a test
host may opt in with `DASTARKHWAN_ALLOW_TESTING_ENVIRONMENT=true`,
never set that on a deployed host), `${VAR}` placeholders,
half-configured
optional integrations (monitoring pair, captcha, FCM
`Enabled=true` incomplete, email selected-provider credentials
missing, `Email:Provider=Console` outside Development), seed
secrets left configured while seeding is disabled, and Development
against non-local DB/email all refuse startup naming the exact key.
Fix configuration; never weaken validation to get a boot.

### Rotation runbook

General: rotate one secret at a time, restart `web` (except FCM
file replacement, below), verify `/health/ready` + one real login,
then remove the old value everywhere. Suspected leak = rotate
immediately, then investigate: revoke refresh-token families (JWT
row below — rotation alone does not evict sessions), review the
identity/platform audit logs for the exposure window, and treat any
value that ever entered git history as permanently exposed (history
rewriting is an owner act and does not un-leak clones/forks; rotation
is the remediation). Historical committed-secret rotation remains an
owner gate that this runbook does not clear.

| Secret | Procedure | Overlap / effect |
|---|---|---|
| FCM service account | Create new key in Firebase console, replace the host file behind `/run/secrets/firebase-service-account.json` (same project) ATOMICALLY (write temp file in the same directory, `chmod 600`, `mv` over the target — never truncate in place, and preserve 0600/0640 permissions; a world-readable replacement is only caught at the next deploy-pair run), delete old key in console. | No restart: sender re-reads the file per token mint; cached OAuth token lives ≤1h. |
| SMTP / SendGrid / Mailgun | Issue new credential at provider, update `.env` (or the `SMTP_PASSWORD_FILE` / `SENDGRID_API_KEY_FILE` / `MAILGUN_API_KEY_FILE` secret file), restart, send test verification mail, revoke old. | Brief mail-queue retry window; queued mail is durable. |
| Captcha secret | Rotate at provider with site key pair, update `.env` (or `CAPTCHA_SECRET_KEY_FILE`), restart. | In-flight challenges may fail once. |
| Monitoring ingest key | Rotate in monitoring service + `MONITORING_INGEST_KEY` (or `MONITORING_INGEST_KEY_FILE`), restart. | Sender drops events while mismatched (fire-and-forget). |
| DB runtime password | Sequence matters: (1) prepare the new value in `.env` (`DB_RUNTIME_PASSWORD`, and `POSTGRES_PASSWORD`/`POSTGRES_APP_PASSWORD` as applicable) or the connection-string file WITHOUT restarting yet; (2) `ALTER ROLE ... PASSWORD` to that value; (3) restart `web` immediately. Between (2) and (3) the running app still presents the OLD password, so new pool connections fail until restart — keep that window seconds, ideally in a maintenance pause. Note: editing `POSTGRES_PASSWORD` in `.env` alone does NOT change an existing role's password (the postgres image only applies it at first init); the `ALTER ROLE` is the change, `.env` is bookkeeping for rebuilds. | All contexts share one credential/pool; expect a short reconnect blip. Avoid `;` in generated passwords (connection-string splicing). |
| JWT signing key | Generate new 32+ byte key, update env/file, restart. | **No dual-key overlap yet**: access tokens and JWT-derived reset/email keys invalidate immediately, BUT refresh tokens are opaque DB-stored hashes, not JWT-derived — live refresh families SURVIVE rotation and silently mint fresh access tokens, so nobody is signed out. Routine rotation therefore needs no user notice. **Incident rotation (suspected leak) must additionally revoke every refresh family** or the attacker keeps their session: `UPDATE identity."Identity_RefreshTokens" SET "RevokedAt" = now(), "RevokedReason" = 'incident_rotation' WHERE "RevokedAt" IS NULL;` (owner-approved DB act; then every user signs in again). `kid`-based dual-key remains the recorded follow-up. |
| TOTP encryption key | Do **not** rotate casually: existing platform MFA seeds are encrypted under the current key and there is no re-encryption path yet. Rotation procedure: (1) escrow the current key; (2) schedule a window — platform sign-in breaks for enrolled admins the moment the new key lands; (3) set the new `TOTP_ENCRYPTION_KEY` (or file) and restart; (4) each platform admin re-enrolls MFA (fresh authenticator enrollment; the first admin via the seed ceremony values, blanked again after — startup enforces blanking); (5) verify platform sign-in with password + new TOTP code for every admin before closing the window; (6) destroy the old key only after all admins re-enrolled. | Plan with owner; there is no overlap/dual-key path, so a botched rotation locks platform admins out until re-enrollment. |
| Seed password/token | Single-use ceremony values: blank `SEED_*` after enrollment (startup enforces blanking outside Development). | n/a |
| Backup passphrase | Re-encrypt/rotate per backup tooling; old backups need the old passphrase until they age out. | Keep escrow until last old backup expires. |

Cadence: provider/API keys yearly or on staff change; DB/JWT on
incident or yearly (JWT routine rotation signs nobody out — refresh
families survive; only incident rotation + family revocation does);
FCM key
yearly. Go-live must use fresh values for every secret (including
FCM, monitoring, captcha) — never values that touched a dev
machine, chat, or git history.
