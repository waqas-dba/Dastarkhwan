#!/usr/bin/env bash
# Centralized configuration parity (proposal §4.7/§4.8/§4.9):
#   1. Every operator name in the code config registry
#      (Dastarkhwan.Web/Configuration/ConfigRegistry.cs) is listed in
#      docker-compose.env.example, and every container name is
#      forwarded by docker-compose.yml.
#   2. Every compose ${VAR} is in the registry (no unregistered
#      operator knob) — the reverse direction of check-env-example.sh.
#   3. Caddy @api prefixes cover every API root incl.
#      /notifications /printing /feature-flags /version /runtime-config.
#   4. .gitignore/.dockerignore both cover the secret-file patterns.
#   5. Tracked appsettings carry no ${VAR} placeholders and no
#      Development/SaaS files exist.
#   6. Every ConfigRegistry.SecretFileKeys entry has a forwarded
#      "<Key>File" registry row (operator + container names), so a
#      secret-file key can never exist in code without an operator
#      channel through compose/.env (review P2-5).
#   7. Optional: check-config-parity.sh <publish-dir> asserts no
#      arbitrary-environment appsettings (Production excepted),
#      google-credentials, .env, Development/Local/secrets/key/
#      service-account file shipped.
set -euo pipefail
cd "$(dirname "$0")/.."
fail=0
err() { echo "FAIL: $*"; fail=1; }

registry=Dastarkhwan.Web/Configuration/ConfigRegistry.cs
# Registry rows: P("Key", "required", "OPERATOR", "Container__Key")
operators=$(grep -oE '"[A-Z][A-Z0-9_]{2,}"' "$registry" | tr -d '"' | sort -u)
containers=$(grep -oE '"[A-Za-z]+(__[A-Za-z0-9]+)+"' "$registry" | tr -d '"' | sort -u)

for v in $operators; do
  grep -qE "^$v=" docker-compose.env.example \
    || err "registry operator $v missing from docker-compose.env.example"
done
for c in $containers; do
  grep -qE "^[[:space:]]*$c:" docker-compose.yml \
    || err "registry container key $c not forwarded in docker-compose.yml"
done
for v in $(grep -oE '\$\{[A-Z][A-Z0-9_]*' docker-compose.yml | sed 's/${//' | sort -u | grep -vx VAR); do
  echo "$operators" | grep -qx "$v" \
    || err "compose variable $v is not in the config registry"
done

for prefix in /identity/ /tenants/ /subscription/ /store/ /catalog/ \
    /delivery/ /payments/ /orders/ /onboarding/ /access/ /media/ \
    /platform/ /health/ /domains/ /qr/ /s/ /t/ /notifications/ \
    /printing/ /feature-flags/; do
  grep -q "@api path .*${prefix}\*" deploy/caddy/Caddyfile \
    || err "Caddy @api missing prefix ${prefix}*"
done
for exact in /version /runtime-config; do
  grep -qE "@api path .* ${exact}( |\$)" deploy/caddy/Caddyfile \
    || err "Caddy @api missing exact route $exact"
done

for pattern in '*service-account*.json' 'firebase-adminsdk*.json' \
    'google-credentials*.json' \
    '*.pem' '*.key' '*.p12' '.releases/' 'secrets/' 'appsettings.*.json'; do
  grep -qxF "$pattern" .gitignore \
    || err ".gitignore missing pattern $pattern"
done
for pattern in '**/*service-account*.json' '**/firebase-adminsdk*.json' \
    '**/google-credentials*.json' \
    '**/*.pem' '**/*.key' '**/*.p12' '**/*.pfx' '.releases' \
    '**/appsettings.*.json' '!**/appsettings.Production.json' \
    '**/appsettings.Local.json' '**/secrets.json' 'secrets'; do
  grep -qxF "$pattern" .dockerignore \
    || err ".dockerignore missing pattern $pattern"
done

# SecretFileKeys companions: parse the list out of the registry and
# require a "<Key>File" row for each; the operator/container loops
# above then prove that row is forwarded by compose + env example.
secret_file_keys=$(awk '/SecretFileKeys = new\[\]/,/^    \};/' "$registry" \
  | grep -oE '"[A-Za-z]+(:[A-Za-z]+)+"' | tr -d '"' | sort -u)
[ -n "$secret_file_keys" ] \
  || err "could not parse SecretFileKeys from $registry (parity check would be blind)"
for key in $secret_file_keys; do
  grep -qF "\"${key}File\"" "$registry" \
    || err "SecretFileKeys entry $key has no ${key}File registry row (no compose/env forwarding)"
done

for f in Dastarkhwan.Web/appsettings.json Dastarkhwan.Web/appsettings.Production.json; do
  # Placeholder VALUES only; the word may appear in comments.
  if grep -qE '": *"[^"]*\$\{' "$f"; then
    err "$f contains a \${VAR} placeholder value (expander removed; use env binding)"
  fi
done
[ ! -e Dastarkhwan.Web/appsettings.Development.json ] \
  || err "appsettings.Development.json must not be tracked (use the .example template + User Secrets)"
[ ! -e Dastarkhwan.Web/appsettings.SaaS.json ] \
  || err "appsettings.SaaS.json was deleted; SaaS is not a supported environment"

if [ "${1:-}" != "" ]; then
  publish_dir="$1"
  [ -d "$publish_dir" ] || { echo "FAIL: publish dir $publish_dir not found"; exit 1; }
  bad=$(find "$publish_dir" \( \
      \( -iname 'appsettings.*.json' ! -iname 'appsettings.Production.json' \) \
      -o -iname '*Development*' -o -iname '*Local*' \
      -o -iname 'secrets*.json' -o -iname 'google-credentials*.json' \
      -o -iname '.env' -o -iname '.env.*' \
      -o -iname '*.pem' -o -iname '*.key' \
      -o -iname '*.p12' -o -iname '*.pfx' \
      -o -iname '*service-account*.json' -o -iname 'firebase-adminsdk*.json' \) \
      -print | head -20)
  [ -z "$bad" ] || err "publish output contains forbidden files: $bad"
fi

[ "$fail" = 0 ] && echo "OK: config registry / compose / env example / Caddy / ignore parity"
exit $fail
