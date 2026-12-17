# D-164 — Unguessable public order access token; layered anti-spam (S-01/S-02)

**Status:** Binding owner decision, 2026-12-17 (recorded same day, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Public order status/receipt/cancel require a high-entropy per-order public access token, hashed at rest. Order number + phone alone must never read a receipt (address/instructions) or cancel a pending order — order numbers are sequential and enumerable. Failures are oracle-free; the token is never logged.
- Anonymous ordering anti-spam is layered (per-IP + per-phone + per-branch velocity, per-session QR order cap) with a plain slow-down message, and shared-NAT (mobile carrier) allowance so genuine customers are not blocked. No CAPTCHA or paid anti-spam.
- WhatsApp handoff is persist-first: the order is saved, then handed to WhatsApp; staff-confirm-first is not the model.
- Status at recording: S-01 and S-02 (with S-05 coordinate-retention and S-06 validation edges) are pushed — BE `9ef7cf7`, FE `837270b` includes the S-02 frontend. See current-state.md for the live status table.
