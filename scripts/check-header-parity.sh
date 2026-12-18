#!/usr/bin/env bash
# CTO-09: one CSP truth across the three shell surfaces.
#   1. Caddy static handles (deploy/caddy/Caddyfile snippet)
#   2. API shell policy (SecurityHeadersMiddleware, HTML navigations)
#   3. FE meta tag (../fe/vite.config.ts or $FE_DIR/vite.config.ts)
# Meta CSP cannot express frame-ancestors, so that directive is
# stripped before comparing (X-Frame-Options DENY covers it at edge).
# Also asserts the edge sends X-Frame-Options/Permissions-Policy.
set -euo pipefail
cd "$(dirname "$0")/.."
FE_DIR="${FE_DIR:-../fe}"

extract() { grep -oE "default-src 'self';[^\"]*" "$1" | head -1; }
caddy=$(extract deploy/caddy/Caddyfile)
api=$(extract Dastarkhwan.Web/Middleware/SecurityHeadersMiddleware.cs)
[ -n "$caddy" ] && [ -n "$api" ] || { echo "FAIL: shell CSP not found in Caddyfile/middleware"; exit 1; }
[ "$caddy" = "$api" ] || { echo "FAIL: Caddy vs API shell CSP diverge"; echo "caddy: $caddy"; echo "api:   $api"; exit 1; }

grep -q 'X-Frame-Options "DENY"' deploy/caddy/Caddyfile || { echo "FAIL: edge X-Frame-Options missing"; exit 1; }
grep -q 'Permissions-Policy "camera=(), microphone=(), geolocation=(self), payment=()"' deploy/caddy/Caddyfile \
  || { echo "FAIL: edge Permissions-Policy missing/diverged"; exit 1; }
[ "$(grep -c 'import spa_security_headers' deploy/caddy/Caddyfile)" = "2" ] \
  || { echo "FAIL: spa_security_headers must be imported by exactly the 2 static handles"; exit 1; }

if [ -f "$FE_DIR/vite.config.ts" ]; then
  fe=$(extract "$FE_DIR/vite.config.ts")
  expected=$(printf '%s' "$caddy" | sed "s/frame-ancestors 'none'; //")
  [ "$fe" = "$expected" ] || { echo "FAIL: FE meta CSP diverges (modulo frame-ancestors)"; echo "fe:       $fe"; echo "expected: $expected"; exit 1; }
  echo "OK: Caddy = API = FE meta shell CSP (meta minus frame-ancestors)"
else
  echo "OK: Caddy = API shell CSP (FE tree not found at $FE_DIR, meta leg skipped)"
fi
