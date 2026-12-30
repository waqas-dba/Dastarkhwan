# D-178 — Pay Bill sender facts, PAY- reference, compact Plan & bills (2026-12-30)

Source: owner Pay Bill workflow spec + compact-page directive,
2026-12-30. Manual payment only (D-149 stands); financial rules,
idempotency, proof security, permissions and commission
separation unchanged (D-177 stands).

- **Sender name + sender mobile are REQUIRED** on every tenant
  payment submission ("I've paid — Submit details"): bill and
  amount auto-filled (amount editable, part/over truth kept),
  method, transaction ID, payment date, sender name, sender
  mobile (shared Pakistani rule, stored E.164), optional receipt
  screenshot/PDF, optional note. Stored on the payment row
  (migration `20261230041203_AddManualPaymentSender`, additive
  nullable columns — legacy and operator-cash rows have no sender
  and none is invented; owner applies). Sender facts are bound
  into the idempotency fingerprint.
- **Submission reference** `PAY-XXXXXXXXXXXX` is derived
  deterministically from the payment id (no second numbering
  system): the same value on the submitted confirmation
  ("Under review — waiting for confirmation, not confirmed yet"),
  tenant payment history and the admin queue. The tenant's own
  transaction ID remains a separate field; duplicate transaction
  IDs stay refused (D-031) and duplicate confirm stays an
  idempotent replay.
- **Admin Payment verification** reuses the pending queue.
  Pending/under-review is ONE backend state
  (`PendingReview`) and is labelled as such — no fake separate
  under-review or confirmed count; confirmed payments leave the
  queue and their checked-by/when audit facts show in the
  business payment history (verifier name composed in the
  Integration layer from Identity facts). "Ask for corrected
  details" maps to reject-with-mandatory-reason + corrected
  resubmission, labelled plainly; rejection history stays
  visible to the tenant with the reason.
- **Compact Plan & bills** (D-162): compact status + amount/due
  strip, How to pay + I've paid immediately visible; Bills,
  Payment history, Plan details, Commission (contextual only)
  and History are secondary tabs below, one shown at a time.
  Deep links preserved: `?tab=pay|bills|payments|plan|commission|history`
  plus aliases `payment-history`, `plan-details`, `overview`.
  Activation still happens only on admin confirmation.
