# D-171 — WhatsApp handoff is plan-gated; receipt price/identity snapshots (Q-02/Q-03)

**Status:** Implementation decision recorded 2026-12-17 under the owner-approved
storefront roadmap (Q-02 "decide+record WhatsApp handoff gating", Q-03 snapshots).
Owner spot-check invited — reversing the WhatsApp leg is a one-gate change.

## Decision

- The post-order WhatsApp handoff IS WhatsApp ordering: it requires the
  `ordering.whatsapp` entitlement AND the order branch's WhatsApp-ordering
  toggle. The public branch projection composes both legs (without the
  open-now leg — a placed order's handoff survives closing) as
  `whatsAppHandoffEnabled`; the server link endpoint re-checks both legs
  and refuses with the same oracle-free not-found as a missing number.
- Contact discovery is NOT gated: the public profile still shows the
  shop's phone/WhatsApp contact without a plan ("basic profile still
  works, menu hidden"). Only the order-carrying handoff is plan value.
- Order lines snapshot price history at placement (original unit price,
  product discount kind/value, deal saving per unit) and orders snapshot
  branch/store display names. Receipts, the guest bill and WhatsApp
  messages render only these snapshots — never recomputed from the live
  menu, so editing/deleting a deal or renaming a branch cannot rewrite
  a placed order's record. Pre-snapshot orders show no was/Save figure
  and fall back to live identity names, plainly.
- Downgrade guard covers `store.digital_menu` (published menu exists)
  and `storefront.customization` (published theme exists) like the
  channel keys. Employees/zones keep grandfathering: existing
  seats/areas keep working, only new ones block.
