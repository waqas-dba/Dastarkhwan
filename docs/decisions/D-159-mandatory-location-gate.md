# D-159 — Mandatory city + branch selection before the menu (reverses close-to-browse)

**Status:** Binding owner decision, 2026-12-16 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Location selection is mandatory: no close / "See Menu" / backdrop / Escape bypass; the menu including deep links is blocked until a valid city + eligible branch is chosen and Continue succeeds.
- Searchable dropdowns; changing city clears branch; no arbitrary auto-branch. "Use My Current Location" is assistance only: permission optional, prompt only on tap, denial never blocks manual selection.
- Stale selections are cleared and backend-validated. City/area come from real branch data only.
- Branch switching revalidates the cart without silently removing items or changing the total. Dine-in QR flow is untouched by this gate.
- Contact must remain reachable at the gate (owner default approved 2026-12-17).
