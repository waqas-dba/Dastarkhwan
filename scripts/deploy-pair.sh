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
# P1 deploy hardening (OPS-04):
#   * Pre-deploy backup: deploy runs deploy/backup/backup.sh first and
#     refuses to continue if it fails. SKIP_BACKUP=1 overrides with a
#     loud warning (first install on an empty host only).
#   * Off-host artifact: set DK_IMAGE=<registry/image:tag> (built and
#     pushed elsewhere) and FE_DIST_PREBUILT=<dir> to pull/adopt
#     artifacts instead of building on the production host. Without
#     them the script builds locally as before.
#   * Migration-aware rollback: after applying migrations for a
#     release run `scripts/deploy-pair.sh mark-migrated`, or declare
#     them up front: MIGRATIONS_APPLIED=1 scripts/deploy-pair.sh deploy
#     records the marker on the NEW release before the health gate.
#     Deploy records the new tag in .releases/pending before applying
#     it, so the health-gate auto-rollback checks the NEW release's
#     marker (current still names the old pair until the gate passes
#     — checking it bypassed the guard). mark-migrated likewise marks
#     the pending release when one exists. Rollback (auto or manual)
#     refuses while the marker stands until the operator confirms the
#     older build tolerates the newer schema (or restores the
#     pre-deploy backup):
#     ROLLBACK_CONFIRM=schema-compatible scripts/deploy-pair.sh rollback
#     A migration downgrade is never run by this script.
#   * Manifest: each release records the pre-deploy backup set and
#     the image id/digest (when the registry provides one) beside the
#     tag and SHAs, so a rollback can name its restore floor exactly.
#
# Release state: .releases/<tag>/{manifest.json,fe-dist/} + .releases/current
set -euo pipefail
cd "$(dirname "$0")/.."
FE_DIR="${FE_DIR:-../Dastarkhwan-Web}"
REL=.releases; mkdir -p "$REL"
run() { if [ "${DRY_RUN:-}" = 1 ]; then echo "DRY: $*"; else "$@"; fi; }
# Centralized configuration gates (proposal §4.3/§4.9): refuse a
# deploy whose operator .env or secret files are world-readable, and
# run the config parity script before building anything.
# Compose resolves ${SECRETS_DIR:-./secrets} from the shell
# environment first, then the operator .env (docker-compose.env.example
# documents it there). The permission gate must resolve it the same
# way or the documented configuration bypasses the check entirely
# (review P2-1). Values containing $ interpolation cannot be resolved
# here exactly as compose would, so they fail closed.
resolve_secrets_dir() {
  if [ -n "${SECRETS_DIR:-}" ]; then
    printf '%s' "$SECRETS_DIR"; return 0
  fi
  local line value=""
  if [ -f .env ]; then
    # Last assignment wins, matching compose .env parsing; tolerate
    # leading whitespace, an export prefix, and single/double quotes.
    while IFS= read -r line || [ -n "$line" ]; do
      if printf '%s' "$line" \
          | grep -qE '^[[:space:]]*(export[[:space:]]+)?SECRETS_DIR[[:space:]]*='; then
        value=$(printf '%s' "$line" \
          | sed -nE 's/^[[:space:]]*(export[[:space:]]+)?SECRETS_DIR[[:space:]]*=[[:space:]]*//p')
      fi
    done < .env
    value=$(printf '%s' "$value" | sed -E 's/[[:space:]]+$//')
    case "$value" in
      \"*) value=${value#\"}; value=${value%%\"*} ;;  # quoted, maybe + comment
      \'*) value=${value#\'}; value=${value%%\'*} ;;
      *' #'*) value=${value%%' #'*} ;;  # unquoted inline comment
    esac
  fi
  printf '%s' "${value:-./secrets}"
}
check_secret_permissions() {
  local bad=0 f mode
  for f in .env; do
    [ -e "$f" ] || continue
    mode=$(stat -c '%a' "$f" 2>/dev/null || stat -f '%Lp' "$f")
    case "$mode" in 600|400) ;; *) echo "FAIL: $f mode $mode is group/world-accessible; chmod 600 $f" >&2; bad=1;; esac
  done
  local secrets_dir
  secrets_dir=$(resolve_secrets_dir)
  case "$secrets_dir" in
    *'$'*)
      echo "FAIL: SECRETS_DIR contains \$ interpolation the permission gate cannot resolve; set it to a plain path in the shell or .env" >&2
      return 1 ;;
  esac
  if [ -d "$secrets_dir" ]; then
    mode=$(stat -c '%a' "$secrets_dir" 2>/dev/null || stat -f '%Lp' "$secrets_dir")
    case "$mode" in 700|750) ;; *) echo "FAIL: $secrets_dir mode $mode; chmod 700 $secrets_dir" >&2; bad=1;; esac
    while IFS= read -r f; do
      [ -n "$f" ] || continue
      mode=$(stat -c '%a' "$f" 2>/dev/null || stat -f '%Lp' "$f")
      case "$mode" in 600|400|640|440) ;; *) echo "FAIL: secret file $f mode $mode; chmod 600 (or 640 group) $f" >&2; bad=1;; esac
    done <<EOF
$(find "$secrets_dir" -type f 2>/dev/null)
EOF
  fi
  return $bad
}
# Publish-output assertion: the built image must not contain local/dev
# config or key material (csproj exclusions + .dockerignore are the
# mechanism; this is the proof on the actual artifact).
assert_image_clean() { # $1=image tag
  [ "${DRY_RUN:-}" = 1 ] && { echo "DRY: assert publish output clean in dastarkhwan-web:$1"; return 0; }
  local listing
  # Fail closed (review P2-3): if the inspection itself cannot run
  # (missing image/sh, daemon error, unreadable tree) the deploy
  # stops — an empty listing from a failed command is not proof.
  # No depth cap: publish output is flat today, but a nested
  # wwwroot/media copy must not hide a planted file either.
  # Forbidden set mirrors check-config-parity.sh publish assertion:
  # any appsettings.*.json except Production, google-credentials,
  # .env files, dev/local/secrets/key/service-account material.
  if ! listing=$(docker run --rm --entrypoint sh "dastarkhwan-web:$1" -c \
      'find /app \( \( -iname "appsettings.*.json" ! -iname "appsettings.Production.json" \) -o -iname "*Development*" -o -iname "*Local*" -o -iname "secrets*.json" -o -iname "google-credentials*.json" -o -iname ".env" -o -iname ".env.*" -o -iname "*.pem" -o -iname "*.key" -o -iname "*.p12" -o -iname "*.pfx" -o -iname "*service-account*.json" -o -iname "firebase-adminsdk*.json" \) -print' 2>&1); then
    echo "FAIL: could not inspect image dastarkhwan-web:$1 for forbidden config/key files:" >&2
    echo "$listing" >&2; return 1
  fi
  if [ -n "$listing" ]; then
    echo "FAIL: image dastarkhwan-web:$1 contains forbidden config/key files:" >&2
    echo "$listing" >&2; return 1
  fi
  echo "Publish assertion OK: no dev/local/secret/key files in dastarkhwan-web:$1"
}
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
  be_sha=$(git rev-parse --short HEAD); fe_sha=$(git -C "$FE_DIR" rev-parse --short HEAD 2>/dev/null || echo prebuilt)
  tag="$(date +%Y%m%d%H%M%S)-be${be_sha}-fe${fe_sha}"
  # Release id YYYY.MM.DD.N (N = time of day, orderable + unique):
  # stamped into the FE bundle as X-App-Release build identity.
  release_id="$(date +%Y.%m.%d.%H%M%S)"
  echo "Release pair: $tag (release $release_id)"
  check_secret_permissions || { echo "FAIL: secret-file permissions; deploy aborted." >&2; exit 1; }
  bash scripts/check-config-parity.sh || { echo "FAIL: config parity; deploy aborted." >&2; exit 1; }
  # Pre-deploy backup gate: no backup, no deploy (OPS-04). The backup
  # set (DB + media, checksummed) is the rollback floor if the new
  # release's migrations must be undone by restore.
  backup_set=skipped
  if [ "${SKIP_BACKUP:-}" = 1 ]; then
    echo "WARNING: SKIP_BACKUP=1 — deploying WITHOUT a pre-deploy backup." >&2
  elif [ "${DRY_RUN:-}" = 1 ]; then
    echo "DRY: deploy/backup/backup.sh"; backup_set=dry-run
  else
    echo "Taking pre-deploy backup (deploy/backup/backup.sh)..."
    backup_log=$(mktemp)
    deploy/backup/backup.sh 2>&1 | tee "$backup_log" \
      || { echo "FAIL: pre-deploy backup failed; deploy aborted." >&2; rm -f "$backup_log"; exit 1; }
    backup_set=$(sed -n 's/.*Backup set written: \([^ ]*\).*/\1/p' "$backup_log" | tail -1)
    rm -f "$backup_log"
    backup_set=$(basename "${backup_set:-unknown}")
    echo "Pre-deploy backup set: $backup_set"
  fi
  if [ -n "${DK_IMAGE:-}" ]; then
    # Off-host artifact: pull the image built elsewhere, adopt it
    # under the release tag; nothing compiles on this host.
    echo "Using prebuilt image $DK_IMAGE (off-host artifact)."
    run docker pull "$DK_IMAGE"
    run docker tag "$DK_IMAGE" "dastarkhwan-web:$tag"
  else
    run docker build -t "dastarkhwan-web:$tag" --build-arg SOURCE_COMMIT="$be_sha" --build-arg BUILD_DATE="$(date -u +%Y-%m-%dT%H:%M:%SZ)" .
  fi
  assert_image_clean "$tag" || { echo "FAIL: publish assertion; deploy aborted." >&2; exit 1; }
  run mkdir -p "$REL/$tag"
  if [ -n "${FE_DIST_PREBUILT:-}" ]; then
    [ -f "$FE_DIST_PREBUILT/index.html" ] || { echo "FAIL: FE_DIST_PREBUILT=$FE_DIST_PREBUILT has no index.html" >&2; exit 1; }
    run cp -r "$FE_DIST_PREBUILT" "$REL/$tag/fe-dist"
  else
    run npm --prefix "$FE_DIR" ci; run env VITE_BUILD_SHA="$fe_sha" VITE_RELEASE_ID="$release_id" npm --prefix "$FE_DIR" run build
    run cp -r "$FE_DIR/dist" "$REL/$tag/fe-dist"
  fi
  if [ "${DRY_RUN:-}" != 1 ]; then
    # Image identity for the manifest: the local image id always, the
    # registry digest when the image was pulled (local builds have
    # none — recorded as unavailable, never invented).
    image_id=$(docker image inspect -f '{{.Id}}' "dastarkhwan-web:$tag" 2>/dev/null || echo unknown)
    image_digest=$(docker image inspect -f '{{if .RepoDigests}}{{index .RepoDigests 0}}{{end}}' "dastarkhwan-web:$tag" 2>/dev/null || true)
    [ -n "$image_digest" ] || image_digest=unavailable
    clean() { printf '%s' "$1" | tr -d '"\\'; }
    printf '{"tag":"%s","release":"%s","be":"%s","fe":"%s","at":"%s","backup_set":"%s","image_id":"%s","image_digest":"%s"}\n' \
      "$tag" "$release_id" "$be_sha" "$fe_sha" "$(date -Is)" "$(clean "$backup_set")" \
      "$(clean "$image_id")" "$(clean "$image_digest")" > "$REL/$tag/manifest.json"
    [ -f "$REL/current" ] && cp "$REL/current" "$REL/previous" || true
    # Record the pending release (and its migration marker, when the
    # operator declares migrations applied) BEFORE the health gate:
    # if the gate fails, auto-rollback must judge the NEW release,
    # while .releases/current still names the old pair.
    echo "$tag" > "$REL/pending"
    if [ "${MIGRATIONS_APPLIED:-}" = 1 ]; then
      touch "$REL/$tag/migrations-applied"
      echo "Migrations declared applied for $tag; auto-rollback will need ROLLBACK_CONFIRM=schema-compatible."
    fi
  fi
  apply "$tag" "./$REL/$tag/fe-dist" || { echo "Health gate failed; rolling back" >&2; "$0" rollback; exit 1; }
  [ "${DRY_RUN:-}" = 1 ] || { echo "$tag" > "$REL/current"; rm -f "$REL/pending"; }
  [ "${DRY_RUN:-}" = 1 ] && echo "DRY RUN complete: nothing changed" || echo "Deployed pair $tag (health green)";;
mark-migrated)
  # The pending release when a deploy is in flight / health-failed,
  # else the current one — never the old pair by accident.
  if [ -f "$REL/pending" ]; then cur=$(cat "$REL/pending");
  elif [ -f "$REL/current" ]; then cur=$(cat "$REL/current");
  else echo "No current or pending release recorded" >&2; exit 1; fi
  run touch "$REL/$cur/migrations-applied"
  echo "Release $cur marked as migration-applied; rollback now needs ROLLBACK_CONFIRM=schema-compatible.";;
rollback)
  [ -f "$REL/previous" ] || { echo "No previous release recorded" >&2; exit 1; }
  # Migration-aware guard: rolling the app back over a schema the
  # older build does not tolerate corrupts quietly. If migrations were
  # applied for the current release, the operator must confirm schema
  # compatibility (additive-only migrations) or restore the pre-deploy
  # backup first (deploy/backup/restore.sh, owner approval). This
  # script never downgrades a migration.
  # The release being rolled back FROM: the pending (health-failed)
  # new release when one is recorded, else current. Checking current
  # alone let the health-gate auto-rollback bypass this guard.
  from=""
  [ -f "$REL/pending" ] && from=$(cat "$REL/pending")
  [ -z "$from" ] && [ -f "$REL/current" ] && from=$(cat "$REL/current")
  if [ -n "$from" ] && [ -f "$REL/$from/migrations-applied" ] \
     && [ "${ROLLBACK_CONFIRM:-}" != "schema-compatible" ]; then
    echo "REFUSED: migrations were applied for release $from." >&2
    echo "Confirm the previous build tolerates the current schema, then re-run:" >&2
    echo "  ROLLBACK_CONFIRM=schema-compatible $0 rollback" >&2
    echo "Otherwise restore the pre-deploy backup (deploy/backup/README.md) with owner approval." >&2
    exit 1
  fi
  tag=$(cat "$REL/previous"); echo "Rolling back pair to $tag"
  apply "$tag" "./$REL/$tag/fe-dist"
  [ "${DRY_RUN:-}" = 1 ] || { [ -n "$from" ] && echo "$from" > "$REL/rolled-back-from"; echo "$tag" > "$REL/current"; rm -f "$REL/pending"; }
  echo "Rolled back to $tag (BE image + FE dist together)";;
status)
  echo "current:  $(cat "$REL/current" 2>/dev/null || echo none)"
  echo "previous: $(cat "$REL/previous" 2>/dev/null || echo none)"
  echo "pending:  $(cat "$REL/pending" 2>/dev/null || echo none)"
  cat "$REL/$(cat "$REL/current" 2>/dev/null)/manifest.json" 2>/dev/null || true;;
*) echo "usage: $0 deploy|rollback|status|mark-migrated" >&2; exit 2;;
esac
