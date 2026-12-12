#!/usr/bin/env bash
# Review R3 (H-1): one-time backfill of media purpose sidecars.
#
# Media serving is private-by-default: only files whose ".purpose"
# sidecar says store-logo / store-cover / menu-item are public. Files
# uploaded before sidecars existed have none, so this script restores
# the correct classification from the database references:
#
#   1. subscription."SUB_ManualPayments"."ProofUrl"  -> payment-proof
#      (proof reference wins: an existing public sidecar on a proof file
#      is overwritten — a bank-transfer screenshot must never be public)
#   2. store logo/cover URLs and catalog product image URLs
#      -> store-logo / store-cover / menu-item, only when no sidecar
#      exists yet (never downgrades an existing classification)
#
# Anything still unreferenced stays private (owning tenant / platform
# reviewer only) until re-uploaded — the safe default.
#
# Usage (operator, on the host that owns the media volume):
#   DATABASE_URL=postgres://user:pass@host:5432/db \
#   MEDIA_ROOT=/path/to/media \
#   bash scripts/backfill-media-purpose-sidecars.sh [--dry-run]
#
# Idempotent: safe to re-run. Requires psql. Read-only against the DB.
set -euo pipefail

DRY_RUN=0
[ "${1:-}" = "--dry-run" ] && DRY_RUN=1
: "${DATABASE_URL:?Set DATABASE_URL (postgres connection string)}"
: "${MEDIA_ROOT:?Set MEDIA_ROOT (media storage root directory)}"
[ -d "$MEDIA_ROOT" ] || { echo "MEDIA_ROOT $MEDIA_ROOT is not a directory" >&2; exit 1; }

# Emit "purpose<TAB>url" rows for every DB reference to a media file.
# Table/column names are the EF-mapped names; each query is guarded so a
# schema that does not exist yet (fresh install) is skipped, not fatal.
emit_refs() {
  psql "$DATABASE_URL" -At -F "$(printf '\t')" <<'SQL'
SELECT 'payment-proof', "ProofUrl"
  FROM subscription."SUB_ManualPayments"
 WHERE "ProofUrl" LIKE '%/media/files/%';
SQL
}

# Store/catalog reference columns vary by deployment age; discover them
# from information_schema instead of hard-coding, matching URL-ish
# columns that contain media paths.
emit_public_refs() {
  psql "$DATABASE_URL" -At -F "$(printf '\t')" <<'SQL'
SELECT CASE
         WHEN column_name ILIKE '%logo%'  THEN 'store-logo'
         WHEN column_name ILIKE '%cover%' THEN 'store-cover'
         ELSE 'menu-item'
       END,
       table_schema, table_name, column_name
  FROM information_schema.columns
 WHERE table_schema IN ('store', 'catalog')
   AND data_type IN ('character varying', 'text')
   AND (column_name ILIKE '%logo%' OR column_name ILIKE '%cover%'
        OR column_name ILIKE '%image%');
SQL
}

write_sidecar() {
  # $1 purpose, $2 url, $3 overwrite(1/0)
  local purpose="$1" url="$2" overwrite="$3"
  # Extract {tenantScope}/{fileName} from .../media/files/<scope>/<file>
  local rel
  rel="$(printf '%s' "$url" | sed -n 's#.*/media/files/\([0-9a-f]\{32\}/[0-9a-f]\{32\}\.\(jpg\|png\|webp\|pdf\)\).*#\1#p')"
  [ -n "$rel" ] || return 0
  local file="$MEDIA_ROOT/$rel" sidecar="$MEDIA_ROOT/$rel.purpose"
  [ -f "$file" ] || { echo "missing file, skipped: $rel"; return 0; }
  if [ -f "$sidecar" ] && [ "$overwrite" != "1" ]; then return 0; fi
  if [ -f "$sidecar" ] && [ "$(cat "$sidecar")" = "$purpose" ]; then return 0; fi
  if [ "$DRY_RUN" = "1" ]; then
    echo "dry-run: $rel -> $purpose"
  else
    printf '%s' "$purpose" > "$sidecar"
    echo "sidecar: $rel -> $purpose"
  fi
}

# 1) Payment proofs first, overwriting any public classification.
while IFS="$(printf '\t')" read -r purpose url; do
  [ -n "${url:-}" ] && write_sidecar "$purpose" "$url" 1
done < <(emit_refs)

# 2) Public references, only where no sidecar exists yet.
while IFS="$(printf '\t')" read -r purpose schema table column; do
  [ -n "${column:-}" ] || continue
  while IFS= read -r url; do
    [ -n "$url" ] && write_sidecar "$purpose" "$url" 0
  done < <(psql "$DATABASE_URL" -At -c \
    "SELECT DISTINCT \"$column\" FROM \"$schema\".\"$table\" WHERE \"$column\" LIKE '%/media/files/%'")
done < <(emit_public_refs)

echo "Done. Unreferenced legacy files remain private by default."
