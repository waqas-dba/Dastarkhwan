#!/usr/bin/env bash
# QA-F6 guard (D-035): fail the job when a test suite executed fewer tests than its floor.
# A suite whose discovery silently yields zero (or far fewer) tests exits 0 from
# `dotnet test` — the vacuous-pass class that QA-05 originally exposed. The floors in
# ci.yml must EQUAL each suite's executed count from its latest fully-green run
# (ci.yml header rule) and be raised in the same change that grows the suite; a
# floor left below the executed count lets a suite silently lose tests and pass.
#
# QA-06 (Phase 2, 2026-12-13): the guard reads the TRX `passed` counter, not
# `total` — total includes not-executed tests, so a suite could meet its
# floor on paper while tests never ran. The rule is now:
#   passed >= floor  AND  notExecuted == 0
#
# Usage: check-test-count.sh <trx-file> <minimum-passed>
set -euo pipefail

trx_file="${1:?usage: check-test-count.sh <trx-file> <minimum-passed>}"
minimum="${2:?usage: check-test-count.sh <trx-file> <minimum-passed>}"

if [[ ! -f "$trx_file" ]]; then
  echo "::error::TRX file not found: $trx_file (the test step produced no results file)."
  exit 1
fi

counters="$(grep -o '<Counters[^>]*>' "$trx_file" | head -n 1 || true)"
passed="$(sed -n 's/.* passed="\([0-9][0-9]*\)".*/\1/p' <<< "$counters")"
not_executed="$(sed -n 's/.* notExecuted="\([0-9][0-9]*\)".*/\1/p' <<< "$counters")"
if [[ -z "${passed:-}" ]]; then
  echo "::error::Could not read the Counters passed count from $trx_file."
  exit 1
fi
# Older TRX writers may omit notExecuted; absence reads as 0 only when the
# attribute is truly missing, never as a pass for a present non-zero value.
not_executed="${not_executed:-0}"

echo "Passed tests in $trx_file: $passed (floor: $minimum), notExecuted: $not_executed"
if (( passed < minimum )); then
  echo "::error::$trx_file passed $passed tests, below the floor of $minimum — test discovery may have silently shrunk."
  exit 1
fi
if (( not_executed != 0 )); then
  echo "::error::$trx_file has $not_executed not-executed tests — a suite must run every discovered test, never skip silently."
  exit 1
fi
