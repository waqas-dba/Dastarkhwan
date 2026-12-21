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
# Optional first-admin seed (Development only; blank/remove after):
dotnet user-secrets set "Identity:Seed:Enabled" "true" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminEmail" "<you@example.com>" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminMobile" "<+92...>" --project Dastarkhwan.Web
dotnet user-secrets set "Identity:Seed:AdminPassword" "<dev-only>" --project Dastarkhwan.Web
```

Email in Development is the Console sender (`Email:Provider=Console`
is Development-only and invalid elsewhere). To exercise a real
provider locally, set `Email:Provider` plus that provider's
credentials in User Secrets. Note the asymmetry: provider-conditional
credential validation fails fast at startup OUTSIDE Development; in
Development a real provider with missing credentials passes startup
and fails at first send, so double-check the User Secrets values
before blaming the provider.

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
