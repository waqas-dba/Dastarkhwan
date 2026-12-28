# D-176 — Commission trial billing: collection Option A, CT-01…CT-10 (2026-12-28)

Owner approved 2026-12-28 15:25 PKT: **Collection Option A (normal cycle) +
CT-01…CT-10 implementation**. This record is CT-01. It builds on D-174
(hybrid subscription + commission, BILL-02 authoritative spec) and does
not reopen D1–D9.

## Rulings recorded

1. **Collection timing = Option A, normal cycle.** Trial-accrued
   commission is billed in arrears on the normal statement chain — the
   same statements/invoices as paid-period commission. Not a trial-end
   lump sum (Option B), not a separate settlement schedule (Option C).
   Trial commission is calculated, recorded and recoverable under every
   outcome (convert, expire, cancel, suspend, never convert); it is
   never deleted or waived by a lifecycle event. Forgiveness exists only
   as the audited acts D-174 already defines (exception waive,
   manual credit, grant-credit), each reasoned and tenant-visible.
2. **Statement cycle: D1 30-day slices are kept, flagged.** The coded
   cycle is fixed 30-day slices anchored at episode start (annual:
   12×30 + 5-day stub), generated automatically by the lifecycle sweep
   (CT-05) with the manual generate-due path retained. This is **not**
   literally the subscription calendar cycle: monthly subscription
   periods are calendar-cycle and the two drift. The owner's
   "subscription cycle" wording is reconciled as "the normal recurring
   billing rhythm" (Option A), not a re-anchoring rebuild. If the owner
   later wants slices re-anchored to subscription periods, that is a
   separate rebuild + migration decision; issued statements and the
   watermark never move either way.
3. **Trial-start trigger.** Commission applies from the first trial
   order only when the tenant is already Live-enabled before/at trial
   start (zero backfill is structural: orders completed before Live
   enablement never accrue). The trial-start activation workflow
   (CT-04) therefore runs *before* the trial trades: it checks the
   effective rate resolves (branch → tenant → plan → platform), lists
   shops with a missing rate before any enablement, shows the
   effective-rate disclosure, and records the merchant's consent
   (CT-03). **Nothing in CT-01…CT-10 enables charging**: the
   `subscription.commission` flag stays born-dark, Live enablement
   stays the existing explicit platform act, and rates, D10 tax review,
   disclosure sign-off, shadow reconciliation, production RLS and the
   owner's go-live word remain separate owner gates.
4. **Commission tab hidden while dark.** The merchant Commission tab is
   absent while commission is not live for the shop (flag dark / no
   Live interval and no issued history), per the contextual-visibility
   principle (born-dark = absent). Issued statements/debt, if any ever
   exist, stay visible and payable — hiding a real bill is never
   allowed. Shadow remains invisible to merchants exactly as before.
5. **Mid-trial payability copy (review P1-4).** A statement period can
   end mid-trial (long/extended trial), so disclosure copy must not
   promise "you do not pay it now". The approved wording says commission
   is counted during the trial and billed on the normal statement
   cycle; a bill can arrive and fall due during a long trial, and
   paying it does not convert or extend the trial.
6. **Safe defaults, owner-correctable (CT-08).**
   - *Test orders accrue.* There is no test-order concept in Orders;
     a completed staff/test order accrues like any other completed
     order. Relief is the existing audited manual credit (or an
     explicit 0% branch rate), never a silent exclusion. A future
     test-order flag is a separate owner decision.
   - *Bad-debt residual stays owed.* Commission on a completed order
     whose cash was never collected (counter/dine-in/takeaway) remains
     owed; the collected-cap refund residual likewise. Correction is
     manual credit pre-invoice or grant-credit post-invoice, reasoned
     and visible — never silent write-off, never deletion. Unpaid
     commission remains visibility-only (D3): it never suspends a shop
     by itself.
   - *Calc version.* Every accrual stamps `CalcVersion` (1 = D-174
     formula `Round(Total × RatePercent / 100, 2, AwayFromZero)` on the
     entire `Order.Total`). A formula change must mint a new version
     before shipping; old rows are never reinterpreted.
   - *Statement numbering.* Each statement gets an immutable human
     number `DK-COM-{yyyyMMdd}-{seq}` (per-tenant sequence assigned
     inside the claim transaction under the money lock). Sequential
     *invoice* numbering remains a D10 professional-advice question;
     invoice numbers keep the existing shape.

## What CT-02…CT-10 build (summary)

Trial/status snapshot on accrual + exception and trial/non-trial split
on statements (CT-02); effective-rate disclosure everywhere + consent
record (CT-03); trial-start activation/readiness workflow with
missing-rate list (CT-04); automatic statement generation in the
lifecycle sweep including final on expiry/cancellation, exactly-once,
manual path retained (CT-05); platform money dashboard/reports/export
from server aggregates (CT-06); merchant trial subtotal, Part-paid /
Overdue badges, COD-vs-commission distinction, tab absent while dark
(CT-07); calc-version, statement numbering, test-order + bad-debt
policy above (CT-08); test-matrix gaps (CT-09); journey evidence
(CT-10).

## Gates that remain the owner's

Rates and their values, D10 tax treatment, merchant-terms/disclosure
legal sign-off, shadow reconciliation, production RLS activation, and
the explicit go-live word. Until then: **nothing charges**.

## Fix cycle 1 (CT review FAIL P1×4 P2×6, 2026-12-28)

- **P1-1 contract seam.** FE dashboard/activation now read the BE
  DTO field names verbatim and validate payloads at the seam: a
  missing/non-finite money field is an error state, never
  undefined rendered as Rs 0. Cross-seam fixtures pin the exact
  camelCase keys on both sides.
- **P1-2 branch-aware bound consent.** Disclosure names every
  branch special rate (names composed in Integration) beside the
  shop rate. Consent is bound to rate + source + branch-rate set
  + wording version: a rate change, missing → set, or a branch
  rate appearing re-asks with a rate-change notice naming old vs
  new. The acknowledgement card is reachable on the Plan & bills
  overview while the Commission tab is absent dark (trialling
  without bound consent, or any rate change).
- **P1-3 durable trial end.** `TrialEndedAtUtc` mirrors the
  scheduled end while trialling, freezes at conversion/rollover
  (earlier of scheduled end and converting instant), and never
  moves at later renewals. Trial snapshots derive from it, not
  the moved current-period start. Migration backfills legacy
  converted rows from the then-current period start (the old
  derivation's value, frozen).
- **P2 sweep cursor.** Statement sweep rotates candidates by
  tenant id past a process-wide cursor; no tenant starves behind
  a fixed first page. Multi-instance overlap stays safe via the
  generator's exactly-once protocol.
- **P2 consent unique index.** One standing record per (tenant,
  kind, wording, rate, source, episode, branch set), NULLS NOT
  DISTINCT; concurrent replay returns the standing record.
- **P2 enablement consent explicit scope.** `Enablement` is
  reserved vocabulary with no caller: platform Live enablement
  can never consent for the merchant, and the tenant endpoint
  refuses the kind. Readiness shows NoConsent instead.
- **P2 tab history.** Open exceptions/adjustments are history:
  the Commission tab stays reachable dark when they exist.
- **P2 dashboard.** CSV is RFC4180-quoted incl. CR with
  spreadsheet formula-injection defence; store rows carry tenant
  names; `Ready` means no blockers at all, with
  `DisclosureReady` the narrower rate + bound-consent leg.
- **CT-09/CT-10.** Added overdue-non-suspension, COD separation,
  expiry-final, late-after-renewal, cursor, unique-index and
  cross-seam tests. Concurrency is proven at the unique-index /
  exactly-once protocol level in-process; a real PostgreSQL +
  real-stack browser journey remains unproven in this sandbox
  (no PG, no live browser) and is labelled as such in the
  evidence doc. Flag stays born-dark; nothing charges.

## Fix cycle 2 (CT review, 2026-12-28)

- **Sweep cursor ordering.** Candidates are sorted in memory with
  `Guid.CompareTo` — the same order the cursor search uses, by
  construction. Database uuid ordering is a provider detail that
  must not define the cursor contract; a DB-ordered list searched
  with CompareTo rotates correctly only while the orders happen
  to agree. Deterministic-GUID rotation test (sign-boundary ids,
  inserted out of order) pins it.
- **Activation branch names.** Trial-activation branch special
  rates now carry branch names composed in Integration per row
  tenant (decoration: failure degrades to null), matching what
  the FE fixture already showed.
- **Copy contradictions.** Shop-level 0% beside a positive branch
  special rate is scoped ("your shop rate is 0% … except at
  branches with their own special rate") in the BE disclosure and
  both FE trial lines; the merchant rate card and platform 0%
  warnings no longer claim "no commission at all". A branch-only
  (or source-only) consent re-ask names that change and says the
  shop rate is still X% — never "was 3%, now 3%".
- **Consent index in the EF model.** `AreNullsDistinct(false)`
  (Npgsql 10) models NULLS NOT DISTINCT in the DbContext and
  snapshot, matching the index the fix-cycle-1 migration created
  by raw SQL; no new migration. A guard test pins model +
  snapshot so a future scaffold cannot drop the clause.
- Flag stays born-dark; nothing charges.
