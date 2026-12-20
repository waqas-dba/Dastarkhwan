# D-172 — Printer module MVP: browser printing, branch print policy, device paper widths

**Status:** Owner-approved 2026-12-19. Full text lives in root
`decisions.md` (D-172); this file is the one-file index entry so the
decision is findable beside D-155…D-171. The "no new module" leg was
superseded the next day by
[D-173](D-173-printing-module-extraction.md); every other D-172 rule
stands.

## Decision (summary; root text governs)

- Printing is browser printing (`window.print` of a generated thermal
  document) for the customer receipt and the kitchen ticket — no
  native agent, ESC/POS/raw-socket, silent, cloud or discovery path.
- 58mm/80mm paper width is a per-device fact, stored on the device
  only; branch policy gates the print action, never order placement.
- No print-event table, no new permission, no new entitlement.
  Pickup label for Takeaway/WalkIn; no DUPLICATE reprint stamp;
  reprints render from the original order snapshot.
- Physical thermal-printer bench test remains pending — hardware
  behaviour is unverified until the owner runs it.
