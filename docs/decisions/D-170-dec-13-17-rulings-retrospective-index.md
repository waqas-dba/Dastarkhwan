# D-170 — Retrospective index of owner rulings, 2026-12-13 to 2026-12-17

**Status:** Captured 2026-12-17 (MVP-22/OB-12 reconciliation) so no binding
ruling exists only in chat or audit prose. This is an index, not a new
decision: each line points at its controlling record where one exists, and
states the ruling plainly where this line is the first record. Dates are the
owner-ruling dates.

## Rulings with their own records

- Delivery as its own module — D-148. Payments/COD as its own module,
  COD-only, no online payment anywhere — D-149.
- Custom domains are MVP; verified Active + primary resolves by host,
  plan-gated, Verified ≠ Live — D-150 (serving), D-141 (domains).
- Urdu removed entirely, English only — D-151.
- Branch-scoped RBAC (Platform/Tenant/Branch; Store is not a scope) — D-153.
- Employees: manager-created accounts, no public signup/invitation-accept,
  per-branch seat limit `store.max_employees_per_branch` fail-closed — D-154.
- Circle + polygon delivery zones; no-zones fail-closed — D-165.
- View Hours popup, **no timetable page** (owner final storefront decisions
  2026-12-17 20:03 PKT supersede the earlier hours-page-preservation leg);
  mandatory city + branch selection stands — D-166 (amended).
- WhatsApp persist-first handoff — D-167.
- Plan selection required, no auto-trial (D-146F supersedes D-026);
  permissive activation, truthful readiness — D-168.
- Lightweight suspicious-order queue — D-169.
- Platform MFA optional in Development, required in Production — D-145.
- Plan category removed from UI and backend; store business type never
  blocks onboarding/activation; no invented feature keys — recorded with the
  Dec 13 contract batch (D-146A/B/C) and binding from 2026-12-13.

## Rulings first recorded here

- **Real Deals end-to-end (2026-12-15):** a deal is a bundle of existing
  products with quantities at its own deal price; genuine "Save Rs. X" only;
  components visible on card/popup/cart/kitchen; availability follows
  components. Product discount (% or Rs.) shows struck original and the
  discounted price is charged server-side. One price only in the UI
  ("Price (Rs.)"; branch price via collapsed "Different price at a branch").
- **Permanent product deletion (2026-12-16, reverses turn-off-only):**
  products may be deleted even if ordered; history survives via order-time
  snapshots; deleted products vanish from all normal UI with no
  deleted-products section; shared add-on groups survive; active deals keep
  no broken component. Deactivation remains a separate action.
- **Category/group mandatory (2026-12-16):** without a category, a food
  product cannot be created or added; there is no "No group" path. Existing
  unsectioned foods stay editable until regrouped. Description optional,
  max 100 characters on both sides.
- **Complete Menu Builder (2026-12-16):** food library vs placement,
  reorderable categories, variants, reusable store-level add-on groups with
  shared-edit warnings, branch product/add-on pricing, Deals, real-storefront
  preview, Draft → Validate → Preview → Publish, spreadsheet import/export,
  complete on mobile. One shared menu; branch sold-here availability and
  branch price overrides; explicit-publish only.
- **Table ordering / QR (2026-12-16):** scan QR → menu directly, identity
  resolved backend-side, separate orders per table with table snapshots;
  opaque random token only, hashed at rest; regenerate/revoke invalidates;
  a static QR never proves presence. **Scan-and-order is the default;**
  waiter activation is an optional per-branch choice, not hard-wired.
  Dine-in verification is optional per branch (disabled/radius/polygon),
  QR-only is the MVP default, menu comes before any location ask, precise
  coordinates are not retained. Printed QRs keep working.
- **UI density and dialogs (2026-12-16):** compact, lightly rounded
  (inputs/buttons/dropdowns 5–6px, dialogs 8px, cards 6–8px, no pill
  controls), information-dense via shared tokens first, ≥44px phone touch
  targets; one compact shared dialog/drawer pattern with focus trap/restore;
  one compact shared dropdown, searchable only for long lists. No sticky
  bottom cart bar. Permission-true UI; non-writable fields disabled; FE
  validation mirrors backend; storefront stays light.
- **Storefront reference (2026-12-13):** GloriaFood is the primary/final
  design reference for the public restaurant website/menu/customization/
  cart/checkout, with original Dastarkhwan branding and no copied assets.
  Owner portal and platform remain separate. The approved storefront layout
  is preserved; defects are fixed within it.
- **Final storefront decisions (2026-12-17 20:03 PKT, supersede
  hours-page preservation):** nav/hero/category/product cards/menu layout/
  responsive are LOCKED (defect-only changes); the menu is the homepage;
  **no timetable page** — opening hours in a View Hours popup shared by
  menu and footer; product popup only (no product page); footer (§8) one
  reusable, configured-content-only component. Controlling record: D-166
  (amended). Bilingual EN+UR applies to tutorials/help only, never app UI
  (D-151 stands).
- **Signup and contacts:** email + mobile both mandatory, either logs in,
  verification by email only, password minimum 10. Contact numbers are
  per-level copies (owner private for billing; store/branch public),
  repetition allowed, never linked. Login must persist ("Remember me on
  this device", checked by default, HttpOnly cookie, no browser-stored
  tokens).
- **Auth scope:** no Google/Facebook login, passwordless, SMS OTP, passkeys,
  complex fingerprinting, external IdPs or paid auth services without an
  explicit new ruling (Google sign-in revisited 2026-12-15: "Not now").
- **No invented numbers:** no numeric catalog limits; ratings/ETA/minimum
  order have no backend model and are never faked. One Tenant → exactly one
  Store → one or more Branches; branch count via `store.max_branches`;
  permission AND entitlement must both pass; unknown keys fail closed.
- **Separate production monitoring (2026-12-16):** independent of the main
  API, separate database, email-only alerts, no Redis/Kafka/Grafana/
  Prometheus/paid services; unknown never shows healthy; no secrets/PII in
  events or emails. Repo/hosting/SMTP/backup wiring remain owner actions.

## Numbering note

D-165–D-170 were minted by this reconciliation pass (2026-12-17) in a
parallel tree as D-155–D-160 and renumbered at integration: the storefront
E-16 docs reset landed D-155…D-164 on master first. Next free number:
**D-171**.
