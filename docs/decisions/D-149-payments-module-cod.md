# D-149 — Payments module (COD only); no online payment anywhere

**Status:** Implemented 2026-12-12 (audit Round 2, owner decision 09:42 PKT).
Supersedes the "no separate Payments module / gateway later" parts of
D-029(d) and D-037(e), and every "online payment activates automatically"
promise in code and docs. Those entries remain as history; this decision
controls.

## Decision

1. **No online payment anywhere** — not for customer orders, not for
   subscriptions. No gateway, no card, no wallet checkout is built or
   promised. `PaymentSource.Gateway` and `OrderPaymentMethod.BankTransferManual`
   / `OrderPaymentIntent.ManualTransfer` survive only as historical stored
   values so old rows stay readable; no code path creates them.
2. **Order payment is cash on delivery (COD), only on delivery orders.**
   Takeaway / walk-in / dine-in settle cash at the counter under the
   existing Orders model. A new module `CoreKit.Payments` (+ Contracts +
   Tests, schema `payments`) owns the COD lifecycle:
   `Pending → Collected | Failed | Cancelled`, failed may later collect.
   - `GET /payments/cod`, `GET /payments/cod/orders/{orderId}`,
     `POST /payments/cod/orders/{orderId}/ensure|collect|fail`.
   - View/ensure/list require `orders.view`; collect/fail require
     `payments.confirm`, re-checked fresh in the service.
   - Collect is idempotent on a client key, must equal the outstanding
     amount exactly (no partial/over collection), and is refused for
     non-delivery, cancelled/rejected, already-collected (different key)
     and zero-outstanding orders.
   - **Single money ledger:** Payments owns lifecycle/history/audit; the
     cash row is appended exactly once in Orders `ORD_OrderPayments`
     through the `IPaymentsOrderPort` contract (key prefixed `cod:`).
     Payments keeps no second independent ledger, so the two can never
     disagree about money. A crash between ledger append and lifecycle
     mark heals on retry (Orders replays the same key).
   - Delivery placement ensures the COD row post-commit (failure logged,
     never fails placement; heals on replay/ensure/collect). Order
     cancel/reject voids Pending/Failed COD. A delivery order cannot
     complete before COD is collected (`orders.cod_not_collected`).
   - Generic Orders payment recording refuses delivery orders
     (`orders.cod_collection_required`) and any non-cash method.
   - Tenant isolation: query filters + forced RLS `tenant_isolation`
     policies on all three tables, app-role grants, audit rows retained
     on tenant purge while COD rows are deleted.
3. **Subscription billing stays in Subscription** because it is cleanly
   separable: platform→tenant manual billing (invoices, tenant-submitted
   manual transfer/cash proof, admin verification, plan activation) shares
   no ledger, lifecycle or actor with tenant→customer COD. The shared
   discipline is only "manual money, exact amount, idempotent reference".
   Merging them would couple plan activation to order fulfilment for no
   benefit. Tenant deletion retains subscription invoices/payments/audit
   as financial records (basis: tax/audit retention); alerts/overrides are
   purged, and the subscription row itself is deleted only when no billing
   history exists.
4. **Branch manual-transfer toggle removed.** `ManualTransferEnabled` is
   gone from branch DTOs/requests/public payment methods and the database
   column is dropped. Historical orders keep their stored intent/method.
   Refund recording for a historical bank-transfer payment remains
   possible through the refund path (it records money returned, it does
   not create a new online/manual payment channel).
5. **Login persistence / logout window (A-14):** refresh is a persistent
   rotating HttpOnly cookie (14-day sliding token, 90-day family cap, reuse
   detection); the refresh token is cookie-only and never in JSON (A-01).
   Logout revokes the refresh family; an already-issued access token
   remains valid for its short 15-minute life — accepted, documented
   window (stateless JWT trade-off), platform tokens are additionally
   revocable server-side (A-07).
6. **MFA enrollment sequencing (A-04):** beginning platform MFA enrollment
   requires an authenticated platform session (or an admin-issued
   enrollment token). A sole administrator enrolls through the session
   path while MFA is optional, before `RequireMfa` is switched on; in
   required mode another admin issues the token. Password alone never
   begins enrollment.

## Migrations

Payments initial migration is last in apply order (after Orders) and
backfills COD rows from existing delivery orders: net-paid → Collected,
cancelled/rejected unpaid → Cancelled, otherwise Pending. See
`scripts/migrate.sh` and DEPLOYMENT.md for the nine-context order.
