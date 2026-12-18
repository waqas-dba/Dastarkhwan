# D-166 — Storefront: View Hours popup (no timetable page); city + branch selection mandatory; locked design

**Status:** Owner rulings captured 2026-12-17 (MVP-22/OB-12 reconciliation),
hours leg **amended 2026-12-17 20:03 PKT** by the owner's final storefront
decisions. Mandatory location ruled 2026-12-16 (reverses close-to-browse)
and unchanged by the amendment.

## Supersession (2026-12-17 20:03 PKT)

The original hours leg of this record — "hours timetable page preserved;
only truth-of-state defects fixed; an hours popup must not be built" — is
**superseded in full** by the owner's final storefront decisions of
2026-12-17 20:03 PKT. There is **no timetable/hours page**. Any earlier
spec, audit default or doc claiming the shipped hours page is preserved
(including this record's first version) no longer controls. The mandatory
city + branch selection leg below is **not** superseded and stands as
ruled 2026-12-16.

## Decision

- **Opening hours** are shown in a **View Hours popup**, shared between the
  menu and the footer (one popup, both entry points). No separate
  timetable/hours page exists or is to be built; hours truth-of-state
  (open/closed, today's intervals, next opening/closing) is presented in
  that popup.
- **Locked design components:** nav, hero, category, product cards, menu
  layout and responsive behaviour are locked — defect-only changes, no
  redesign of these components without a new owner ruling.
- **Menu is the homepage** of the storefront.
- **Product popup only:** product detail/customization opens in a popup;
  there is no separate product page.
- **Footer (§8):** one reusable footer, configured content only — nothing
  hard-coded or invented in it.
- **Location selection is mandatory** before browsing: the customer must
  pick a valid city and an eligible branch and Continue must succeed before
  the menu (including deep links) is reachable. There is no close, "See
  Menu", backdrop or Escape bypass.
- City/area options come only from real branch data; searchable dropdowns;
  changing city clears the branch; no arbitrary auto-selected branch.
  "Use my current location" is assistance only — permission is asked only
  on tap, and denial never blocks manual selection. Stale selections are
  cleared and re-validated by the backend.
- Switching branch revalidates the cart without silently removing items or
  changing the total. Dine-in QR entry is untouched by this gate.

## Consequences

The storefront program owns implementing this in the frontend (removing
any timetable page route, wiring the shared View Hours popup); this record
changes no backend contract — branch hours data already served by the API
feeds the popup. A timetable/hours page, a product page, a
browse-without-location path, or changes to the locked components would
each require a new owner ruling superseding this record.
