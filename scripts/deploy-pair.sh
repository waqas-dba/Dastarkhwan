#!/usr/bin/env bash
# CTO-10: build/tag/record a BE+FE release PAIR, health-gate it, and
# roll both back together. Operator-run on the deploy host; this
# script never touches secrets (compose .env stays operator-owned).
#
#   FE_DIR=../Dastarkhwan-Web scripts/deploy-pair.sh deploy
#   scripts/deploy-pair.sh rollback          # previous recorded pair
#   scripts/deploy-pair.sh status
#   DRY_RUN=1 scripts/deploy-pair.sh deploy  # print, change nothing
#
# Release state: .releases/<tag>/{manifest.json,fe-dist/} + .releases/current
set -euo pipefail
cd "$(dirname "$0")/.."
FE_DIR="${FE_DIR:-../Dastarkhwan-Web}"
REL=.releases; mkdir -p "$REL"
run() { if [ "${DRY_RUN:-}" = 1 ]; then echo "DRY: $*"; else "$@"; fi; }
health() { # gate on the API container itself, not the public edge
  for i in $(seq 1 30); do
    docker compose exec -T web curl -fsS http://localhost:8080/health/ready >/dev/null 2>&1 && return 0
    sleep 2
  done; echo "FAIL: /health/ready not green after 60s" >&2; return 1; }
apply() { # $1=tag $2=fe_dist_path
  run env DK_RELEASE_TAG="$1" FE_DIST_PATH="$2" docker compose up -d web caddy
  [ "${DRY_RUN:-}" = 1 ] || health
}
case "${1:-}" in
deploy)
  be_sha=$(git rev-parse --short HEAD); fe_sha=$(git -C "$FE_DIR" rev-parse --short HEAD)
  tag="$(date +%Y%m%d%H%M%S)-be${be_sha}-fe${fe_sha}"
  echo "Release pair: $tag"
  run docker build -t "dastarkhwan-web:$tag" .
  run npm --prefix "$FE_DIR" ci; run npm --prefix "$FE_DIR" run build
  run mkdir -p "$REL/$tag"; run cp -r "$FE_DIR/dist" "$REL/$tag/fe-dist"
  if [ "${DRY_RUN:-}" != 1 ]; then
    printf '{"tag":"%s","be":"%s","fe":"%s","at":"%s"}\n' "$tag" "$be_sha" "$fe_sha" "$(date -Is)" > "$REL/$tag/manifest.json"
    [ -f "$REL/current" ] && cp "$REL/current" "$REL/previous" || true
  fi
  apply "$tag" "./$REL/$tag/fe-dist" || { echo "Health gate failed; rolling back" >&2; "$0" rollback; exit 1; }
  [ "${DRY_RUN:-}" = 1 ] || echo "$tag" > "$REL/current"
  [ "${DRY_RUN:-}" = 1 ] && echo "DRY RUN complete: nothing changed" || echo "Deployed pair $tag (health green)";;
rollback)
  [ -f "$REL/previous" ] || { echo "No previous release recorded" >&2; exit 1; }
  tag=$(cat "$REL/previous"); echo "Rolling back pair to $tag"
  apply "$tag" "./$REL/$tag/fe-dist"
  [ "${DRY_RUN:-}" = 1 ] || { cp "$REL/current" "$REL/rolled-back-from" 2>/dev/null || true; echo "$tag" > "$REL/current"; }
  echo "Rolled back to $tag (BE image + FE dist together)";;
status)
  echo "current:  $(cat "$REL/current" 2>/dev/null || echo none)"
  echo "previous: $(cat "$REL/previous" 2>/dev/null || echo none)"
  cat "$REL/$(cat "$REL/current" 2>/dev/null)/manifest.json" 2>/dev/null || true;;
*) echo "usage: $0 deploy|rollback|status" >&2; exit 2;;
esac
