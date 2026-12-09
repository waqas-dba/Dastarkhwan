# D-117 — Carried register items (Deep Review 2026-12-09, Round D)

Status: Implemented / dispositioned in the 2026-12-09 fix program. Source: `Dastarkhwan-Deep-Review-2026-12-09.md` §D/§H item 12.

## R-25 — FIXED here

Four bare `BeginTransactionAsync` sites in Subscription bypassed the EF execution strategy (the fifth register site, in `SubscriptionService.cs`, was already inside `ExecuteWithAdvisoryLockAsync`'s strategy wrap). Fixed sites, each now inside `Database.CreateExecutionStrategy().ExecuteAsync(...)`, following the house pattern:

- `SubscriptionLifecycleOperations.cs` — sweep preparation transaction and per-row transaction (the per-row loop's single `continue` became `return` inside the delegate; semantics preserved).
- `SubscriptionPaymentOperations.cs` — `VerifyPaymentAsync`.
- `SubscriptionPaymentRecorder.cs` — `RecordCashPaymentAsync`.

Early returns, concurrency/unique-violation handling, post-commit logging and the D-101 entitlement-change signal points are preserved. Note: Subscription's DbContext does not currently enable `EnableRetryOnFailure`, so with today's default non-retrying strategy this is behaviour-identical; it removes the breakage that would occur if a retrying strategy is ever configured — exactly the register's concern.

## Items verified still open on master d2e7ec6 but SKIPPED here — already fixed in the local Round 7 stack

Each item below was verified open on master (evidence in the Round D slice report), but is already implemented in the unpushed Round 7 worktree (`Dastarkhwan-cat`, D-109…D-113). Re-implementing them here would create duplicate, conflicting implementations when Round 7 lands, so this program deliberately did not duplicate them. **They are not fixed on master until Round 7 is pushed** — that push remains the closing act for these items:

| Item | Round 7 record |
|---|---|
| DATA-04 / R-26 (Catalog import name-matching batching) | D-113 |
| R-10 (Tenant dead-letter operator tests) | D-109 |
| R-11 (validator/renderer dedicated tests) | D-109 |
| R-23 (Identity dead-letter operator methods) | D-109 |
| R-14 (Access members POST envelope) | D-110 |
| R-22 (Subscription options validation) | D-111 |
| R-16 (Web email-sender `RemoveAll`) | D-112 |
| R-17 (onboarding constructor injection) | D-112 |

Round 6 (records integrity) addresses none of these items.

Verification: full-solution build 0/0; local test execution environmentally blocked (testhost timeout); CI is the executed verdict.
