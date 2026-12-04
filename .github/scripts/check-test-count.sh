#!/usr/bin/env bash
# QA-F6 guard (D-035): fail the job when a test suite executed fewer tests than its floor.
# A suite whose discovery silently yields zero (or far fewer) tests exits 0 from
# `dotnet test` — the vacuous-pass class that QA-05 originally exposed. The floors in
# ci.yml sit conservatively below the current executed counts, so this trips only on a
# real discovery regression, never on ordinary test churn.
#
# Usage: check-test-count.sh <trx-file> <minimum-total>
set -euo pipefail

trx_file="${1:?usage: check-test-count.sh <trx-file> <minimum-total>}"
minimum="${2:?usage: check-test-count.sh <trx-file> <minimum-total>}"

if [[ ! -f "$trx_file" ]]; then
  echo "::error::TRX file not found: $trx_file (the test step produced no results file)."
  exit 1
fi

counters="$(grep -o '<Counters[^>]*>' "$trx_file" | head -n 1 || true)"
total="$(sed -n 's/.* total="\([0-9][0-9]*\)".*/\1/p' <<< "$counters")"
if [[ -z "${total:-}" ]]; then
  echo "::error::Could not read the Counters total from $trx_file."
  exit 1
fi

echo "Executed tests in $trx_file: $total (floor: $minimum)"
if (( total < minimum )); then
  echo "::error::$trx_file executed $total tests, below the floor of $minimum — test discovery may have silently shrunk."
  exit 1
fi
