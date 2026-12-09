# D-132 — Bulk menu edits (A-08)

- **Status:** Implemented (A build program Round 3, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
- **Baseline:** `bd0f02b` (A build program Round 2 head). Closes A-08
  of the Missing-Functionalities review (PRD §3). Format follows
  D-118..D-131. Design: `~/workspace/abuild-design/D5-bulk-detection-waiter.md`
  §A-08.

1. **Shape.** Two transactional endpoints over the existing single-item
   Catalog update paths — `POST /catalog/bulk/availability` and
   `POST /catalog/bulk/prices`, `catalog.manage` + `tenant.write`, the
   service re-checking fresh (`ResolveScopeAsync(Manage, fresh: true)`)
   — implemented as `CatalogService.Bulk.cs` on `ICatalogService`, with
   contracts in `CatalogContracts.cs`. **No new permission, no new
   table, no migration; RLS total unchanged (51).** B-23 seam re-check:
   the copy operations extracted NO shared row-mutation core (they
   build new rows inline), so the bulk paths compose the shared helpers
   that do exist — `ValidateMoney`, `Touch`/`TouchMenu`, `StageAudit`,
   `ResolveOwnBranchAsync`, `LoadEditableMenuAsync` — and batch-load
   their rows; the per-product `BumpMenusContainingProductAsync` loop
   is NOT reused on the product-price path (see §5).
2. **Drafts only.** Bulk edits mutate drafts; nothing reaches customers
   until the next explicit publish (D-076 decision 5 unchanged). The
   archived freeze is the existing `LoadEditableMenuAsync`
   (`catalog.menu_archived`). Placed orders are unreachable by
   construction (placement snapshots, D-006). Pinned by a test: the
   published snapshot's content is byte-identical after a bulk edit
   until re-publish.
3. **All-or-nothing.** Full-batch validation first (every id resolves
   inside the caller's store/menu — foreign ≡ missing, one
   `catalog.not_found`), every new price computed and money-validated,
   then ONE `SaveChanges` via `TrySaveAsync` (a concurrency clash
   answers `catalog.concurrency_conflict` and none of the batch
   lands). Partial success was rejected (design §A-08.3: the merchant
   must never be told "success" for a menu state they did not choose).
   A whole-batch failure names the offending ids in the problem's
   extension data (`itemIds`, ids only — no row data, so nothing
   cross-tenant can leak); `CatalogFailure` gained an optional
   `OffendingIds` member and `CanonicalProblem` an additive
   extra-extensions overload to carry them. Batch cap **200** ids;
   duplicate ids are de-duplicated before counting; an empty list is
   `catalog.validation`. Items already in the target state are no-ops
   (`AlreadyInState`), never failures.
4. **Availability targets** are: item overall (`IsAvailable`), the four
   channel-APPLICABILITY booleans (named applicability in the contract
   XML docs, per design §1 — there is no softer per-channel
   availability flag), or one branch's override leg (upsert via the
   existing override path; creating a row with `Price = null` is
   correct). Product activation is excluded (store-wide blast radius;
   the idempotent single endpoint exists). `BranchId` is required iff
   the target is a branch target and forbidden otherwise
   (`catalog.validation`); a foreign branch is `catalog.not_found`.
5. **Price targets** are the three existing price legs (override >
   item > base, D-076 decision 3); variant and modifier prices are
   excluded (absolute/additive prices with their own editors).
   Computation: `FixedDelta` new = old + Value (Value may be
   negative); `PercentDelta` new = old × (1 + Value/100), Value ∈
   (−100, +1000]; `SetFixed` new = Value. **Null price legs:** a delta
   against a null leg fails the WHOLE batch at validation, naming the
   item — never a skip, never an invented base (inventing one would
   silently change which fallback leg prices the item); `SetFixed` on
   a null leg is allowed (it creates that leg's price). Percent results
   are computed values, not entered ones: they round to 2 dp
   `MidpointRounding.AwayFromZero` (the Orders money-composition
   precedent), then must pass D-100 `ValidateMoney` — out-of-range
   fails the whole batch.
6. **ProductBasePrice result shape (landed).** The selection handle is
   the menu item; the mutation target is the DISTINCT product behind
   it. `Requested` reports the distinct affected products. `Changes`
   carries ONE row per affected product: `ItemId` = the **product id**,
   `OldPrice`/`NewPrice` = the base price before/after, and
   `OtherMenusBumped` = the number of OTHER menus placing that product
   whose draft revision the change bumped — the cross-menu effect of a
   shared-base-price edit is stated in the response, not hidden. (For
   the MenuItemPrice and BranchOverridePrice targets, `Changes` rows
   are per menu item, `ItemId` = the menu-item id, `OtherMenusBumped`
   = 0.) The bump itself is batched: one placement query + one menu
   load for the whole batch, each affected menu touched exactly once.
7. **Audit.** One `CatalogAuditLog` row PER CHANGED ROW via
   `StageAudit`: operations `catalog.bulk_availability_set` /
   `catalog.bulk_price_changed`; `EntityType` = `menu_item` /
   `product` / `branch_item_override` per target; `Reason` in the
   fixed house format carrying the batch facts, e.g.
   `bulk:percent:+10.00;old:250.00;new:275.00`,
   `bulk:channel:DineIn;old:true;new:false`. No audit row for
   `AlreadyInState` items (mutation-only discipline). Every mutation
   bumps the menu `Version` via `TouchMenu` (and every containing menu
   for product changes), so `HasUnpublishedChanges` stays truthful.
8. **B-02 seam finding (flagged, NOT fixed in this round).** The landed
   Manager role template (`Dastarkhwan.Web/Composition/
   ServiceComposition.cs`) does NOT contain `catalog.view` or
   `catalog.manage` — only the Owner template carries them. A
   Manager-only user therefore cannot use these bulk endpoints (or any
   Catalog write) until the template is corrected or the owner assigns
   a custom role. Per the round's scope this is recorded, not silently
   expanded into a template change; it wants an owner/B-program ruling
   alongside the other template gaps.

## Verification

- `CoreKit.Catalog.Tests/CatalogBulkEditTests.cs` — 20 facts: overall
  set with already-in-state counts; one channel target flips only that
  boolean; branch-override target creates a null-price override;
  foreign branch → `catalog.not_found`; fixed-delta and percent-delta
  happy paths incl. the 10%-on-255.55 → 281.11 rounding case; SetFixed
  on a null leg; delta on a null leg fails the whole batch with the
  sibling unchanged and zero bulk audit rows; negative-result price
  fails the whole batch; percent band validation; branch-override
  price upsert leaving the item price alone; ProductBasePrice distinct
  count + `OtherMenusBumped` + the other menu's
  `HasUnpublishedChanges`; one foreign item id fails the whole batch;
  cap (201) and empty-list validation; duplicate ids de-duplicated;
  archived menu refused; view-only actor denied at the service layer;
  audit exactly one row per changed row, none for no-ops, with the
  price reason format pinned; draft-only pin (snapshot byte-identical
  until re-publish); menu `Version` + item concurrency-stamp bumps.
- `Dastarkhwan.WebHttp.Tests/WebHttpSurfaceTests.cs` — +2 facts: both
  bulk routes exist and answer anonymous callers 401.
- Round 3 also landed the R1-review pre-step (L1–L4): the reporting
  range-guard fact now asserts the >366-day case on all five
  operations; a staff-activity Kind-leg pin; the D-130 addendum
  recording R1's WebHttp fixture mobile; and a deterministic
  customer-cancel race test. See D-130's addendum.
