# Development Setup — Configuration & Secrets

Centralized configuration standard (owner-approved 2026-12-21).
Production/VPS rules and the rotation runbook live in
`docs/deployment/DEPLOYMENT.md`. The code-owned registry of every
operator-facing setting (class, requiredness, operator name) is
`Dastarkhwan.Web/Configuration/ConfigRegistry.cs`;
`scripts/check-config-parity.sh` keeps registry, compose, env
example, Caddy prefixes and ignore files in step.

## Environments

Supported `ASPNETCORE_ENVIRONMENT` values: `Development`, `Staging`,
`Production`. Any other name — including the retired `SaaS` and
`Testing` — refuses startup, so production posture checks cannot be
skipped by a typo or a quasi-production environment (`Testing` would
skip Production-only legs such as the RequireMfa hard check; no test
host in this repo uses it — WebHttpHost runs Development). A future
test host that genuinely needs `Testing` opts in explicitly with
`DASTARKHWAN_ALLOW_TESTING_ENVIRONMENT=true`; never set that on a
deployed host. `appsettings.SaaS.json` was deleted.

## Precedence (standard ASP.NET, no custom expansion)

1. `appsettings.json` — non-secret structure/defaults; secret-shaped
   keys present-but-empty.
2. `appsettings.{Environment}.json` — `appsettings.Production.json`
   is committed non-secret posture only. `appsettings.Development.json`
   is **not tracked**: copy `appsettings.Development.example.json` to
   `appsettings.Development.json` locally (gitignored, excluded from
   publish). This copy is **required** against an existing
   policy-bearing local database: the template carries the
   `Access:Rls:Enabled=true` leg, and without it tenant queries
   return no rows. Treat it as required for existing local databases,
   optional only on a fresh one.
3. User Secrets — Development only, the home for dev secrets.
4. Environment variables (`Section__Key` form).
5. Command line.

There is no `${VAR}` placeholder expansion (the expander was
removed): a placeholder-shaped value in any key refuses startup
naming the key. Crown-jewel secrets may instead come from mounted
files via the `<Key>File` companion settings (production; see
DEPLOYMENT.md); a secret-file value wins over environment AND
command-line values (file overrides apply last).

Development defence: Development against a non-local database host
or a non-local `Email:BaseUrl` refuses startup — that combination
is how a production host accidentally runs with dev posture. This
includes a Docker-network database (`Host=db`): local compose-based
dev must either publish the DB port and connect via `127.0.0.1`, or
run the app itself in compose as `Staging`/`Production` posture —
Development will not accept `Host=db`.

## Local secrets: User Secrets (never appsettings.Development)

```bash
dotnet user-secrets set "ConnectionStrings:Default" "Host=127.0.0.1;Database=dastarkhwan_db;Username=dastarkhwan;Password=<dev-only>" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Jwt:SigningKey" "<dev-only 32+ byte random>" --project Dastarkhwan.Web
# Stable table QR cards (print-same/reprint): dev-only key, 32+ bytes.
dotnet user-secrets set "Store:TableQr:DerivationKey" "<dev-only 32+ byte random>" --project Dastarkhwan.Web
# Optional first-admin seed (Development only; blank/remove after):
dotnet user-secrets set "Identity:Seed:Enabled" "true" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminEmail" "<you@example.com>" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminMobile" "<+92...>" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminPassword" "<dev-only>" --project Dastarkhwan.Web
```

### Email in Development: Mailpit (or the console fallback)

Local development email normally goes to **Mailpit**, a local SMTP sink
with a web inbox:

- Start it: `docker start dastarkhwan-mailpit`
  (first time only: `docker run -d --name dastarkhwan-mailpit --restart unless-stopped -p 127.0.0.1:1025:1025 -p 127.0.0.1:8025:8025 axllent/mailpit:latest`)
- Inbox: `http://localhost:8025`
- SMTP: `127.0.0.1:1025` (IPv4 loopback), no authentication, no TLS
- Both ports are published on loopback only; never expose them publicly.

Copy `appsettings.Development.example.json` to
`appsettings.Development.json` (gitignored) to get the Mailpit `Email`
block (`Provider: Smtp`, `Smtp:Host 127.0.0.1`, `Port 1025`,
`EnableSsl false`, empty credentials). Mailpit needs no credentials, but
`Email:Smtp:FromEmail` is still required; a half-configured SMTP posture
fails fast at startup. Production is unaffected: outside Development the
Smtp provider still requires the full credential set, and the shipped
`appsettings.json`/`appsettings.Production.json` never point at Mailpit.

With `Email:Provider=Console` (the shipped default, and the fallback when
Mailpit is not configured) there is no mailbox: verification and
password-reset "emails" are printed to the **backend console** as a
`DEV ONLY EMAIL (not sent)` block. To verify a dev account either way:
register in the frontend, then open the link from the Mailpit inbox (or
copy the full `Link :` line from the console block) —
`http://localhost:5173/verify-email?token=...` built on `Email:BaseUrl`.
Password reset works the same way (`/reset-password?token=...`). Tokens
appear in the dev mailbox/console **only** in Development; outside
Development the real provider senders never log the token, the link, or
the recipient.

Automated tests may instead opt in to the Development-only token
endpoints: set `Dev__EnableTokenEndpoints=true` (environment variable;
`Dev:EnableTokenEndpoints` in configuration) and call
`GET /dev/verification-token?email=<email>` or
`GET /dev/password-reset-token?email=<email>` from loopback. They are
mapped only when the environment IsDevelopment AND that opt-in is
true, answer loopback callers only, and do not exist outside
Development. A human doing a manual retest does not need them — the
console link above is the normal path.

To exercise a real provider (Smtp/SendGrid/Mailgun), run a
non-Development environment (e.g. `Staging`) with `Email:Provider`,
that provider's credentials, and an `https` `Email:BaseUrl`;
provider-conditional credential validation then fails fast at
startup if anything is missing. (The credential-less Mailpit sink
above is the Development-only exception.)

### Firebase / FCM in Development

The service-account file lives **outside the repo** (ignore rules
cover `*service-account*.json` / `firebase-adminsdk*.json` as a
safety net, not as permission to keep it in the tree):

```bash
dotnet user-secrets set "Notifications:Push:Enabled" "true" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:ApiKey" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:AuthDomain" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:ProjectId" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:MessagingSenderId" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:AppId" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:VapidKey" "<public>" --project Dastarkhwan.Web
dotnet user-secrets set "Notifications:Push:ServiceAccountPath" "<path outside repo>/firebase-service-account.json" --project Dastarkhwan.Web
```

`Enabled=true` with anything missing/invalid (including a
service-account project mismatch or unpinned `token_uri`) refuses
startup naming the keys. `Enabled=false` is cleanly off. Inline
`ServiceAccountJson` no longer exists.

### Stable table QR derivation key

Table QR cards are stable: printing again returns the **same** card,
so a reprint never kills the cards already on tables. That needs one
server secret, `Store:TableQr:DerivationKey` (at least 32 bytes):

- Generate once: `openssl rand -base64 48`.
- Local: User Secrets (above). Production: the protected operator
  env (`TABLE_QR_DERIVATION_KEY` in the uncommitted `.env`, forwarded
  as `Store__TableQr__DerivationKey`) or the VPS secret store. Never
  commit a real value; `appsettings.json` ships it empty.
- Missing/short key: table QR print/issue/Change QR answer
  `503 store.qr_key_not_configured`. Nothing else breaks — old-style
  (legacy) cards keep validating, because validation only checks the
  stored hash and never needs the key.
- **Do not rotate it casually.** After a key change, printed stable
  cards keep working for guests, but reprinting one answers
  `409 store.qr_key_changed` until the owner uses **Change QR** once
  for that table (which makes a new card under the new key; the old
  printed card then stops working).

## Public runtime config

Platform hosts and map providers are backend-served public config:
`GET /runtime-config` returns
`{platformHosts, map:{tileUrl, tileAttribution, geocodingUrl}}`
from `Platform:Host(s)` and the `Map` section (free OSM/Nominatim
defaults in `appsettings.json`; override with `Map__TileUrl` etc.).
Nothing secret may ever be added to that payload.

## Rules that do not bend

- No real secret in git, in the frontend, in logs, or in a Docker
  build arg. GitHub holds zero production secrets.
- Unique keys per machine/environment; generate, never invent
  memorable values.
- A missing required secret is a startup failure naming the exact
  key/operator variable — fix the configuration, never weaken the
  validation.
