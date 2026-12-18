# D-165 — Delivery zones: circle + polygon both kept; no active zones fails closed

**Status:** Owner ruling captured 2026-12-17 (MVP-22/OB-12 reconciliation);
behaviour implemented 2026-12-16 (zones/boundary round). This record is the
controlling text where any spec says otherwise.

## Decision

- A branch may have multiple named delivery zones, each either a **circle**
  or a **polygon** (polygon ≤100 vertices). Both shapes are first-class and
  permanent. Any spec text requiring polygon-only zones (or forbidding
  circle/radius zones) is superseded and must not be built.
- Only **active** zones qualify a delivery address; a point on a zone edge
  counts as inside. The matched zone is snapshotted on the order. Flat
  delivery fee; no per-zone pricing.
- **No-active-zones fail-closed:** once a branch has any zone rows, zones
  are the geometry truth — zones defined but none active, or no active
  zone qualifying the customer's location, refuses delivery ordering for
  that location, and the frozen legacy radius/polygon columns are never
  resurrected. A branch with **no zone rows at all** keeps its legacy
  coverage: a configured legacy radius/polygon still qualifies locations
  inside it (that is how pre-zones branches keep delivering until zones
  are drawn). Only a branch with neither zones nor legacy geometry fails
  closed (`no_delivery_area`) — delivery switched on with no area
  defined never silently becomes "delivers everywhere"; there is no
  implicit whole-city delivery and no address-only opt-in.
- Zone count is entitlement-gated by `delivery.max_zones_per_branch`
  (backend-enforced, fail closed when unset; existing zones keep working,
  new creation is refused until the owner sets plan values).
- The shop **building boundary** is a separate concept from delivery zones:
  one active store-owned circle OR polygon, same for every branch unless the
  owner changes the model. One reusable map editor (Leaflet + OpenStreetMap)
  serves store/branch/circle/polygon/view.

## Consequences

Eligibility checks, coverage suggestions and checkout must all use this one
truth. Removing circle support, dropping the no-zone-rows legacy coverage,
or adding an implicit-coverage fallback would each require a new owner
ruling superseding this record.
