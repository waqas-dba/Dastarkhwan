# D-131 — Customer management (A-01)

- **Status:** Implemented (A build program Round 2, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
- **Baseline:** `a56e9f0` (A build program Round 1 head, CI #450 green).
  Closes A-01 of the Missing-Functionalities review (PRD §7). Format
  follows D-118..D-130.

1. **Shape.** The customer record is a **materialized, Orders-owned
   entity** keyed by `(TenantId, normalized phone)`, upserted inside
   the placement transaction on every channel (staff, website,
   WhatsApp-manual, dine-in session). It is an operational record for
   staff, **not a customer account**: no credentials, no customer
   login, no public surface; guest checkout is unchanged. A derived
   query-time projection was rejected because staff-editable
   notes/preferences and a curated saved-address book require real
   rows. Implemented as `IOrderCustomerService` on the same
   `OrderService` partial (new file `OrderService.Customers.cs`, the
   `ITableSessionService` precedent), with routes under `/orders/
   customers` mapped before `/{orderId:guid}`.
2. **Phone identity** is `OrdersPhone.Normalize` (the D-044 rule as
   already copied into Orders). No other normalization is introduced.
   List search: a search text that normalizes matches the normalized
   phone (exact/prefix) or the name; otherwise it matches as a raw
   phone-prefix (leading `0`/`92` re-based onto `+92`) or a name
   substring. Name matching is case-insensitive on every provider
   (both sides lowered in the query — `Contains` alone is
   case-sensitive on Npgsql and on SQLite's `instr`).
3. **DisplayName is a derived fact** — the name on the most recent
   order — refreshed at placement and not staff-editable. The
   staff-owned fields are `Notes` and `Preferences` (≤1000 chars
   each), never exposed on any public surface. Customer writes are
   `orders.update` (fresh) plus the module's suspended-tenant guard;
   reads are `orders.view` with the list-guard empty-page pattern.
4. **Addresses.** Delivery addresses are captured from Delivery
   placements only, deduplicated by trimmed case-insensitive text
   (a repeat refreshes `LastUsedAtUtc` and non-blank instructions),
   capped at **10 auto-captured addresses per customer** (staff adds
   are uncapped; the cap exists to stop typo-driven book pollution).
   The first captured address becomes the default. Staff address
   writes enforce duplicate-text `orders.validation` and
   default-exclusivity in the same save; deleting the default
   promotes no other address. Address rows are added through
   `DbSet.Add`, never through the tracked parent's collection — a
   child with a preset Guid key discovered through a navigation is
   graph-attached as Modified, not Added (the EF Core
   disconnected-graph rule; found by execution in this round).
5. **Placement requests are unchanged:** no customer/address id is
   accepted from any client; the phone on the request is the only
   customer key. Saved addresses are selected client-side and
   submitted as address text, as today. Permissions reuse
   `orders.view` / `orders.update`; no new permission keys, so no
   tenant role refresh is required (verified against B-02's landed
   templates: keys were only added to templates, none renamed).
6. **Upsert race.** The UNIQUE `(TenantId, NormalizedPhone)` index —
   name pinned in the model as `IX_ORD_Customers_TenantId_NormalizedPhone`
   — is the arbitrator. Same-branch placements are already serialized
   by the order-number advisory lock; the remaining cross-branch
   first-order window is handled in the funnel's `DbUpdateException`
   catch: unique violation + no idempotency winner + the violation on
   the customer index (PostgreSQL constraint name where available,
   degrading to "a customer now exists for this phone" — never
   depending on `ConstraintName` alone) → clear the tracker and retry
   the placement insert **once**; a second failure propagates as
   before. The insert transaction therefore runs in a bounded
   two-attempt loop whose first pass is byte-for-byte the previous
   behaviour for every non-customer outcome.
7. **Schema.** New tables: `ORD_Customers` classification (a)
   tenant-direct with the fail-closed query filter;
   `ORD_CustomerAddresses` classification (b) child via parent (FK
   cascade). `ORD_Orders.CustomerId` is a plain value with an index,
   no FK (the D-121 table-session precedent). One EF migration
   `AddCustomers` (`20261209104022`) carries both tables, the column +
   index, both RLS policies, and the backfill. **RLS policy total
   49 → 51** (pins updated in `RoleAndStartupTests` — 51L and the
   orders-schema count 10 → 12 — and `TenantIsolationTests` — 51;
   §2.3 of the RLS plan updated with both rows and the corrected
   counts line: (a) 27 · (b) 23 · (c) 6 · (d) 6 · 62 tables,
   51 policy-bearing).
8. **Backfill.** The migration backfills, guarded to the Npgsql
   provider via `migrationBuilder.ActiveProvider` (the SQLite harness
   builds schema via `EnsureCreated` and never executes it): one
   customer per distinct `(TenantId, CustomerPhone)` with the
   most-recent order's name, `COUNT`/`MIN`/`MAX` over its orders
   (orders whose phone a B-21 erasure already blanked are excluded —
   no customer remains to derive); `ORD_Orders.CustomerId` linked by
   the same key; addresses from distinct trimmed Delivery addresses,
   default = the most recently used. The history read additionally
   carries the defensive leg `(CustomerId IS NULL AND CustomerPhone =
   customer.NormalizedPhone)` for any order a backfill could not
   link. **Verification status: the backfill SQL itself is reported
   complete, not independently verified** — no PostgreSQL was
   reachable in the build sandbox (the PostgresSecurity suite ran
   its local skip path, 35/35), so the SQL has not been executed
   against a real database; the placement-time upsert is fully
   verified by the Orders suite. First CI run of this round executes
   the PostgresSecurity suite against real PostgreSQL.
9. **B-21 erasure extension.** B-21 landed before A-01, so its
   erasure (`EraseTenantCustomerDataAsync`, D-128) originally covered
   orders and table sessions only; the A-01 design obliged it to
   cover the new tables, and this round extends it in the same
   transaction: `ORD_Customers` rows get `DisplayName` = the erased
   marker, `Notes`/`Preferences` nulled, and `NormalizedPhone`
   replaced by a per-row non-identifying placeholder (`erased-` +
   the first 12 hex chars of the row's own Guid — 19 chars, inside
   the 20-char column) because the phone is the record's unique
   identity and blanking it would collide across rows on the unique
   index; the placeholder also makes a second erasure recognise the
   row. `ORD_CustomerAddresses` rows get `AddressText` = the erased
   marker and `DeliveryInstructions` nulled. Order counts and
   timestamps stay, like the order money under B-21. The erasure
   result DTO is unchanged (the extension is internal to the same
   operation). Pinned by a test in `OrdersCustomerTests`.
10. **Not built (recorded):** PRD §7's "optional account" (no
    customer identity system exists; a module-scale decision, not an
    A-01 smallest build) and "references" read as order references —
    satisfied by the history endpoint. No public-plane customer
    surface of any kind.

## Verification

- `CoreKit.Orders.Tests` — **261/261 executed green** (baseline 243;
  +17 in new `OrdersCustomerTests.cs`: staff/public/QR placement
  upserts, replay no-double-count, address capture + case/whitespace
  dedupe, takeaway no-capture, the 10-cap, detail ordering + history
  incl. the defensive unlinked leg, list search across spellings,
  update length/concurrency, address CRUD with default exclusivity
  and no-promotion-on-delete, uncapped staff adds, cross-tenant
  `orders.not_found`, permission guards, suspended tenant, and the
  erasure extension; +1 snapshot fact for the new tables' facets,
  the pinned index name, and the query-filter split).
- `Dastarkhwan.WebHttp.Tests` — **48/48 executed green** (baseline
  45; +3: customer routes answer for the owner and reject anonymous
  callers, the history route's list semantics + guarding, and a
  customer write without tenant scope refused by the Access filter).
- `CoreKit.PostgresSecurity.Tests` — **35/35 via the local skip
  path** (no PostgreSQL reachable in the sandbox); the 49 → 51 pins
  execute for real in CI.
- `dotnet ef migrations has-pending-model-changes` — clean.
- Backfill leg: reported complete, not independently verified (see
  §8) — no PostgreSQL was reachable at build time.

## Addendum (2026-12-09, R2 review L-5)

- §2's wording of the list-search phone-prefix rebase is narrower
  than what landed: besides a leading `0` or `92`, the landed
  normalisation also re-bases a bare `3…` prefix (a Pakistani mobile
  written without trunk or country code, e.g. `3001234567`) onto
  `+92` before the prefix match (`OrderService.Customers.cs`). The
  behaviour is deliberate and stays; this note corrects the record,
  not the code.
