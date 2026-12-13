# Deployment architecture (Phase 2 Lane C)

Single small host, three containers, one public ingress:

```
internet ──80/443──▶ caddy ──compose network──▶ web:8080 (API, no published port)
                        │                            │
                        ├─ /srv/spa (FE dist, ro)    ├─ db:5432 (PostgreSQL 18, no published port)
                        └─ TLS: Let's Encrypt        └─ /app/media (web-media volume)
                           + on-demand certs for
                             tenant custom domains
```

## Why Caddy (not nginx)

Both are open-source and free. Caddy wins for this product at this
budget because the hard parts are built in, not bolted on:

- **Automatic HTTPS** for the app/platform hosts — no certbot cron, no
  renewal scripts to forget.
- **On-demand TLS** for tenant custom domains (D-150): a certificate is
  issued the first time a verified domain is visited, gated by the
  API's `GET /internal/tls-ask` so arbitrary DNS pointers cannot mint
  certificates. With nginx this needs a separate ACME client plus
  per-domain config generation and reloads.
- **One small static binary** (~40 MB image, tens of MB RAM), HTTP/2+3,
  zstd/gzip, and a config file an operator can actually read.
- The frontend **dev server (Vite) is not a production server** and is
  never used here: Caddy serves the built `dist/` as static files with
  SPA history fallback and immutable caching for hashed assets.

## Routing contract

The API has no `/api` prefix. Caddy proxies every API root
(`/identity /tenants /subscription /store /catalog /delivery /payments
/orders /onboarding /access /media /platform /health /domains /qr /s
/t /og-default.png`) to the API same-origin and serves everything else
from the SPA build. Consequences:

- **SPA client routes must never reuse an API root segment** (the dev
  Vite proxy already enforces the same split).
- `/s/*` and `/t/*` go to the API on purpose: its share-preview
  middleware answers navigations/crawlers with the SPA shell
  (`wwwroot/index.html` — the same `dist/` mounted read-only beside the
  API) plus per-store preview tags, while JSON fetches pass through
  (D-144).
- `/platform/*` is refused (404) at the edge on the app host and on
  custom domains; it answers only on `PLATFORM_HOST`, where the API
  additionally requires the trusted-proxy peer, the forwarded host, a
  platform token and MFA.
- `/internal/*` (the TLS ask endpoint) is **never proxied**; Caddy
  calls it container-to-container.

## Forwarded headers, cookies, HSTS

Caddy **replaces** `X-Forwarded-For` (single client IP — rate-limit
partitions stay per-user), `X-Forwarded-Host` and `X-Forwarded-Proto`,
and strips `X-Tenant-Id`. The API trusts forwarded headers only from
Caddy's fixed compose-network address (`172.28.0.10`,
`ForwardedHeaders__KnownProxies__0`), and refuses to start outside
Development without a trusted proxy configured. Exactly **one** proxy
hop is supported: putting a CDN in front changes client-IP attribution
and platform ingress and must be re-reviewed, not just added.

TLS terminates at Caddy; the API sees `https` via the forwarded proto,
so the Secure/HttpOnly refresh cookie, HSTS (90 days,
includeSubDomains, no preload — correct while tenant domains come and
go) and HTTPS redirection all behave as designed. Plain HTTP redirects
to HTTPS for every host including custom domains.

Request bodies are capped at 7 MB at the edge (media upload is the
largest legitimate body: 5 MB file + framing; JSON keeps the API's
1 MB ceiling), body-read timeout 30 s, upstream response-header
timeout 60 s. There are **no WebSockets/SignalR** in the product
(verified: no hubs in either tree), so no upgrade handling is needed;
Caddy would proxy them transparently if that ever changes.

## Custom domains

Tenant DNS points at this server (A/AAAA, or CNAME to the app host).
Verification (TXT proof) and activation happen in the platform portal;
only an Active, primary, entitled domain resolves in the API **and**
passes the TLS ask gate, so its certificate is issued on first visit.
`www`/apex are separate hosts: register and verify each one the tenant
wants to serve (no wildcard certificates — they would need DNS-01 and
a DNS-provider credential on the server).

## Media

Uploads live in the `web-media` named volume at `/app/media`
(`Media__StoragePath`), written atomically with 0640/0750 permissions,
validated by magic bytes with a 5 MB default ceiling, served only
through the API's private-by-default media endpoints. URLs
(`/media/files/{tenantScope}/{guid}.{ext}`) are unchanged. The volume
is part of every backup set (`deploy/backup/`).

## Migrations & health

Migrations are a deployment step, never automatic outside Development:
the API refuses to start with pending migrations. Apply them in the
enforced order with `scripts/migrate.sh` before starting the new web
container (DEPLOYMENT.md §3). Health: container healthchecks probe
`/health/live` (web), `pg_isready` (db) and Caddy's admin API;
`/health/ready` (all nine schemas) is the external uptime check —
point a free external monitor at `https://<APP_HOST>/health/ready`
plus a host disk-usage alert (media + logs + DB share one disk; log
rotation is configured in compose).

## Files

| Path | What |
|---|---|
| `docker-compose.yml` | db + web + caddy, volumes, fixed proxy address, full env forwarding |
| `docker-compose.env.example` | every operator variable, grouped and explained |
| `deploy/caddy/Caddyfile` | TLS, routing, forwarded-header contract |
| `deploy/spa-placeholder/` | honest placeholder until `FE_DIST_PATH` points at a real build |
| `deploy/backup/` | backup/restore scripts, scheduling, drill |
| `docs/deployment/DEPLOYMENT.md` | the operator runbook (env reference, ceremony, gates) |
