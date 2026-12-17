# D-161 — Table ordering: scan-and-order default, waiter activation optional, QR token, verification

**Status:** Binding owner decision, 2026-12-16, defaults confirmed 2026-12-17 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Scan QR → menu directly; identity resolved backend-side; separate orders per table with table snapshots. Printed QRs keep working.
- **Scan-and-order is the default; waiter activation is an optional per-branch mode** (E-01). A build that hard-wires waiter activation for every table breaches this decision.
- Table token: opaque random token only, hash at rest; regenerate/revoke invalidates immediately. A static QR never proves presence.
- Branch point, dine-in area and delivery area are separate concepts. Dine-in location verification is optional per branch (disabled / radius / polygon); QR-only is the MVP default; location/strict are explicit manager choices; menu before any location ask; GPS result is inside/outside/uncertain, evaluated by the backend; precise coordinates are not retained.
- Guest identity at the table is optional (owner default approved 2026-12-17); never block a first order on name/mobile.
- No separate tables entitlement key; table/QR issue is ungated, ordering gated by the dine-in entitlement.
