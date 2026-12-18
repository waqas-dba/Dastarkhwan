#!/usr/bin/env bash
# CTO-10: docker-compose.env.example must list every ${VAR} the compose
# file reads (an unlisted var is an undocumented deploy requirement).
set -euo pipefail
cd "$(dirname "$0")/.."
vars=$(grep -oE '\$\{[A-Z][A-Z0-9_]*' docker-compose.yml | sed 's/${//' | sort -u | grep -vx VAR)
fail=0
for v in $vars; do
  grep -qE "^$v=" docker-compose.env.example || { echo "MISSING in env example: $v"; fail=1; }
done
[ "$fail" = 0 ] && echo "OK: env example covers all $(echo "$vars" | wc -l) compose variables"
exit $fail
