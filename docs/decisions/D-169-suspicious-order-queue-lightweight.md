# D-169 — Suspicious-order handling: lightweight staff queue, no heavyweight fraud system

**Status:** Owner ruling captured 2026-12-17 (MVP-22/OB-12 reconciliation,
missing-MVP review approval). Implementation is its own approved task; this
record fixes the shape so it is not over- or under-built.

## Decision

- Suspicious orders surface in a **lightweight staff queue**: flagged
  orders are listed for staff review with the plain-words reason(s) they
  were flagged, and staff can confirm or cancel from that queue through the
  normal order workflow.
- Signals stay simple and explainable (for example repeated orders, phone/
  velocity patterns already available to anti-spam). Device/IP fingerprinting
  signals are deferred — no complex fingerprinting, external fraud service
  or paid anti-fraud dependency is introduced by this ruling.
- Flagging never silently drops or auto-cancels a customer's order, and
  never blocks a legitimate order without a staff-visible reason. The
  public customer experience does not reveal fraud rules.
- The queue reuses existing order permissions and branch scoping; it is not
  a new module, role or audit system.

## Consequences

Any move to automated rejection, device/IP signals or an external fraud
provider requires a new owner ruling superseding this record.
