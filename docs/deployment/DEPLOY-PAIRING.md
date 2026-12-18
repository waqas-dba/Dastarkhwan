# Deploy pairing & rollback (CTO-10)

One deploy = one BE image tag + one FE `dist/` snapshot, recorded
together; rollback moves both, never one alone (a new FE against an
old API is the contract-drift failure this prevents).

- `FE_DIR=../Dastarkhwan-Web scripts/deploy-pair.sh deploy` — builds
  `dastarkhwan-web:<timestamp>-be<sha>-fe<sha>`, builds the SPA, copies
  `dist/` into `.releases/<tag>/fe-dist/`, writes `manifest.json`
  (tag + both SHAs), brings up `web`+`caddy` with `DK_RELEASE_TAG` /
  `FE_DIST_PATH` pointed at the pair, and health-gates on
  `/health/ready` inside the container. Gate failure auto-rolls-back.
- `scripts/deploy-pair.sh rollback` — previous recorded pair, same gate.
- `scripts/deploy-pair.sh status` — current/previous + manifest.
- `DRY_RUN=1` prints every step, changes nothing.
- `scripts/check-env-example.sh` — env example covers every compose
  `${VAR}` (run after compose edits).

Boundaries: migrations still apply by API restart and are **not**
rolled back by this script — a release whose migration is not
backward-compatible needs the backup/restore runbook, not pair
rollback. Production use remains an owner act (A8); secrets stay in
the operator `.env`, never in manifests.
