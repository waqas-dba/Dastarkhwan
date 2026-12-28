# CT-10 journey evidence — commission trial billing (2026-12-28)

Evidence level: **synthetic / mock + in-process service tests only.**
No real-stack browser journey was run for this round (the worker had
no live browser; parent to arrange the browser leg after rebase if
wanted). Nothing here enables charging: the `subscription.commission`
flag stays born-dark, and rates/tax/shadow/RLS/go-live remain owner
gates (D-176).

## Journey legs and where each is proven

| Journey leg | Evidence |
|---|---|
| Trial start shows effective-rate disclosure (set rate, explicit 0%, missing rate — never silent) | FE `commission.test.tsx` trial-line tests (both copies identical); `SubscriptionPage.test.tsx` trial disclosure describe; `OnboardingPage.test.tsx` trial+rate test |
| Consent recorded at trial start, replay idempotent, failure named not silent | BE `CommissionTrialBillingCtTests.Disclosure_EffectiveRateConsentAndReplay`; FE consent POST in choose/onboarding flows + Commission tab acknowledgement card test |
| Trial order accrues with Trialing snapshot + calc version; staff/test order accrues (CT-08 default) | BE `TrialOrder_AccruesWithTrialSnapshotAndCalcVersion` |
| Completion at/after trial end is not trial | BE `OrderAtTrialEnd_IsNotTrial` |
| Missing rate → exception carries trial snapshot; recovery stamps accrual | BE `MissingRateException_CarriesTrialSnapshot_RecoveryStampsAccrual` |
| Platform sees trialling shop missing a rate before enablement | BE `TrialActivation_ListsMissingRateShop`; FE platform dashboard/trial-readiness test |
| Automatic sweep generates due slice exactly once; trial split foots; statement number present; manual generate-due creates no second | BE `Sweep_GeneratesDueSliceExactlyOnce_WithTrialSplitAndNumber` |
| Cancellation → episode-final statement exactly once; commission invoice survives/payable | BE `Sweep_EpisodeFinalOnCancellation_ExactlyOnce` |
| Flag off → sweep generates nothing (born-dark) | BE `Sweep_FlagOff_GeneratesNothing` |
| Platform dashboard aggregates + CSV export; merchant trial subtotals | BE dashboard/CSV/summary test in `CommissionTrialBillingCtTests`; FE trial subtotal + COD distinction test |
| Merchant tab absent while dark with no history; visible Live/with history; Part-paid/Overdue badges | FE `commissionTabVisible` + `statementBadge` tests; `SubscriptionPage.test.tsx` dark-tab test |
| Multi-tenant statement numbering (same sequence per tenant) | BE `CommissionCapacityTests` (20 tenants generate in one run) |

## Not proven here (honest gaps)

- Real-stack browser journey (trial grant → order → statement → pay →
  refund next statement → expiry final) on the running app — needs
  the parent's browser delegation after DP/DS rebase.
- PostgreSQL RLS pins updated with real seeding (103 policied tables,
  subscription policies 55) but the PostgresSecurity suite needs a
  scratch PostgreSQL; compile-verified only in this round.
- Refund-after-statement next-credit and payment verification legs
  rely on the pre-existing BILL-06…09 suites (full Subscription.Tests
  run), not new CT-10-specific cases.

## Fix cycle 1 evidence (2026-12-28)

Evidence level unchanged: **synthetic / mock + in-process
service tests only.** No PostgreSQL is available in this sandbox
(no psql/postgres/docker) and no live browser, so CT-10
real-stack/PG remains **not proven here** — parent to arrange
after rebase. New legs proven in-process / mock:

| Leg | Evidence |
|---|---|
| Dashboard/activation FE-BE contract, never undefined Rs 0 | BE `DashboardActivationDisclosure_PayloadKeysMatchFeContract`; FE real-payload dashboard test + seam-validation refusal test |
| Branch-aware disclosure, bound consent, re-ack on change/missing→set, rate-change notice, dark recovery | BE `ConsentBound_RateChangeAndBranchRate_Reask`; FE rate-change/branch-line tests, disclosure-card re-ask test, dark overview recovery test |
| Durable trial end, late-after-renewal | BE `LateAfterRenewal_TrialSnapshotUsesFrozenTrialEnd`, updated `OrderAtTrialEnd_IsNotTrial` |
| Sweep cursor / consent unique index / enablement scope / tab exceptions / CSV escape+names / Ready | BE `SweepCursor_RotatesTenantsAcrossPasses`, `ConsentUniqueIndex_DuplicateInsertRefused`, Enablement refusal inside consent test, `Summary_OpenExceptionOnly_HistoryTrue`, `DashboardCsv_EscapesFormulaAndCommaNames`, `TrialActivation_BlockersMeanNotReady_DisclosureReadySeparate` |
| CT-09 overdue non-suspension, COD separation, expiry final | BE `OverdueCommission_NoSuspension_CodSeparated`, `Sweep_EpisodeFinalOnExpiry_ExactlyOnce` |
| Concurrency | Unique-index arbitration + record-replay catch in-process; true parallel PG concurrency NOT proven (no PG) |

## Fix cycle 2 evidence (2026-12-28)

Same evidence level: synthetic / mock + in-process tests; no PG,
no live browser in this sandbox.

| Leg | Evidence |
|---|---|
| Sweep cursor CompareTo ordering, no starvation | BE `SweepCursor_RotatesTenantsAcrossPasses` with deterministic sign-boundary GUIDs inserted out of order |
| Activation branch names on the wire | BE `TrialActivation_BranchNamesEnrichedPerRowTenant` (working + throwing reader) |
| 0% + branch copy, branch-only rate-change copy | BE `Disclosure_ZeroShopRateWithBranchRate_ScopedWording`; FE trial-line both-copies, rate-change notice, disclosure-card branch-only heading, scoped 0% card/warning tests |
| NULLS NOT DISTINCT in EF model + snapshot | BE `ConsentUniqueIndex_NullsNotDistinct_InModelAndSnapshot` + facet shape |
