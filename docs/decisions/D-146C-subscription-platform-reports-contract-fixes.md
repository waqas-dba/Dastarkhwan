# D-146C — Subscription/Platform/Reports contract fixes (audit items 7, 8, 11)

Date: 2026-12-10. Owner authorized backend fixes. All DTO changes additive
(trailing optional fields); no removals.

## Item 7 — Public plans filter PubliclyDisplayed
`ListPlansAsync(includePrivate: false)` now projects only entitlements whose
feature is `PubliclyDisplayed` (one catalogue read per page; missing feature
row = excluded, fail closed). Platform listings unchanged. No frontend
allowlist interim existed to remove (the pricing page renders what the API
sends; unknown keys were prettified — they no longer arrive).

## Item 8 — Names, pending plan change, PKT report days
- `SubscriptionSummaryDto`, `DuePaymentDto`, `ManualPaymentDto` gain
  `TenantName`; `BranchSalesDto` gains `BranchName`. Names stay the owning
  module's fact: tenant names are composed by the Integration endpoint layer
  (`TenantNameEnricher`, the `OwnerWhatsAppUrl` pattern) on platform
  subscriptions/dues/pending-payments, tenant current/history, and the
  platform tenant-detail subscription leg; branch names are resolved inside
  Orders through Store's `IBranchResolver` contract (one list read).
  Mutation responses and service-only rows leave `TenantName` null.
- `SubscriptionSummaryDto` gains the pending plan-change projection:
  `PendingPlanVersionId`, `PendingPlanName`, `PendingBillingCycle`,
  `PendingChangeAtUtc`, `PendingChangeRequestedAtUtc`,
  `PendingPlanChangeStatus` ("Pending" exactly when a change is recorded —
  the model holds no other status — else null).
- Daily report buckets move from UTC dates to shop-local dates
  (`OrdersOptions.ReportingTimeZoneId`, bound from the `Orders` config
  section, default `Asia/Karachi`; offset taken at the range midpoint, exact
  for no-DST zones; unknown zone falls back to Asia/Karachi). Ranges remain
  caller-supplied UTC instants, so the series still reconciles with the
  range summary. Supersedes D-130's UTC bucketing.
- Frontend drops the tenants-list name join (`useTenantNames`/`listAllTenants`
  removed), the local pending-change interim, and the UTC-day caveat;
  zero-fill now spans Pakistan dates.

## Item 11 — Payment-instruction delete; entitlement source
- `DELETE /platform/subscriptions/payment-instructions/{id}` →
  `DeletePaymentInstructionAsync`: same `platform.subscriptions.manage`
  guard (endpoint + service), audited as `payment_instruction.deleted`
  (method in the reason), 404 when missing. Distinct from hiding
  (Active=false upsert). UI gains a confirmed Delete action on saved rows.
- Entitlement projections stamp `Source` ("Plan" | "Override",
  `EntitlementSources`) on `EntitlementInput` (output-only; ignored on
  input, never persisted) and `EffectiveEntitlementDto.Source` (null when
  unconfigured). UI: overrides editor keys off the marker (diff fallback for
  unmarked rows); tenant detail shows an Override badge line.

## Verification
Scoped builds (Subscription.Tests, Orders.Tests, Integration) 0 errors;
reflection-runner facts: 3 new subscription facts + 4 reporting facts pass
(vstest testhost does not connect in this sandbox). Full-solution build was
blocked by a parallel lane's in-flight Identity work, unrelated to this lane.
