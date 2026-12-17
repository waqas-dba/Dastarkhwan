# D-160 — Delivery zones, building boundary, one map editor; the "100" wording

**Status:** Binding owner decision, 2026-12-16, wording confirmed 2026-12-17 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Multiple named active/inactive circle + polygon delivery zones per branch. Only active zones qualify; edge counts as inside; zones exist but none active fails closed. Flat delivery fee; no per-zone pricing. The matched zone is snapshotted on the order.
- Zone count per branch is the plan entitlement `delivery.max_zones_per_branch`, backend-enforced (plan values are the owner's; existing zones keep working, new creation is refused until set).
- **The "100" is vertices, not polygons:** a polygon has at most 100 vertices. Any spec text reading "100 configurable delivery polygons" is superseded by this record.
- Building boundary is separate: one active Store-owned circle OR polygon, the same for every branch unless the owner changes the model. The store has one primary marker; branches have their own.
- ONE reusable map editor (store/branch/circle/polygon/view) in a large dialog: Leaflet + OpenStreetMap, no satellite/Google/paid APIs, configurable tile/geocoding; the production tile provider is the owner's environment decision.
