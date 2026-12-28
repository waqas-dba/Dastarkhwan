# D-175 — Default plan auto-assignment at business creation; Kitchen board entitlement

Date: 2026-12-28. Status: owner-ruled, implemented (backend DP-01…DP-10).
Numbering: D-175 was the next free number per `docs/decisions/README.md`
(D-174 is hybrid commission, full text in root `decisions.md`). The known
D-165 numbering collision in older material is not reused or renumbered here.

## What changed

### 1. D-146F merchant plan selection is reversed

D-146F said the merchant selects a plan at store creation and no plan is
auto-assigned. That selection leg is **reversed**:

- The platform admin selects one **default plan version**
  (`PUT /platform/subscription/default-plan` with `planId` + `versionId`,
  permission `platform.subscriptions.manage`, reason required, optimistic
  concurrency). The config references that specific published, eligible
  version — not "whatever is current later" (owner extension 2026-12-28,
  superseding the research's plan-level design).
- At **business creation** the system auto-assigns the configured version
  to the new tenant: pinned to exactly that version even if a newer
  version has since published (the platform card flags
  `isCurrentPublishedVersion: false` with the newer version named; the
  admin re-points deliberately), monthly cycle server-fixed, catalogue
  monthly price, **trial forced to 0 days**. Eligibility of the
  configured version is re-checked fresh inside assignment.
- The merchant does **not** select a plan at registration or store creation.
  `POST /subscription/plans` (initial self-selection) now always refuses
  with a plain error. The change/upgrade path for an existing subscription
  is unchanged.
- Auto-assignment is **not payment** and is **not a trial**. The D-146F
  no-auto-trial rule is retained; this is not a return to the old D-026
  auto-trial. A free default starts `Active`; a paid default starts
  `Pending` with its first invoice due. Manual payment/activation rules are
  untouched. No assignment path auto-grants a trial: the default path forces
  trial 0, and platform assignment omitting `TrialDays` also grants no trial
  (the plan version's trial days are catalogue data, never an automatic
  grant) — only an explicitly stated `TrialDays` grants one.
- Changing the default never touches existing shops. Historical tenants are
  never swept. Assignment is idempotent: an existing current subscription
  always wins.
- If no default is set, or the set default has become ineligible (plan paused/archived, version unpublished/not yet effective,
  incomplete explicit values, inactive or mis-typed feature), business
  creation still succeeds as a shell but **no subscription and no invoice**
  are created, the failure is audited
  (`subscription.default_assignment_failed`), and the response says setup is
  pending. There is **no fallback plan** and no silent assignment. After the
  admin fixes the default, the owner heals with
  `POST /subscription/default-assignment/retry`.
- A private plan may be the default. It is assigned like any other, but it
  must not leak into the merchant catalogue or any merchant plan picker.
- Pausing or archiving the plan that is currently the default is refused;
  the admin must choose a different default first.
- Launch readiness fails while the default is missing or ineligible.

### 2. Pending clock truth

The first period starts at assignment, not at payment. Paying late buys the
remainder of that period; it does not restart the clock. An unpaid Pending
subscription expires at period end (~30 days for monthly) and the existing
lifecycle voids its initial invoice. While Pending, the existing
no-active-plan refusals stand: the merchant may set up what existing rules
allow, but publication/ordering follow the no-active-plan rules. Nothing in
this decision loosens those gates.

### 3. Rejoin and change-before-payment

- **Rejoin** after cancel/expire is default re-assignment through the same
  retry endpoint (trial forced 0 again, monthly, catalogue price). It is not
  merchant self-selection. Business creation itself never rejoins an ended
  episode: the onboarding assignment step heals only a never-subscribed /
  setup-pending shop (an existing current subscription always wins), so
  re-running business creation for a cancelled/expired shop assigns nothing
  and says so plainly — rejoin stays the owner's explicit retry act.
- **Change before first payment** stays refused while Pending. The error
  copy says plainly: pay the first bill first, then change at renewal — or
  contact support if a different plan is needed before paying. Support can
  still use the platform assignment tools; the merchant cannot self-serve a
  swap of an unpaid first plan.

### 4. Kitchen board entitlement (`kitchen.display`)

- New registry key `kitchen.display`, Boolean, plain name "Kitchen board",
  **Mandatory = false**. Publish completeness is now 14 keys: every plan
  version must carry an explicit value for all 14 before publish, and a
  default plan is eligible only with explicit values for all 14.
- **Basic does not include the kitchen board.** The Basic plan's explicit
  value is off. This is a plan-data value, not code: other plans may include
  it.
- The key gates the **kitchen board screen only**: the kitchen queue and
  kitchen transitions to Preparing/Ready. It does not gate Preparing/Ready
  from the Orders page, and the **kitchen ticket document / printing is
  outside the key** — tickets print regardless of this entitlement.
- Permission is checked first, entitlement second; refusal is a plain 403.
  Pending/Suspended/Expired/Cancelled, explicit false, and mis-typed
  (non-Boolean) values all fail closed.
- Bypass routes are deliberately not gated: order changes/counts,
  notifications, export, summary, table sessions, fulfillment and delivery
  transitions, and non-kitchen targets sent through the kitchen transition
  route by `orders.update` holders.
- `GET /subscription/kitchen-board-access` gives any authenticated tenant
  member (no `subscription.view` needed) one of `included`,
  `not_included`, `paused`, `legacy_included`, with no billing facts.

### 5. Values-before-enforcement cutover (existing shops)

Existing shops pinned to a plan version with **no explicit
`kitchen.display` value** are pre-key legacy shops: their board stays
allowed (`legacy_included`) until renewal or an override gives them an
explicit value. Explicit false denies, explicit true allows, and an
explicit tenant override always wins. No existing board switches off
because this key was introduced; the cutover is measurable per shop from
the pinned version's values.

### 6. Plan-change policies (owner extension 2026-12-28)

Classification is by money for the shop's current cycle: target price
above the agreed price is an **upgrade**; at or below is a
**downgrade** (scheduled). The request shape is unchanged; the server
decides timing — `atNextRenewal` no longer refuses when false.

- **Upgrade:** a full target-price invoice for the current cycle is
  issued at request. No proration, no credit, no refund. The renewal
  date and period are preserved — paying never resets the clock.
  Entitlements do not change before payment verification, and normal
  subscription-entitled business operations are **restricted** while
  the upgrade invoice is unpaid or awaiting verification (enforced in
  the entitlement reader, so every gate sees it; account access and
  read-only billing/payment stay available, and the summary reports
  `operationsRestricted` / `restrictionReason:
  "upgrade_payment_pending"`). Verified payment is the effective
  moment: the target snapshot applies, the restriction lifts, the
  renewal date stands. A rejected/failed payment never activates the
  upgrade and the restriction stands until payment verifies or the
  owner cancels the pending change (cancellation voids the open
  upgrade bill; it is refused while a payment is under review or a
  PlanChange bill is already paid/partially paid). If renewal rolls
  while an upgrade is unpaid, renewal proceeds on current terms and
  the pending upgrade, its invoice and the restriction stand; a later
  verified upgrade payment still applies the target. Held overpayment
  credit that already covers the whole upgrade bill is verified money,
  so that upgrade activates immediately with no restriction — this is
  not proration and creates no new credit. Cancelling a pending
  upgrade voids only that request's own upgrade bill; an unrelated
  pre-existing open PlanChange renewal bill stands. A plan that is
  the target of a pending change (upgrade awaiting payment, or
  scheduled downgrade) cannot be paused or archived until the
  change applies or is cancelled — the same guard shape as the
  default plan. If the target is nevertheless unavailable when a
  verified payment settles the upgrade bill (legacy/direct data, a
  race), the money is never stranded: it converts to held
  overpayment credit (next bill / refundable), the pending change
  clears, the restriction lifts, and the conversion is audited.
- **Downgrade:** scheduled for the next renewal. Current entitlements
  run until then; no refund or credit. The next invoice is priced at
  the target snapshot (price + cycle immutable on invoice and
  subscription), and the snapshot applies at the effective date even
  when usage is over the new limits: over-limit resources are **never
  auto-deleted**, and additions over the new limits are refused by the
  existing limit gates with clear errors. Scheduling warns plainly
  when current usage exceeds the target instead of blocking — and
  the same over-limit warning rides a dearer-but-smaller upgrade
  (price up, limits down). A scheduled/requested change's warning
  never says "try again", including when current usage could not
  be checked.
- **Agreement vs plan-change snapshot price:** the target snapshot
  wins. An agreement negotiated for the old terms (even a
  KeepAgreedPrice agreement on the same plan id, for a same-plan
  downgrade to a cheaper version) does not override the scheduled
  downgrade's snapshot price at renewal — on every path
  (RenewAsync invoice pricing, settlement, lifecycle sweep). The
  agreement governs ordinary same-terms renewal only; a plan
  change leaves it behind, exactly as the agreement record's
  plan/cycle pinning already stated. Upgrades likewise price at
  the full target snapshot.
- **Notifications during upgrade restriction:** the restriction
  binds the general entitlement reader and the operations gate,
  but the narrow notifications leg
  (`HasFeatureForNotificationsAsync`, restricted inside the reader
  to `notifications.push_alerts` only) deliberately bypasses it.
  Phone alerts — including billing and security alerts — therefore
  continue while an upgrade bill is unpaid/awaiting verification,
  provided the plan value is on; the leg grants no operational
  entitlement and answers no other key. A shop that cannot trade
  until it pays must still be reachable about the payment itself
  and about account security.
- **Cycle preservation:** a plan change never silently resets the
  period and never changes monthly↔annual. A cycle change in a
  plan-change request is refused plainly
  (`subscription.cycle_change_not_allowed`); support handles genuine
  cycle moves through platform tools.
- **One pending plan change maximum** per subscription. A second
  upgrade/downgrade request is refused with a clear conflict
  (`subscription.plan_change_pending`) and never overwrites the
  standing change; the owner cancels explicitly first. Requests run
  under the per-tenant advisory lock, so concurrent requests yield a
  single pending change.
- Audit records old/target plan, version, price and cycle, the
  invoice, the verified payment (or held credit), the effective
  moment and the actor for upgrades; scheduled downgrades and
  cancellations are audited likewise. Commission and lifecycle
  behaviour are otherwise unaffected.

### 7. Restriction interpretation (Q-U1, owner 14:31) and open flags

The upgrade restriction is implemented literally as **whole-shop**:
while an upgrade bill is unpaid or awaiting verification, every
subscription-entitled operation is restricted (the entitlement reader
refuses, the operations gate reports `upgrade_payment_pending`, the
kitchen board reads paused) — including after a renewal rollover,
which proceeds on current terms and never grants the target before
verified payment. What stays open is account access and **billing
read-only plus payment**: Plan & bills reads, invoice/payment lists,
payment submission, cancelling the pending upgrade, and the
notifications leg (§6). Verified payment (or cancelling the upgrade,
or the §6 held-credit conversion) lifts the restriction immediately.

Open items deliberately **not** invented here:

- **Q-M1 (owner pending):** voiding a payment / recording a refund
  does not deactivate a subscription or revoke entitlements already
  granted by that payment's settlement. No deactivation rule is
  implemented until the owner rules on it.
- **BA register (out of DP scope):** platform cancel, force-activate,
  manual invoice creation, and platform credit-balance read do not
  exist as platform operations in this program; flagged for the BA
  register, not built here.
- **Idempotency:** payment verification replays the same decision
  without re-settling; exact-full cash recording replays to the
  recorded payment; re-recording an identical agreement returns the
  standing record. Partial cash/credit recordings are legitimately
  repeatable real money (unique keys, no inferred replay), and
  trial/grace/paid-period extensions carry no idempotency key —
  repeating one extends again; adding keys there is a contract +
  migration change, flagged rather than improvised.

## Audit

`subscription.default_changed`, `subscription.default_assigned`, and
`subscription.default_assignment_failed` record who/what/when; the default
config also keeps structured change history (old/new plan and version,
actor, reason, time). Config and history tables are platform/system-only under RLS — no
tenant leg.
