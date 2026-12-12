# Dastarkhwan — Deployment & Backup/Restore Runbook

**Scope:** single-host deployment of `Dastarkhwan.Web` + PostgreSQL 18 using the
`Dockerfile` and `docker-compose.yml` at the repository root. This runbook closes
audit items OPS-04 (no deployment assets) and OPS-06 (no backup/restore procedure).
It assumes the operator works from a clean checkout of this repository.

**Architecture in one paragraph:** one container runs the web host; one container runs
PostgreSQL 18. All nine modules (Identity, Tenant, Access, Subscription,
Delivery, Store, Catalog, Orders, Payments) share that
single database (`dastarkhwan_db`), each in its own schema (`identity`, `tenant`,
`access`, `subscription`, `delivery`, `store`, `catalog`, `orders`, `payments`) with its own EF Core migrations history table. There is no
separate database per module and nothing else to deploy.

---

## 1. Required environment variables

`docker compose` reads these from the shell environment or from an uncommitted `.env`
file in the repository root. **Never commit a filled-in `.env`, and never put a real
secret in `docker-compose.yml` or any appsettings file.** The compose file fails fast
(`${VAR:?…}`) when a required value is missing.

| Variable | Required | Purpose | How to generate / choose |
|---|---|---|---|
| `POSTGRES_PASSWORD` | Yes | Password of the `dastarkhwan` PostgreSQL owner role (migrations); also embedded in the web app's connection string by compose pre-activation | `openssl rand -base64 24` |
| `POSTGRES_APP_PASSWORD` | Yes (at activation) | Password of the `dastarkhwan_app` PostgreSQL runtime role; used by the web app post-activation (RLS gate D-033) | `openssl rand -base64 24` |
| `JWT_SIGNING_KEY` | Yes | `Identity:Jwt:SigningKey` — signs all access/refresh tokens. Startup fails outside Development if it is missing or still a placeholder | `openssl rand -base64 48` (32+ bytes) |
| `TOTP_ENCRYPTION_KEY` | Yes | `Identity:PlatformTotp:EncryptionKey` — encrypts platform-admin TOTP seeds. Must be a **dedicated** key, never the JWT key (IDN-01); startup refuses to run outside Development without it | `openssl rand -base64 32` (exactly 32 bytes, base64) |
| `PLATFORM_HOST` | Yes | `Platform:Host` — the only host name on which `/platform/*` answers (D-024, fail-closed). A value without a port matches any port | The admin host name for this deployment, e.g. `admin.example.com`; for a local smoke test, `localhost` |
| `CORS_ORIGIN` | No (default `https://app.example.com`) | `Cors:AllowedOrigins[0]` — first browser origin allowed to call the API. An empty list blocks all browsers in Production (the app logs a warning) | The real storefront/app origin |
| `WEB_PORT` | No (default `8080`) | Host port mapped to the web container | Change only to avoid a clash or to sit behind a proxy |
| `SMTP_USERNAME` / `SMTP_PASSWORD` | For email | Expand the `${SMTP_USERNAME}` / `${SMTP_PASSWORD}` placeholders in `appsettings.Production.json` (Email provider is `Smtp` in Production) | From the mail provider; also override `Email__Smtp__Host` / `Email__Smtp__Port` via environment if the provider is not the placeholder host |

Example `.env` (values are placeholders — replace before use). The same six
variables ship as a ready-to-copy template in `docker-compose.env.example`
beside `docker-compose.yml` (audit F-13; the repository-root `.env.example` is
the separate development/user-secrets template and is not the compose file):

```dotenv
POSTGRES_PASSWORD=<generated>
POSTGRES_APP_PASSWORD=<generated>
JWT_SIGNING_KEY=<generated>
TOTP_ENCRYPTION_KEY=<generated>
PLATFORM_HOST=admin.example.com
CORS_ORIGIN=https://app.example.com
```

Losing `TOTP_ENCRYPTION_KEY` or `JWT_SIGNING_KEY` after go-live is destructive:
existing platform TOTP seeds become undecryptable (every platform admin must re-enrol
MFA) and all issued tokens are invalidated. Store both in the same secrets manager as
the database password, and back them up with it.

---

## 2. Deploy (first time)

```bash
git clone <repo> && cd Dastarkhwan
# create .env as in §1 (chmod 600 .env)
docker compose build
docker compose up -d db        # database first; wait until it reports healthy
```

Then apply migrations (§3) — **the web app will not start until this is done** — and:

```bash
docker compose up -d
curl -f http://localhost:8080/health/live    # {"status":"live"}
curl -f http://localhost:8080/health/ready   # {"status":"ready"} = all nine schemas reachable
```

`/health/ready` returning 503 means at least one module database is unreachable; check
`docker compose logs web` and `docker compose logs db`.

### Updating an existing deployment

```bash
git pull
docker compose build
# apply any new migrations (§3) BEFORE starting the new web container
docker compose up -d
```

Rolling back the application is `git checkout <previous-commit>` + the same steps, but
**rolling back a migration (downgrade) is a separate, destructive operation that
requires explicit Project Owner approval** — prefer rolling the app back only, after
confirming the older build tolerates the newer schema.

### First platform administrator

Seeding is disabled by default and must stay disabled in Production appsettings. For
the one-time bootstrap ceremony only, set `Identity__Seed__Enabled=true` plus
`Identity__Seed__AdminEmail` / `Identity__Seed__AdminPassword` in the environment,
start the web container once, confirm the admin can sign in on the platform host, then
**remove those variables and restart**. Never leave seed variables set.

---

## 3. The migrate gate, and how to apply migrations

Outside Development the host **never migrates on startup**. On boot it checks every
module database and refuses to start when:

- the database is unreachable, or
- any module has pending migrations ("Apply migrations as a deployment step before
  starting the application").

(In Development only, the host auto-migrates all nine contexts on startup — never rely
on that in a deployed environment.)

**Run migrations as the owner role `dastarkhwan`** (as the commands below do).
This matters beyond tidiness: the runtime role's default-privilege grants
attach to the role that creates each table (RLS plan §4, audit F-17), so a
table created by any other role silently receives no `dastarkhwan_app` grants.
After creating the app role at activation, verify the grants with the query in
the plan's Activation Checklist §9 step 2.

Apply migrations as an explicit deployment step, before `docker compose up -d web`,
using the shipped script — **the context order is load-bearing** (audit F-03):
Delivery's Initial migration backfills delivery settings/jobs/history from the
legacy Store/Orders columns, and the later Store/Orders migrations drop those
columns. Running Store/Orders before Delivery succeeds silently and **loses
that data**. The enforced order, matching
`StartupComposition.ValidateDatabaseAsync`, is:

**Identity → Tenant → Access → Subscription → Delivery → Store → Catalog → Orders → Payments**
(Payments last: its initial migration backfills COD rows from delivery orders, D-149)

Run it in a one-off SDK container joined to the stack's network (the database
is not published on a host port, by design), from the repository root:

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

`scripts/migrate.sh` runs the nine `dotnet ef database update` commands in
the enforced order and stops at the first failure. Each module project is its
own startup project because each ships an `IDesignTimeDbContextFactory` (see
`commands.txt` §1). All nine must succeed before the web container will pass
its gate. On a legacy database (pre-Delivery-extraction data present), take a
backup first (§5) and rehearse this exact script against a restored copy
before running it on production.

**Irreversible migrations (F-12):** several migrations drop columns
(Urdu values — D-151, the only data loss of that decision — manual-transfer
toggle, legacy delivery columns). Down migrations are **not** a production
restore path. Before migrating any database that matters: take a backup,
verify it restores (§5 drill), then migrate. Case-insensitive unique
indexes (C-A14) fail loudly if legacy case-variant duplicates exist —
resolve the duplicates and re-run; nothing is silently merged.

## 4. Production checklist (OPS-07 / WEB-03 / SEC-07)

The shipped `appsettings.Production.json` still contains `example.com` placeholders by
design — they are replaced by the environment variables in §1, not by editing the file.
Before calling a deployment live, confirm:

- [ ] `.env` exists, is `chmod 600`, is not committed, and every §1 "Yes" row is set to a
      real generated value (no `example.com`, no placeholder passwords anywhere).
- [ ] `PLATFORM_HOST` is the real admin host, and platform traffic reaches the app
      **only** through the reverse proxy that owns that host.
- [ ] **Proxy contract (WEB-03):** platform-host security relies on the proxy. The proxy
      in front of the platform host must *strip/replace* any client-supplied
      `X-Forwarded-Host` and set it itself, and its address must be listed in
      `ForwardedHeaders:KnownProxies` (env: `ForwardedHeaders__KnownProxies__0=<proxy-ip-or-cidr>`).
      Without this, `/platform/*` must be considered unexposed — do not publish the web
      port directly for platform use.
- [ ] TLS is terminated at the reverse proxy (the compose stack itself serves plain
      HTTP on `WEB_PORT`); HSTS is enabled by the app.
- [ ] `CORS_ORIGIN` (and any `Cors__AllowedOrigins__N`) match the real browser origins.
- [ ] SMTP variables are set and a test email (password reset) has been received.
- [ ] A backup (§5) has been taken and a restore drill (§7) has been performed at least
      once on this stack.

### Go-live gates — hard blockers for the first production deployment with real tenant data

The checklist above makes a deployment *work*. The gates below make it *allowed*.
Each is a hard gate: the first production deployment that carries real tenant data
must not proceed until every gate is passed and its verification has been observed.
Development and staging with non-production data are never gated.

- [ ] **RLS implemented and verified (D-033).** The PostgreSQL row-level-security
      policies in `docs/RLS-IMPLEMENTATION-PLAN.md` are applied, the web app connects
      as the non-owner runtime role (not the `dastarkhwan` owner), and
      `Access:Rls:Enabled` is `true`. *Verify:* the plan's PostgreSQL verification
      suite is green in CI, and a spot check as the runtime role with no session
      variables set returns zero rows from a tenant table.
- [ ] **Secrets rotated.** The live `JWT_SIGNING_KEY`, `TOTP_ENCRYPTION_KEY`,
      `POSTGRES_PASSWORD`, `POSTGRES_APP_PASSWORD`, and the bootstrap seed-admin password are fresh values
      generated for production (§1) — not any value that has ever appeared in the
      Git history, which must be treated as compromised. *Verify:* each value was
      generated at go-live time per §1, the seed variables were removed after the
      bootstrap ceremony (§2), and the first platform admin has changed/signed in
      with the production credentials.
- [ ] **Platform host and first-admin MFA live.** `PLATFORM_HOST` is the real admin
      host, the proxy contract above is in place, and the first platform
      administrator has signed in on the platform host and enrolled TOTP.
      *Verify:* a sign-in on the platform host completes the TOTP challenge, and
      `/platform/*` does not answer on the application host.

---

## 5. Backup

One database holds everything, so one logical dump is a complete backup. Take dumps
with `pg_dump` in **custom format** (`-Fc`: compressed, supports selective and
parallel restore) from inside the running stack — no host port or local PostgreSQL
install needed:

```bash
mkdir -p backups
docker compose exec -T db pg_dump -U dastarkhwan -d dastarkhwan_db -Fc \
  > backups/dastarkhwan-$(date +%F-%H%M).dump
```

Policy:

- **Schedule:** nightly, plus a manual dump immediately before every deployment and
  every migration run.
- **Retention:** keep the last 7 nightly dumps on the host and copy each dump off the
  host (object storage or a second machine) the same night — a backup that only exists
  on the deployment host is not a backup. Keep the last 4 weekly dumps off-site.
- **RPO:** up to 24 hours of data (nightly cadence). **RTO:** restore of a dump of
  this size is minutes; the full procedure in §6 is under an hour including checks.
- Also back up the `.env` secrets (§1) in the secrets manager — a database restore
  without the matching `TOTP_ENCRYPTION_KEY` loses platform MFA.

Verify every dump is non-empty and readable before relying on it (`pg_restore`
without a file argument reads the archive from stdin, which the host redirect feeds
through `docker compose exec`):

```bash
docker compose exec -T db pg_restore --list < backups/<file>.dump | head
```

---

## 6. Restore

> ⚠️ Restoring **overwrites** the current database. Per the repository's house rules
> this is a destructive operation: it requires explicit Project Owner approval, a
> positively identified target (host, database name, environment), and a fresh backup
> of the current state first (§5) so the restore itself can be undone.

```bash
# 1. Stop the writers
docker compose stop web

# 2. Safety backup of the current state
docker compose exec -T db pg_dump -U dastarkhwan -d dastarkhwan_db -Fc \
  > backups/pre-restore-$(date +%F-%H%M).dump

# 3. Restore (--clean drops existing objects first; --if-exists keeps it idempotent)
docker compose exec -T db pg_restore -U dastarkhwan -d dastarkhwan_db \
  --clean --if-exists --no-owner < backups/<chosen>.dump

# 4. Bring the app back and verify
docker compose up -d web
curl -f http://localhost:8080/health/ready
```

`--no-owner` keeps the restore working when it runs as the `dastarkhwan` role that owns
the compose database. After step 4, sign in as a tenant user and as a platform admin
and confirm recent records (an order of the day, the newest subscription invoice) look
as expected for the dump's timestamp — data is only as fresh as the dump.

**Full-host loss:** on a fresh host, `git clone`, recreate `.env` from the secrets
manager, `docker compose up -d db`, then run step 3 against the new (empty) database —
omit `--clean --if-exists` on an empty target — then §3 migrations are **not** needed
(the dump already contains the migrated schema and history tables), and start the web
container.

---

## 7. Restore drill (do this before go-live, then quarterly)

A backup that has never been restored is a hope, not a backup. Drill, on the staging
stack or a throwaway compose project (`docker compose -p drill up -d db`):

1. Take a production dump per §5 and copy it to the drill host.
2. Restore it per §6 into the empty drill database.
3. Start the web container against the drill database with the **same** `.env` secrets.
4. Verify: `/health/ready` is green, a known tenant can sign in, plan/invoice counts
   match the source (`SELECT count(*) FROM subscription."SUB_Invoices";` on both sides).
5. Record the drill: date, dump file, who ran it, result — one line in the operations
   log. A failed drill is a P1 incident against the backup policy, not a footnote.

---

## 8. Known limits of this minimum stack

- Single host, single PostgreSQL 18 container: no failover, no point-in-time recovery
  (PITR/WAL archiving is future work — the RPO above is the accepted trade-off).
- TLS, proxying, and log shipping are the operator's reverse-proxy concern (§4);
  application logs are the containers' stdout (`docker compose logs`).
- Row-level security stays off in this stack (`Access:Rls:Enabled`, default off)
  until the D-033 go-live gate is executed — see the go-live gates in §4 and
  `docs/RLS-IMPLEMENTATION-PLAN.md`. The policy migrations now exist (D-079);
  turning the flag on before they are **applied**, the app role is created, and
  the connection string points at it is not a supported state — activation is
  the plan's §9 checklist, in order, not a flag flip.
