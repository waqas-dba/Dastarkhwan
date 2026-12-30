# D-177 — Plan/billing Phase 4 payment safety fixes (2026-12-29)

Source: plan/billing/payment UX review 2026-12-29, Phase 0 + Phase 4
(backend safety only). Financial rules unchanged: partial and
overpayments stay submittable/recordable (MVP-05), overpayment credit
stays purpose-agnostic tenant money applied FIFO to the next bill
(cross-purpose preserved and now documented/pinned, not changed),
no online payment, commission stays born-dark.

Phase 0: remote master `4552ffc` verified via GitHub; the seven
payment-surface files are blob-identical to local audited `c6f1d09`,
so the review's backend findings stand at head.

Fixes:

- **Reference reuse app/DB agreement.** The
  `UX_SUB_ManualPayments_Method_Reference` index has no same-invoice
  exception; the application check had one, so same-invoice reuse
  reached the index and was misclassified `payment_pending`. Both
  the pre-check and the unique-violation classification now mirror
  the index predicate exactly (Rejected/Expired/Withdrawn/Voided
  release) and answer `subscription.payment_reference_used`.
- **Cash-record idempotency.** `RecordCashPaymentRequest` gains an
  optional caller `IdempotencyKey` (stored namespaced
  `platform-cash-client-…`): identical retries replay, different
  details conflict, a voided recording under the key conflicts
  (new money needs a new key). Absent key = historical behaviour.
  Tenant submissions may no longer squat the reserved `platform-`
  idempotency-key namespace.
- **Proof beyond shape.** Submit verifies (host media verifier)
  the proof is a stored `payment-proof` upload in the tenant's own
  scope; one receipt proves one standing payment
  (`subscription.payment_proof_used`, released on
  reject/expire/withdraw/void). Media DELETE refuses a proof
  attached to a payment awaiting review (409 `media.in_use`);
  decided/never-submitted proofs stay deletable.
- **Amount scale/max.** Submit and cash amounts: at most two
  decimal places (never silently rounded by `numeric(18,2)`) and
  at most `SubscriptionOptions.MaxSubscriptionPrice` (D-100).
- **Purpose-separated pending counts.** `PlatformAttentionDto`
  gains additive `PendingPlanPayments` /
  `PendingCommissionPayments` (+ ageing legs) summing to the
  existing totals (BILL-07 §8.4).
- **Admin notification raise.** A committed submission raises the
  existing Notifications `ManualPaymentSubmitted` platform_ops
  kind through an Integration bridge (dedupe per payment id).
  Delivery stays behind the born-dark
  `notifications.push_delivery` flag and provider custody; the
  raise records the event and claims no delivery.
- **Submit tied to active instructions.** Once the platform
  maintains any payment instructions, a submission whose method
  has no active instruction with an account is refused
  (`subscription.payment_instructions_missing`, "do not pay yet").
  Bootstrap exception: no instruction rows at all keeps historical
  behaviour (launch readiness requires instructions before
  opening). Replays are never blocked by later changes.

No migration: no schema change (additive DTO/request fields only).
Evidence: `PlanBillingPhase4Tests` (8) plus related suites on the
SQLite harness leg; PostgreSQL leg runs in CI
(`ConnectionStrings__Default` switches the suite).
