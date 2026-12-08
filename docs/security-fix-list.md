# Dastarkhwan — Consolidated Security & Reliability Fix List

Consolidates both manual review rounds (~1/3 of the 39k-line codebase, non-test code, highest-risk areas first: auth, tokens, tenant resolution, web pipeline, onboarding, storefront, subscription lifecycle, Access bootstrap, email senders, Store).

Each item is either **confirmed in code** (with file/line reference) or marked **[verify]**. Status tags:

- `[ ]` Open — not yet fixed
- `[x]` Fixed in the working tree (see `git diff`)
- `[?]` Verify against migrations/schema before scheduling

Priority follows the agreed MVP split:

| Tag | Meaning |
|-----|---------|
| **P0** | Security control that must exist before production |
| **P1** | Architectural foundation that should support future growth |
| **P2** | Advanced infrastructure — introduce only when there is a real operational requirement |
| **Cond.** | Implement only when the triggering condition is met (e.g. custom domains) |

---

## Phase A — Fix first: do before production (P0 security controls)

### A-1. Platform MFA enrollment can be taken over with just the password — P0

`PlatformAuthService.BeginMfaEnrollmentAsync` authenticates with password + platform membership and, while `PlatformTotpEnabled` is false, generates a TOTP secret, stores it, and returns the enrollment QR URI. That is also the state right after `ResetMfaAsync`. Anyone holding a platform admin's password can enroll their own authenticator, or overwrite the legitimate admin's pending secret, and obtain a platform token.

- Confirmed: `CoreKit.Identity/Services/PlatformAuthService.cs:62-79` — enrollment requires only password + membership; no enrollment token or existing platform session gate.
- The seeded first admin (`AccessBootstrap.BootstrapInitialPlatformAdminAsync`, `CoreKit.Access/Services/AccessBootstrap.cs:48-122`) sits in this window on day one — anyone with the configured bootstrap password can enroll before the real admin.
- Fix: enrollment must require an admin-issued, single-use, short-lived enrollment token bound to the administrator, OR an existing authenticated platform session. Consume the token on confirm; do not activate MFA merely because the QR was generated. Store recovery-code hashes only.

### A-2. Platform admin actions have no persisted audit trail — P0 ✅ FIXED

`PlatformAuthService` injected `IIdentityAuditRecorder` as optional (`= null`), so MFA enrollment/reset/lockout and TOTP lockouts were only persisted when a host explicitly wired a recorder. `IIdentityAuditRecorder` was already registered in DI (`ServiceCollectionExtensions.cs:208`) with the real `IdentityAuditRecorder`, and the audit event types already existed (`IdentityAuditEventTypes.cs:42-45`) — the calls were just guarded by null checks.

- Confirmed: `CoreKit.Identity/Services/PlatformAuthService.cs:36,59` (`_audit` optional); audit calls guarded at `:74,:87,:144,:277`.
- Fix applied: made `IIdentityAuditRecorder` a required constructor parameter (removed `?` and `= null`); removed all four `if (_audit is not null)` guards so the registered recorder always writes to the audit table. `IMemoryCache` remains optional but is now positioned after the required `audit` parameter (C# requires optional params after required ones).
- DI impact: none needed — `IIdentityAuditRecorder` was already registered at `ServiceCollectionExtensions.cs:208`; `IMemoryCache` at line 195.
- Test impact: `PlatformTotpSecurityTests.CreatePlatformAuthService()` now passes a `StubAuditRecorder` as the 14th argument and `null` for `cache` as the 15th.
- Verified: `dotnet build CoreKit.Identity` — 0 warnings, 0 errors. `dotnet test CoreKit.Identity.Tests` — 216 passed, 0 failed.

### A-3. Platform tokens need a logout path — P0 ✅ FIXED

Platform access tokens (JWT, `platform` audience, 10 min default lifetime capped at 30) had no revocation path. A stolen platform token remained valid until expiry.

- Confirmed: `CoreKit.Identity/Services/PlatformAuthService.cs:164-169` — `IssuePlatformToken` issues a standalone JWT with no revocation. No `/platform/logout` endpoint existed.
- Fix applied:
  - Created `CoreKit.Identity/Services/PlatformTokenRevocation.cs` — JTI-based blocklist in `IMemoryCache`, TTL = remaining token lifetime.
  - Registered as singleton DI (`ServiceCollectionExtensions.cs:196`).
  - Modified `ConfigureJwtBearer` (`ServiceCollectionExtensions.cs:367-378`) to check JTI revocation for `PlatformBearer` audience tokens in `OnTokenValidated`.
  - Added `RevokePlatformTokenAsync` to `PlatformAuthService` and `IPlatformAuthService` — extracts JTI + exp from the current token, blocklists it, audits `PlatformTokenRevoked`.
  - Added `PlatformTokenRevoked` audit event type (`IdentityAuditEventTypes.cs:47`).
  - Added `POST /platform/auth/logout` endpoint (`IdentityEndpointExtensions.cs:44`) — requires authorization (valid platform bearer token).
- Verified: `dotnet test CoreKit.Identity.Tests` — 216 passed, 0 failed. `Dastarkhwan.Integration.Tests` and `Dastarkhwan.WebHttp.Tests` — build clean.

### A-4. JWT key rotation required before production — P0

One HS256 key with no rotation overlap; public and platform audiences share it; password-reset MACs and legacy TOTP encryption are derived from it. One leak has a wide blast radius; rotating logs everyone out. TOTP ciphertext is not bound to the user id (AES-GCM with no AAD).

- Fix: implement a signing key ring with a `kid` in JWT headers, one active signing key, previous verification keys retained temporarily, explicit activation/retirement, secure storage outside source control, and an emergency key-compromise procedure. Rotate the TOTP/legacy encryption key separately and bind ciphertext to the user id (AAD). Preserve the existing security-version-based revocation (key rotation must not reset security versions or silently restore revoked sessions).

### A-5. Outbox dead-letter alerting (production readiness) — P0

Outbox delivery is at-least-once and unordered; dead letters only log, with no alerting or replay. Alerting must not depend on the failed outbox itself.

- Fix: bounded retries with backoff, persistent failure status + error details, dead-letter visibility, structured logging, a lightweight metrics endpoint (pending/failed/dead-letter counts), and an operational alert (email/webhook) when failures exceed thresholds, plus a safe manual retry mechanism.

### A-6. IP-based rate limiting — basic now, distributed later — P0 (basic) / P1 (distributed)

Storefront 60/min/IP, QR stricter, identity auth per IP+path. Diners on restaurant Wi-Fi and mobile-carrier CGNAT users share one IP; a busy table-QR venue can lock out its own guests. IP alone is not a reliable user identity.

- Fix: use ASP.NET Core built-in rate limiting with multi-dimensional policies (login: IP + account; password reset: IP + account; refresh: user/session; platform login: IP + admin identity; tenant API: authenticated tenant/user; public storefront: IP with abuse protection). Avoid locking out entire offices/networks. Move counters to distributed storage only if/when multiple instances are deployed.

### A-7. Payment segregation — Required

Keep subscription payments (restaurant owners pay Dastarkhwan) separate from future customer order payments (customers pay restaurants). Never mix subscription invoices with restaurant customer invoices; separate references, statuses, audit records, authorization. Only authorized platform personnel approve subscription payment submissions; prevent duplicate references and unauthorized status changes; no card details or banking credentials stored.

- Confirmed: subscription payments live in `CoreKit.Subscription` (`SubscriptionPaymentOperations.SubmitPaymentAsync` / `VerifyPaymentAsync`); operator approval via `GuardPlatformAsync(SubscriptionPermissionNames.PlatformManage)` at `:144`; reference uniqueness via `IgnoreQueryFilters` at `:76` backed by a unique index (verify below).
- Fix: maintain the module boundary; do not introduce a separate Payments microservice/module for the MVP.

---

## Phase B — Fix first: correctness / data integrity (confirmed open)

### B-1. One bad row can stall all subscription renewals — P0 ✅ FIXED

`ProcessDueAsync` processed each due subscription in its own transaction but caught **only** `DbUpdateConcurrencyException`. Any other `DbUpdateException` (unique-key or check-constraint violation from `CreateInvoiceAsync`, etc.) aborted the whole sweep. Candidates are ordered deterministically by `CurrentPeriodEndsAtUtc`, so the same poison row headed every batch; every tenant behind it never renewed, expired, or got alerts.

- Confirmed: `CoreKit.Subscription/Services/SubscriptionLifecycleOperations.cs:88-233` — `catch (DbUpdateConcurrencyException)` only at `:225-232`; `CreateInvoiceAsync` called at `:186` inside the row transaction.
- Fix applied: added a `catch (DbUpdateException)` after the concurrency-specific catch (C# evaluates in order, so concurrency conflicts are still handled distinctly). The new handler rolls back the row transaction, clears the change tracker, logs with tenant/subscription context, and skips the row — other rows in the batch continue.
- Verified: `dotnet test CoreKit.Subscription.Tests` — 102 passed, 0 failed.

### B-2. Entitlement failures cached for 5 minutes (comment says the opposite) — P0 ✅ FIXED

`StoreEntitlementGate.GetEntitlementAsync` cached a `null` dto (reader failure/unavailable) for 5 minutes, so a Subscription outage denied features for 5 minutes and a tenant that just paid could stay locked out.

- Confirmed: `CoreKit.Store/Services/StoreEntitlementGate.cs:196-226` — exception set `dto = null`, then cached for 5 minutes; comment claimed "the next request retries fresh" which the code contradicted.
- Fix applied: only cache non-null (successful) resolutions. Failures (reader unwired, unavailable, throwing) are NOT cached — the next request retries fresh. Configured answers (Configured:false, zero limit, etc.) are legitimate plan state and are cached as usual. Updated the class-level doc and the catch-block comment accordingly.
- Verified: `dotnet test CoreKit.Store.Tests` — 275 passed, 0 failed.

### B-3. Unreviewed payments auto-expire even though the tenant paid — P0 ✅ FIXED

The sweep expired `PendingReview` payments after `PendingPaymentExpiryDays` (default 7) with no prior warning to operators. A tenant's real payment could sit unreviewed and the subscription would lapse.

- Confirmed: `CoreKit.Subscription/Services/SubscriptionLifecycleOperations.cs:30-33,62-66` — pending payments expired and audited `payment.expired`; no pre-expiry warning.
- Fix applied: added `PendingPaymentSlaWarningDays` option (default 2) to `SubscriptionOptions`. In `ProcessDueAsync`, payments within the SLA warning window (about to expire but not yet expired) get a `payment.sla_warning` audit entry, deduplicated by audit key so it's written once per payment, not every sweep. Operators see these in the audit trail and can review before expiry.
- Verified: `dotnet test CoreKit.Subscription.Tests` — 102 passed, 0 failed.

### B-4. Mobile numbers and emails can be squatted — P0 ✅ FIXED

`RegistrationService.RegisterAsync` enforced mobile uniqueness without verifying the number. With `RevealMobileConflict = false`, a duplicate mobile returned silent `Success()` — no account created, no verification email sent — so an attacker could pre-register a victim's mobile (a login identifier) and the victim's real signup would appear to succeed while nothing was created. With `RevealMobileConflict = true` it was an enumeration oracle.

- Confirmed: `CoreKit.Identity/Services/RegistrationService.cs:72-79` — duplicate mobile returned `Common.IdentityResult.Success()` when `RevealMobileConflict` was false, `Conflict` when true.
- Fix applied: duplicate mobile now returns `IdentityErrors.Validation(...)` by default (generic failure, registration clearly failed, no account created, no enumeration oracle) and `IdentityErrors.Conflict(...)` only when `RevealMobileConflict = true` (opt-in reveal). The password hash is still computed before the duplicate check, preserving timing equalization.
- Test updated: `PhoneIdentityTests.Register_WithDuplicatePhone_ByDefault_IsConcealed_AndCreatesNoAccount` now expects `Validation` failure instead of `Ok`.
- Verified: `dotnet test CoreKit.Identity.Tests` — 216 passed, 0 failed.

### B-5. Subscription lifecycle worker backoff is inverted — P0 ✅ FIXED

The comment said a full batch loops immediately; the code waited 1 minute after any non-empty pass but only 30s after an empty one. Empty polls were checked more often than partial batches — backwards from the intent. A month-start renewal rush could delay grace/suspension transitions by tens of minutes.

- Confirmed: `CoreKit.Subscription/Services/SubscriptionLifecycleWorker.cs:49-53` — `processed >= 200 → TimeSpan.Zero`; `processed > 0 → 1 minute`; `processed == 0 → 30s` (capped `MaxIdlePoll`).
- Fix applied: full batch loops immediately (`TimeSpan.Zero`); partial batch waits one `PollInterval` (1 minute); empty poll doubles the idle backoff from 30s up to `MaxIdlePoll` (5 minutes), resetting whenever work is found. The `idle` variable now persists across iterations instead of being re-initialized each loop.
- Verified: `dotnet build` — 0 warnings, 0 errors. `dotnet test CoreKit.Subscription.Tests` — 102 passed, 0 failed.

---

## Phase C — Correctness bugs (smaller)

### C-1. Payment reference `ToUpper()` in SQL — verify index on `upper(Reference)` — [verify]

`x.Reference.ToUpper() == …` compiles to `upper()` in SQL. Verify the migration's unique index is on `upper(Reference)`; otherwise it is a sequential scan and concurrent case-variant submissions are not arbitrated.

- Confirmed: `CoreKit.Subscription/Services/SubscriptionPaymentOperations.cs:76` and `:114-116`.
- [verify] Check the migration for `UX_SUB_ManualPayments_Method_Reference` on `upper(Method), upper(Reference)`.

### C-2. Latent retry traps — [verify]

`EnableRetryOnFailure` is exposed on Identity/Access/Tenant contexts. If enabled elsewhere, `ConfirmImportAsync` would double-count `applied`/`skipped` and keep stale tracked state across retries; direct `BeginTransactionAsync` calls (e.g. `VerifyPaymentAsync` at `SubscriptionPaymentOperations.cs:145`) would throw under a retrying execution strategy.

- Fix: audit retry-policy configuration; make `ConfirmImportAsync` idempotent (replay-safe applied/skipped, no stale tracked state); avoid direct `BeginTransactionAsync` where a retrying strategy is used, or wrap in an execution-strategy-compatible transaction.

### C-3. Email delivery via in-memory queue — P1

Reset and verification emails go through an in-memory queue: lost on restart, no retry after SMTP failure, silently dropped when full; endpoints always answer "success" so users get no feedback.

- Fix: durable outbox with retry + user feedback (ties to A-5 outbox alerting); do not answer "success" until the message is durably queued or sent.

### C-4. Password change limits only per IP; wrong current password not counted — P1

`ChangePasswordAsync` rate-limits per IP only, and wrong current passwords do not count toward lockout. A stolen access token can brute-force the password.

- Fix: count failed current-password attempts toward the account lockout counter; limit by user/session as well as IP.

### C-5. QR failures are silent — P1

`ResolveTableContextAsync` returns null on a throwing tenant-status check with no log; a database blip shows diners "invalid QR" with no trace.

- Confirmed: `CoreKit.Store/Services/StoreResolver.cs:224-228` — `catch (Exception) { return null; }` with no logging.
- Fix: log tenant-status check failures (Error) so DB blips are traceable; keep the fail-closed null response.

### C-6. Reset/verification tokens in URL query strings — P1

Tokens are delivered in query strings (`/reset-password?token=…`), leaking through proxy logs, browser history, and Referer headers.

- Fix: put the token in the URL fragment or exchange it via POST; send `Referrer-Policy: no-referrer` on those pages.

### C-7. Email sender weaknesses — P2

- `SmtpClient` is legacy (no implicit TLS on port 465); a new client per send; HTML-only bodies; no retry.
- Subjects English-only.
- `EmailOptions.BaseUrl` defaults to `http://localhost:5000` — verify the production check requires https and rejects localhost.

---

## Phase D — Scale-out & architecture

### D-1. Per-process state — P1

Rate limiters, `LoginRiskGate` counters, SecurityVersion/IsActive cache, reset cooldown, and the background queue are all in-memory. With N instances, limits become ~N× and a password change/deactivation takes effect only on the handling instance until cache expires. The Access cache has a cross-instance mechanism; the Identity cache does not.

- Fix: distribute shared counters/caches (rate limits, security version, is-active) or pin sticky sessions; document which state is per-instance vs shared.

### D-2. Row-level security — P1 / [verify]

RLS is off by default (warns; fails closed only if `RequireInProduction` set). Uses session-level `set_config` on bare connections — verify with your pooling mode, especially PgBouncer transaction mode. 85 `IgnoreQueryFilters` calls; Subscription ones read are permission-guarded, but each of the rest needs the same check.

- Fix: enable RLS by default in production; verify pooling compatibility; audit all 85 `IgnoreQueryFilters` call sites for permission guards.

### D-3. Sessions: logout does not invalidate access token — P1 (see A-3)

Access token lives up to 120 minutes; no invalidation on logout. See A-3 for the platform-token logout path.

### D-4. CORS static list — Cond.

`Cors:AllowedOrigins` is a static list; won't work for per-tenant custom domains without redeploying.

- Fix: static trusted origins are sufficient while all frontends share one origin. When tenant-specific storefronts/custom domains are introduced, resolve custom domains dynamically against a verified active domain registry (exact scheme/hostname/port, never trust the Origin header as tenant identity).

### D-5. Login timing — minor note

Timing differs between unknown/locked/wrong-password paths by a few DB round trips. Minor against PBKDF2 cost; accept unless a timing side channel becomes a concern.

---

## Phase E — Capability gaps / MVP decisions

### E-1. Payment segregation — Required MVP (see A-7)

Keep subscription and order-payment responsibilities separate; no shared references/statuses/audit; no card details stored.

### E-2. CORS per-tenant domains — Cond. (see D-4)

Static origins now; dynamic verified domains when custom domains are introduced.

### E-3. Outbox dead-letter alerting — Production readiness (see A-5)

Structured logs, failure tracking, basic alerts before production; metrics/dashboard later.

### E-4. Mobile validation beyond Pakistan — not MVP

Mobile validation is Pakistan-only (+92 3xx). Expand only when markets expand.

### E-5. One tenant per owner / trial farming — not MVP

One tenant per owner; trial farming with disposable emails unchecked. Add controls only if abuse appears.

### E-6. Removed from scope: breached-password blocklist

Not required for the MVP per project decision; length-only password policy stands for now.

### E-7. Store `http://` URLs — P2 / [verify]

`Store` accepts `http://` URLs for logo, cover, and website. `StoreService.cs` was modified (`+2/-1`) — confirm whether http is now rejected and require https.

- [verify] Check `CoreKit.Store/Services/StoreService.cs` diff for URL scheme validation.
- Fix: reject `http://` for logo/cover/website; require https.

### E-8. Catalog `ImageUrl` validator — [verify]

Not reviewed; verify the `ImageUrl` validator in Catalog.

---

## Already fixed in the working tree (do not re-open)

These appear in `git diff --stat` (8 files, 81 insertions / 35 deletions) and are marked done:

| Item | Fixed in |
|------|----------|
| CSV export BOM + import BOM strip (Urdu in Excel) | `CoreKit.Catalog/Services/CatalogService.ImportExport.cs` |
| `ParsePrice` `NumberStyles.Number` thousands separator | `CoreKit.Catalog/Services/CatalogService.ImportExport.cs` |
| Formula-neutralization quote round trip | `CoreKit.Catalog/Services/CatalogService.ImportExport.cs` |
| Variant detection deny-list for non-variant numeric columns | `CoreKit.Catalog/Services/CatalogService.ImportExport.cs` |
| Export performance — group variants by product | `CoreKit.Catalog/Services/CatalogService.ImportExport.cs` |
| Tenant can end up with no trial — trial start now idempotent on both paths | `Dastarkhwan.Integration/Onboarding/OnboardingBusinessService.cs:163-166,199-257` |
| Payment date `Kind=Unspecified` treated as UTC + sanity bounds | `CoreKit.Subscription/Services/SubscriptionPaymentOperations.cs:81-88` |
| Identity audit event types added (platform MFA) | `CoreKit.Identity/Constants/IdentityAuditEventTypes.cs:42-45` |
| Platform MFA audit recording wired (optional recorder) | `CoreKit.Identity/Services/PlatformAuthService.cs` |

## Progress summary

**9 fixes completed and verified** (all tests pass, all downstream projects build):

| # | Item | Source | Files changed | Tests |
|---|------|--------|---------------|-------|
| ✅ B-5 | Lifecycle backoff inversion | Original review | `SubscriptionLifecycleWorker.cs` | 102/102 |
| ✅ A-2 | Platform audit trail (required recorder) | Original review | `PlatformAuthService.cs`, `IdentityAuditEventTypes.cs`, `PlatformTotpSecurityTests.cs` | 216/216 |
| ✅ B-2 | Entitlement failures not cached | Original review | `StoreEntitlementGate.cs` | 275/275 |
| ✅ B-1 | Poison row catch per row | Original review | `SubscriptionLifecycleOperations.cs` | 102/102 |
| ✅ B-3 | SLA warning before payment expiry | Original review | `SubscriptionLifecycleOperations.cs`, `SubscriptionOptions.cs` | 102/102 |
| ✅ B-4 | Mobile squatting (no silent success) | Original review | `RegistrationService.cs`, `PhoneIdentityTests.cs` | 216/216 |
| ✅ A-3 | Platform token logout/revocation | Original review | `PlatformAuthService.cs`, `IPlatformAuthService.cs`, `PlatformTokenRevocation.cs` (new), `IdentityAuditEventTypes.cs`, `ServiceCollectionExtensions.cs`, `IdentityEndpointExtensions.cs`, `PlatformTotpSecurityTests.cs` | 216/216 |
| ✅ Platform ingress proxy fail-fast | Independent review | `ForwardedHeadersStartupCheck.cs` | Web builds clean, 10 WebHttp tests pass |
| ✅ IdentityAuditRecorder N-2 separate scope | Independent review | `IdentityAuditRecorder.cs`, `TestEnv.cs`, `AuthAuditTrailTests.cs` | 216/216 |

**3 P0 items remaining:**
| # | Item | Source | Complexity |
|---|------|--------|------------|
| A-1 | MFA enrollment token (enrollment token workflow + session gate) | Original review | High |
| A-4 | JWT key rotation (key ring, `kid`, overlapping verification) | Original review | High |
| C-1 | Reference index on `upper(Reference)` — [verify] | Original review | Low |

**Independent review items noted but lower priority:**
| Item | Source | Status |
|------|--------|--------|
| Custom CSV parser → CsvHelper | Independent review | P2 — `ParseCsvRecords` at `CatalogService.ImportExport.cs:759` |
| Stub files cleanup | Independent review | Low — intentional D-065 transition artifacts, clean on next git push |
| OpenTelemetry / Polly | Independent review | Operational readiness, post-MVP |

Downstream projects (`Dastarkhwan.Integration.Tests`, `Dastarkhwan.WebHttp.Tests`) build clean with all changes.

---

## Recommended execution order

1. **Week 1 (P0 security):** A-1 MFA enrollment token, A-2 persisted audit trail (wire required recorder), A-3 platform logout/token revocation, A-4 JWT key ring, B-1 poison-row sweep, B-2 entitlement cache failures, B-3 unreviewed-payment SLA alert, B-4 mobile squatting (no SMS OTP), B-5 lifecycle backoff.
2. **Week 2 (correctness):** C-1 reference index verify, C-2 retry traps, C-3 durable email outbox, C-4 password-change lockout, C-5 QR failure logging, C-6 token fragment/Referrer-Policy, C-7 email sender, E-7 store https URLs, E-8 Catalog ImageUrl verify.
3. **Week 3+ (scale-out / architecture):** A-6 basic rate limiting, D-1 distributed state, D-2 RLS default-on + pooling verify + IgnoreQueryFilters audit, D-4 CORS conditional, E-1/E-2/E-3 per MVP.
4. **Advanced (P2 / when operationally required):** distributed rate-limit counters, Prometheus/Grafana, outbox replay UI, mobile validation beyond Pakistan, trial-farming controls, breached-password blocklist.

Tests to add first (regression): A-1 enrollment takeover, B-2 tenant without trial (already fixed — add a lock test), B-4 mobile squatting.
