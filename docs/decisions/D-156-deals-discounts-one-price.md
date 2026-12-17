# D-156 — Real Deals, product discounts, one price in the UI

**Status:** Binding owner decision, 2026-12-15 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Deals are real end-to-end: a bundle of existing products with quantities at its own deal price. "Save Rs. X" only when genuine. Components show on card/popup/cart/kitchen; deal availability follows its components. No separate deals entitlement key — deals ride the digital-menu entitlement.
- Product discount is % or Rs off, original price struck through, discounted price charged server-side.
- One price only in the UI ("Price (Rs.)"); a branch price is set via the collapsed "Different price at a branch" control. No "usual price" concept.
- No numeric catalog limits and no invented ratings/ETA/minimum-order: no backend model, never fake them.
