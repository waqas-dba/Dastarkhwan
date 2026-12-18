# D-168 — Permissive activation with truthful readiness; D-146F supersedes D-026

**Status:** Owner rulings captured 2026-12-17 (MVP-22/OB-12 reconciliation).
Plan-selection ruling originally 2026-12-10 (D-146F); activation posture
ruled 2026-12-17.

## Decision

- **D-146F supersedes D-026.** Onboarding does **not** auto-start a free
  trial and does ask for a plan: plan selection is required during store
  creation, business creation starts no subscription, and without an active
  plan the menu/ordering/entitlement operations are disabled in the UI and
  refused by the backend. No document may present auto-trial-at-signup as
  live behaviour; D-026 carries a superseded banner pointing here and to
  D-146F.
- **Activation is permissive only beyond the completeness gate:** the
  completeness-before-public gate (owner directive 2026-12-10,
  `StoreService.Completeness`) still hard-blocks store/branch activation
  with `store.incomplete` until its legs are met — branch address, map
  pin, branch contact, opening hours, at least one ordering channel, a
  defined delivery area when delivery is on, a payment method, the
  per-channel prerequisites, and a store public contact. What activation
  does **not** hard-block on is the readiness legs outside that gate:
  menu published with orderable items and an active plan/entitlement
  (both fail closed at channel-enable / order-placement time instead).
  So an owner may open a complete-but-menu-less or entitlement-less shop;
  permissive activation is not a claim that the shop can take orders.
  (Wording reconciled 2026-12-17: an earlier draft of this record said
  activation does not hard-block on "every completeness leg (… zones,
  hours)", which contradicted the shipped gate — the gate stands.)
- **Readiness must be truthful:** wherever the product says "ready", "open"
  or "setup complete", that statement must reflect the real legs — plan/
  entitlement active, menu published with orderable items, branch eligible,
  delivery zones active for delivery, hours set. An empty, unpublished or
  entitlement-less shop must never be declared ready, and order placement
  stays fail-closed regardless of activation state.
- Readiness is one derived truth shared by wizard, dashboard and checklists;
  surfaces must not invent divergent completeness derivations.

## Consequences

Activation state and readiness state are different facts and must be shown
as such. Extending the completeness gate to the menu/entitlement legs,
removing a gate leg, or loosening readiness wording each require a new
owner ruling superseding this record.
