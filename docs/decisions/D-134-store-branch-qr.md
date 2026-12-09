# D-134 — Store/branch QR codes (A-02)

- **Status:** Implemented (A build program Round 5, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
  PRD §2.2's text requires the downloadable/printable artifact, which is
  the recorded basis for the QRCoder adoption in §7 below.
- **Baseline:** `674df99` (A build program Round 4 head). Closes A-02
  of the Missing-Functionalities review (PRD §2.2/§11). Format follows
  D-118..D-133. Design: `~/workspace/abuild-design/D3-store-qr-whatsapp.md`
  §A-02 in full; this record adjusts its draft decision text (§A-02.4)
  to landed reality where Rounds 1–4 and the B fix program had moved the
  ground (notably: the RLS baseline on this tip was 51, not the design's
  47, so the delta lands at 52).

1. **One table, two scopes.** `STO_StoreQrs` carries store-scope and
   branch-scope codes in one append-only lifecycle table (scope
   discriminator + pairing check constraint: store scope ⇔ BranchId
   NULL, branch scope ⇔ BranchId NOT NULL; StoreId always present and
   denormalized onto branch rows from their branch at issue, exactly as
   `BranchTableQr` denormalizes BranchId; the resolver cross-checks it).
   Token machinery is ST-08's verbatim: 256-bit CSPRNG, base64url 43
   chars, SHA-256 lowercase-hex hash-only storage via the existing
   internal `TableQrToken` helper (reused as-is — same assembly, no
   rename, no new helper), no expiry, two-value status, closed
   revocation vocabulary (`rotated`/`revoked`/`store_closed`/
   `branch_closed`), raw token disclosed exactly once in the
   issue-or-rotate response, per-scope advisory locks
   (`store:store-qr:{storeId:N}`, `store:branch-qr:{branchId:N}`),
   23505 ⇒ `store.concurrency_conflict`. No TenantId, no query filter —
   the fourth sanctioned filter exception, on exactly the BranchTableQr
   grounds (STR-SEC-006): resolution starts from the token; tenancy is
   established from the row's chain. Landed-reality note: EF Core's
   model allows one index per property set, so the plain StoreId /
   BranchId indexes the design listed are the two scope partial uniques
   themselves (each is an index on its column, and every management read
   filters on the live row the partial index covers); no second,
   redundant index exists.
2. **Public landing is a redirect.** `GET /qr/{token}` (anonymous on
   this endpoint only, handler handed ONLY `IStoreQrResolver`,
   `store.public` policy) resolves oracle-free (legs: well-formed at
   zero queries, known, Active, pairing intact, branch Active +
   branch.StoreId == row.StoreId, store Active, tenant Active; nothing
   cached) and answers **302** — never 301/308 — to the relative
   canonical `/s/{slug}` or `/s/{slug}/branches/{code}` path, or one
   identical 404 `store.qr_invalid` ("The QR code is not valid.").
   `Cache-Control: no-store` rides success and failure alike. The
   strict 20/min/IP rate-limit partition is narrowed from `/qr` to
   `/qr/table`, so `/qr/{token}` draws from the standard 60/min/IP
   `store.public` partition (a shop-wall QR is scanned by many customers
   behind one carrier-grade NAT egress IP).
3. **The §11 identifier is the token, not the slug and not the host.**
   The payload minted into print is `{PublicStorefront:BaseUrl}/qr/{token}`
   on the Dastarkhwan-controlled host — a new Web-composition config
   section `PublicStorefront`, key `BaseUrl` (absolute, no trailing
   slash), registered as a singleton options object consumed by the
   Integration endpoint layer; NEVER read from the request Host, NOT
   Store-module config. Fallback when unset: request scheme + host
   (development only). The production value is launch data — this round
   ships config + dev fallback only, no production value. The token
   survives slug renames (resolution answers with the current canonical
   slug) and custom-domain changes (the Domain module is untouched and
   unneeded).
4. **No entitlement gate** — at issue, revoke, image, or resolution
   (ST-08 furniture precedent: a QR code is printed identity, not a
   capability; capabilities stay gated where they act — storefront
   visibility, digital menu, ordering channels). Revocation is a kill
   switch and is never blocked by anything but the Closed freezes.
   Consequence: no launch-data-pack dependency for A-02.
5. **Issuance vs visibility.** Codes may be issued for Draft/Suspended
   stores and branches (pre-printing); resolution requires Active store
   (+ Active branch for branch scope) and Active tenant; `IsPublic` is
   NOT a resolution leg — the storefront gate decides visibility after
   the redirect. Suspend never revokes (the resolver gate darkens the
   code while suspended; reactivation must not force a reprint); Close
   revokes in the same save — store Close revokes the live store-scope
   QR AND every live branch-scope QR of the store (reason
   `store_closed`, one staged audit row per QR under the single
   `store.closed` operation, entity types `store_qr`/`branch_qr`);
   branch Close revokes that branch's live QR (reason `branch_closed`,
   under the single `branch.closed` operation). The hooks are
   implemented as helpers in `StoreService.StoreQrs.cs` called from the
   two status funnels, so the `StoreQrs` set is touched only from the
   service partial, the resolver, and the DbContext configuration.
   Slug change touches nothing.
6. **Image at issue only.** Hash-only storage makes re-download of a
   live code's image impossible by construction; the PNG endpoints
   (`POST /store/qr/image`, `POST /store/branches/{branchId}/qr/image`)
   are issue-or-rotate operations returning `image/png` (attachment
   filenames `dastarkhwan-qr-store-{slug}.png` /
   `dastarkhwan-qr-branch-{slug}-{code}.png`, `Cache-Control: no-store`),
   branching on the service result's IsSuccess before rendering — a
   failure answers the normal Problem shape, never a half-rendered
   success. A lost print is recovered by rotation + reprint, the ST-08
   lost-token doctrine. The JSON issue endpoints wrap the same service
   result in an Integration-local `StoreQrIssueResponse(Qr, RawToken,
   PayloadUrl)`.
7. **Dependency: QRCoder 1.9.0, Integration only.** Adopted per design
   §A-02.7-R1: MIT, pure managed .NET, and its `PngByteQRCode` renderer
   (ECC level Q, 20 px/module) produces PNG bytes with NO
   System.Drawing / libgdiplus dependency — decisive on this
   Linux-hosted stack. Pinned at version **1.9.0** (current stable at
   implementation time) in `Dastarkhwan.Integration.csproj` only;
   `CoreKit.Store` and `CoreKit.Store.Contracts` gain no dependency
   (pinned by architecture tests in both Store.Tests and
   Architecture.Tests). Rejected alternatives stand as recorded in the
   design: hand-rolled encoder, ZXing.Net (System.Drawing PNG path),
   client-side rendering (no frontend yet; §2.2 requires the artifact
   from the platform).
8. **Accepted risk.** The token rides in the URL path and therefore in
   access logs. Accepted because the token is a revocable public
   pointer conferring no privilege — no identity, payment, staff
   capability, table context, or PII — strictly weaker than the D-052(e)
   table-token acceptance. Any future feature that lets a store/branch
   code DO more than redirect reopens this clause.
9. **Schema / RLS.** One Store migration `AddStoreQrs`
   (`20261209114141`, EF-scaffolded, snapshot never hand-written): one
   CreateTable + indexes, carrying in its Up the RLS SQL for the new
   table (ENABLE + FORCE + `tenant_isolation` policy, template (c)
   EXISTS-over-parent over `STO_Stores` via StoreId, provider-guarded)
   and in its Down the policy drop → NO FORCE → DISABLE before the
   DropTable. **RLS total 51 → 52**: both PostgresSecurity pins moved
   (RoleAndStartupTests forced count 52L and store-schema policy count
   9 → 10; TenantIsolationTests 52) and
   `docs/database/RLS-IMPLEMENTATION-PLAN.md` §2.3 gained the
   `STO_StoreQrs` row and the 52 counts line. No data migration — no
   store has a QR until an operator issues one.
10. **Review trigger:** first executed CI verdict; any ruling that
    store/branch QRs become a plan feature (reopens §4); the Domain
    module landing (re-confirms §3); any feature attaching capability
    to this token (reopens §8).

## Verification

- `CoreKit.Store.Tests` — **377/377 executed green** (baseline 339;
  +38: 32 in new `StoreStoreQrServiceTests.cs` — both scopes' lifecycle
  incl. rotate/revoke/404-on-no-live-code/Draft issuance/fresh-manage
  and T-3 guards/double-issue sole-survivor/raw-insert partial-unique
  backstops on both scopes + the pairing check; Close-revokes-both-
  scopes, branch-Close-revokes-its-QR-only, Suspend-revokes-nothing on
  both scopes, slug-change survival, audit hygiene; the resolver oracle
  incl. malformed-at-0-queries via counting interceptor,
  pairing-corrupted row, tenant suspended/throwing/unwired; non-legs
  pinned: non-public store resolves, throwing entitlement reader still
  resolves, closed-hours instant resolves — and 6 in new
  `StoreStoreQrArchitectureTests.cs`: hash-only entity, StoreQrs
  anchored-files pin, resolver single-consumer pin, token material in
  no DTO except `IssueStoreQrResult.RawToken`, QRCoder in no CoreKit
  project, live-model shape. The ST-08 token-helper pin in
  `StoreTableArchitectureTests` grew its sanctioned call-site set by
  the new partial, as designed. Migration snapshot parity is the
  existing MigrationSnapshotTests' both-directions differ, green.)
- `CoreKit.Architecture.Tests` — **171/171 executed green** (baseline
  168; +3 in new `StoreQrResolutionPinTests.cs`: resolution route
  exists/anonymous-only/coexists with `/qr/table/validate` +
  `/qr/table/orders` and is pipeline-mapped; strict-partition predicate
  covers `/qr/table` and not `/qr/{token}`; QRCoder referenced only by
  Dastarkhwan.Integration).
- `Dastarkhwan.WebHttp.Tests` — **55/55 executed green** (baseline 50;
  +5: `/qr/{token}` draws from the 60-partition while
  `/qr/table/validate` keeps 20 (two new facts in
  `StorePublicRateLimitTests`, each on its own host); new
  `StoreQrHttpTests` on the shared fixture — issue → resolve happy path
  302 + Location `/s/{slug}` + no-store, PNG endpoint 200 image/png +
  attachment filename + PNG magic, unknown/malformed → the identical
  404 `store.qr_invalid` shape. The branch-scope resolve happy path is
  NOT asserted at HTTP level: the WebHttp harness seeds no subscription
  entitlements, so no branch can be created through the real surface in
  this fixture — the ST-08 HTTP-caveat pattern; branch resolution is
  covered at the service/resolver level above.)
- `CoreKit.PostgresSecurity.Tests` — **37/37 via the local skip path**
  (no PostgreSQL reachable in the sandbox; baseline 35, +2 in
  `ChildTablePolicyTests`: tenant A's STO_StoreQrs rows invisible under
  tenant B's GUC, visible under system scope; cross-tenant parent
  insert rejected 42501 — with seeded store-scope and branch-scope rows
  in SeedData). The 52 pins execute for real in CI.
- `Dastarkhwan.Integration.Tests` — **40/40 executed green** (baseline
  40, unchanged; no new facts required — endpoint shaping is thin
  composition. One existing source pin, `AnonymousSurfaceHardeningTests`
  Sec7, initially tripped because `MapStoreQrResolution` was first
  placed between `MapStore` and `MapStoreQrValidation`, inside that
  pin's scanned region; the method now sits after `MapStorefront`, the
  pin is untouched, and the suite is green.)
- `dotnet ef migrations has-pending-model-changes` — clean for
  StoreDbContext.
- CI gate note: CI #452 (head `ab884ee`) and the run for `674df99`
  could not be observed from the sandbox (Actions API 403 via the
  connector's tool set; the actions-page fetch served a stale cache
  showing #452 In progress with no `674df99` run listed) — the same
  observation failure Rounds 3–4 reported. Local baselines reproduced
  exactly again this round.

## Addendum (2026-12-09, R5 review Findings 1–3)

- Finding 1 (the CI #454 `test-store` failure): the Verification
  section above claims `CoreKit.Store.Tests` — **377/377 executed
  green**. That claim was wrong at `96089a5`: the suite was 376/377,
  because `MapStoreQrResolution` sat between `MapStorefront` and the
  `StorefrontNotFound` helper, inside the source region pinned by
  `StorePublicArchitectureTests` (exactly 5 `.AllowAnonymous()` /
  5 `RequireRateLimiting(StorePublicPolicy)` in that region), so the
  pin counted 6 of each and failed. Fixed in this commit by pure code
  motion: `MapStoreQrResolution` now sits below the
  `StorefrontNotFound` helper (still after `MapStorefront`, routing
  unchanged, the pin neither weakened nor re-scoped), and the suite
  is 377/377 again.
- Finding 3(b): §1's landed-reality note — "every management read
  filters on the live row the partial index covers" — is overbroad.
  The store-Close sweep (`RevokeLiveStoreQrsOnStoreCloseAsync` in
  `StoreService.StoreQrs.cs`) filters on `StoreId` +
  `Status = 'Active'` across both scopes with no `Scope` predicate,
  so neither scope partial unique index covers it and it runs as a
  sequential scan. It is a rare lifecycle operation and correctness
  is unaffected; this note corrects the record, not the code.
- Finding 2, for completeness: §9 describes `AddStoreQrs.Down` as
  dropping the policy before the table, but as landed its raw SQL
  ran unconditionally while `Up` guards behind `ActiveProvider`.
  `Down`'s raw-SQL portion now carries the same
  `Npgsql.EntityFrameworkCore.PostgreSQL` provider guard as `Up`.
