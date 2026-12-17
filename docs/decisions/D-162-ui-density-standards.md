# D-162 — Compact density and shared UI standards

**Status:** Binding owner decision, 2026-12-16 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Global density is compact and lightly rounded: inputs/buttons/dropdowns 5–6px radius, dialogs 8px, cards 6–8px, no pill controls; information-dense via shared tokens first.
- Touch targets are at least 44px at widths up to 1023px (density unifies at lg); compact density applies at 1024px and above.
- One compact shared dialog/drawer pattern with focus trap and restore; one compact shared dropdown, searchable only for long lists.
- No sticky bottom cart bar. Permission-true UI: non-writable fields disabled; frontend validation mirrors the backend. Dark/light + custom colour in management; storefront stays light. English only (D-151).
