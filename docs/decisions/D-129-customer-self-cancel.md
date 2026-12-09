# D-129 — Customer self-service order cancellation (A-11)

- **Status:** Implemented (A build program Round 1, 2026-12-09). Owner
  authorization: Waqas, 2026-12-09 12:56 PKT — "do it" (build all 11
  category-A items of `Dastarkhwan-Missing-Functionalities-Review-2026-12-09.md`).
- **Baseline:** `0f3bd5b` (B fix program final head, CI #449 green).
  Closes A-11 of the Missing-Functionalities review (PRD §4). Format
  follows D-118..D-128.

1. **Window.** A customer may cancel their own order on the public
   plane — `POST /s/{slug}/orders/{orderNumber}/cancel`, phone in the
   body — **only from `PendingConfirmation`**: the window before staff
   confirmation, where cancelling strands no kitchen work, no rider
   and no bill. From `Confirmed` onward cancellation remains
   staff-only. No channel restriction: a staff-entered (counter /
   WhatsApp) order is reachable by the same number+phone credential
   and can be customer-cancelled while pending — the customer is the
   order's owner in all channels (recorded default; a website-only
   restriction is a one-condition change if the owner rules otherwise).
2. **Refund gate.** The D-115 gate applies unchanged: a pending order
   with collected, unrefunded money answers `orders.refund_required`
   (409) and stays staff-handled — staff record the refund via
   `POST /orders/{id}/payments/refund`, then cancel (verified
   reachable: payment recording does not require confirmation). The
   public plane never records refunds or payments.
3. **Failure vocabulary.** Lookup failures are the status plane's one
   identical `orders.not_found` (404, "The order was not found.") —
   unknown store, unknown number, phone mismatch and un-normalizable
   phone are indistinguishable, and the endpoint is a discipline clone
   of the status-lookup handler (anonymous, `store.public` rate limit,
   no-store, body read by hand under the 4 KB cap, malformed body ≡
   not-found). A *found* order that is no longer pending answers
   `orders.invalid_transition` (409) and a paid one
   `orders.refund_required`: the caller holds the number+phone
   credential and the status lookup already reveals the order's state
   to that credential, so these answers disclose nothing and keep the
   surface usable.
4. **Writes.** The cancel writes the standard history row with
   `ActorKind = Customer` (the enum value's first use; `ActorUserId`
   null) and stages the same `OrderCancelled` staff notification as a
   staff cancel, in the same transaction. On the B-05 history shape
   the row is a `Kind = Status` row (the status-transition value of
   the discriminator), with the fulfillment from/to columns null. The
   service performs the writes beside `TransitionAsync` rather than
   through it, because `TransitionAsync` is permission-guarded staff
   machinery with a hard-coded staff actor; the transition table and
   the refund gate it enforces are shared, not forked — the table
   remains the single definition of legal moves.
5. **Dine-in exclusion.** Session orders (`TableSessionId` set)
   answer `orders.invalid_transition`: a session order is one line of
   a running bill staff manage, and a public cancel would corrupt the
   bill's bookkeeping expectations. The session/staff path owns them.
6. **Reason.** Optional (the transition table requires none from
   `PendingConfirmation`), trimmed, capped at 500 chars when supplied
   (the history column's limit) — over-length answers
   `orders.validation` (400).
7. **Race.** The order is loaded tracked and its concurrency stamp
   rotated on save; a competing write that wins the race surfaces as
   `DbUpdateConcurrencyException`, on which the service re-reads the
   status: no longer pending → `orders.invalid_transition` (staff
   confirmed it — the honest answer), otherwise
   `orders.concurrency_conflict`.
8. **Tenant suspension.** No tenant-status check is added to the
   public method: a suspended/non-servable tenant's store does not
   resolve publicly in the first place — verified against the landed
   `IStorePublicLookup` (`StoreResolver.ResolvePublicStoreAsync`
   returns null for a non-Active tenant, an unwired checker, or a
   throwing checker; the ST-09 hidden-store discipline), so step 1
   already collapses suspension to `orders.not_found`.
9. **Deliberately not built.** No cancel from `Confirmed` or later,
   no public refund, no idempotency key (a repeat cancel answers
   `orders.invalid_transition` — the operation is naturally
   idempotent in effect), no customer notification of the cancel (the
   customer performed it; staff are notified via the inbox). No new
   permission, table, column, or error code; no migration; RLS total
   unchanged (49).

## Verification

- `CoreKit.Orders.Tests/OrdersPublicCancelTests.cs` — 8 facts: happy
  path + projection parity with the status lookup; history row
  (Customer actor, reason) + staged `OrderCancelled` notification;
  too-late answers (confirmed / double-cancel / completed); the
  paid-pending refund gate and its release after a staff refund; the
  four-way identical `orders.not_found` oracle; phone-spelling parity;
  the dine-in exclusion with the running bill unchanged; reason
  length guard + the staff-cancel `ActorKind = Staff` regression pin.
- `Dastarkhwan.WebHttp.Tests/OrdersHttpTests.cs` — +2 facts: the
  cancel route is anonymous and oracle-free including malformed and
  oversized bodies; the route exists only as POST with the phone in
  the body. (The fixture cannot seed a sellable branch, so the HTTP
  end-to-end success leg is proven at the service layer instead —
  the same split the suite already records for public placement.)
