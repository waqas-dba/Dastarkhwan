# D-146A — Identity/Access contract fixes: role templates, tables permissions, member names, profile, captcha guard

- **Status:** Implemented 2026-12-10 (lane A of the UI/backend contract-audit
  fix program; audit items 2, 3, 4, 10). Lane-suffixed number — coordinator
  renumbers on integration.
- **Context:** The 2026-12-10 UI/backend contract audit found permission
  templates and catalogue entries that no endpoint enforces, member DTOs
  with no names, no self-service profile edit, an address that could never
  be cleared, a captcha switch that would lock out every login, and a
  platform users DTO missing the MFA/membership fields the UI reads.

## Decisions

1. **Kitchen gains `store.view`** (audit B1). The kitchen queue is
   per-branch and the only branch list is `GET /store/branches` under
   `store.view`; a kitchen-only login got a permanently empty screen.
2. **`sales.create`/`sales.refund` are legacy; templates align to the
   enforced permissions** (audit B2/M3). They were registered before the
   Orders module existed ("future modules … no endpoint enforces them
   yet"); the only routes enforcing them today are the Development demo
   endpoints. The enforced cashier job is: ring up = `orders.create`
   (POST /orders), take payment **and refund** = `payments.confirm`,
   open order = `orders.view`, plus `store.view` + `catalog.view` for the
   new-order page's branch/menu reads. Cashier now grants exactly that;
   Manager and Owner drop `sales.*` (both already hold the enforced set).
   The catalogue entries stay — existing custom roles holding them keep
   resolving — with descriptions marking them legacy. Enforcing `sales.*`
   on order/payment endpoints instead was rejected: it would double-gate
   the same actions under two names and break every custom role built on
   the enforced names.
3. **`tables.view`/`tables.manage` are enforced on the table surface as
   any-of with the broader store permissions** (audit item 4). Section/
   table/QR reads accept `tables.view` OR `store.view`; writes accept
   `tables.manage` OR `store.manage` — at the endpoint filter
   (`RequireAccessAny`, new) and re-checked in the service
   (`GuardTenantAnyAsync`), the D-030 pattern. Any-of, not replacement:
   existing custom roles holding only `store.*` keep working, and a
   Manager holding `tables.manage` (no `store.manage`, an owner decision
   still pending) can now set up tables. Stock templates already grant
   Waiter `tables.view`, Manager/Owner both.
4. **Member DTOs carry names.** `TenantMemberDto` gains
   `displayName`/`email`/`mobile`, enriched at the composition layer
   (tenant member endpoints) through Identity's `IUserContactReader`
   (now with display name + a batch lookup) — Tenant never reads
   Identity's tables. `PlatformMemberDto` gains the same fields.
   `UserDto` (platform users) gains `mfaEnrolled` (from
   `PlatformTotpEnabled`) and `isPlatformMember` (stamped by `UserService`
   from the host-composed `IPlatformMemberProvider` when wired).
5. **Self-service profile edit is display-name only**
   (`PUT /identity/auth/me/profile`). Email is immutable after account
   creation by standing rule, and the mobile is a login identifier with
   no verification flow to confirm a change — self-service mobile change
   would let a hijacked session silently move the login identifier.
   An administrator can still correct a mobile via platform user
   administration. Empty name clears it; same validator as registration.
6. **A branch address can be cleared.** It is optional at branch
   creation, so the full-replace `PUT …/address` now accepts a null or
   all-empty address as the explicit clear (back to the bare-Draft
   state; country returns to the PK default). A partially-filled
   address still fails the STR-FR-010 required set.
7. **Captcha cannot be enabled by config alone.** Startup options
   validation already required a secret key + https verify URL; it now
   also requires `Identity:Captcha:ClientWidgetConfigured=true`, the
   operator's assertion that the client renders a widget and sends
   `captchaToken`. The shipped frontend has no widget, so flipping
   `Mode` alone previously meant every login failing
   `auth.captcha_required` with no way to answer. No widget is built
   here.

## Existing tenants

Templates are provision-once; existing tenant roles do not pick up the
Kitchen/Cashier grants automatically. `docs/database/sql/role-template-refresh-lane-a.sql`
is the additive, idempotent refresh (Kitchen +`store.view`; Cashier
+`orders.create`/`store.view`/`catalog.view`), following the D-122
precedent. It deliberately does **not** remove `sales.*` from existing
Manager/Owner/Cashier roles — revoking tenant-owned grants is the
tenant's call, and the legacy names authorize nothing in production.
Applying the SQL to a real database needs the owner's separate approval,
as with the launch pack.

## Consequences

- No schema change, no migration.
- A custom role with only `tables.manage` can set up tables but still
  cannot list branches (`store.view`) — pair it with `store.view` for
  the tables page, as the stock templates do.
- The frontend wires: member names on the team page and member picker,
  MFA/staff columns on platform Users, table-setup gating on
  `tables.manage|store.manage`, name edit in Settings, nav fixtures for
  the new Cashier/Kitchen templates.
