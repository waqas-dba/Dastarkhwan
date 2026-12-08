# Security Review Report

Source: manual review of ~1/3 of the 39k-line codebase (all non-test code), prioritizing highest-risk areas: authentication, tenant/access enforcement, subscription payments, background workers, CSV import/export, public storefront. Findings are either confirmed in code or marked "verify".

## Fix first

- [ ] **1. Platform MFA enrollment takeover.** `PlatformAuthService.BeginMfaEnrollmentAsync` only requires password + platform membership while `PlatformTotpEnabled` is false (also the state right after `ResetMfaAsync`). Anyone holding a platform admin's password can enroll their own authenticator or overwrite the pending secret and obtain a platform token. Enrollment should require an admin-issued one-time enrollment token or an existing platform session.
- [ ] **2. Tenant can end up with no trial and never get one.** `OnboardingBusinessService.CreateBusinessAsync` starts the trial only when `AlreadyExisted` is false. Flow isn't atomic; `TryStartTrialAsync` swallows all exceptions. If the first call creates the tenant then fails/aborts, retry returns `AlreadyExisted=true` and skips the trial permanently. Make trial start idempotent ("ensure subscription exists") on both paths, or add a reconcile job for tenants without a subscription.
- [ ] **3. Subscription lifecycle worker backoff inverted.** Comment says a full batch loops immediately, but code waits 1 min after any non-empty pass and only 30s after an empty one. Backlog drains ~200 records/min; month-start renewal rush can delay grace/suspension transitions by tens of minutes.
- [ ] **4. Mobile numbers and emails can be squatted.** `RegistrationService` enforces mobile uniqueness without verifying the number. Attacker can pre-register a victim's mobile (a login identifier); victim's real signup returns "success" silently with no email and no error. With `RevealMobileConflict` on, it becomes an enumeration oracle. SMS OTP is the norm in Pakistan.
- [ ] **5. CSV import/export break on Urdu content in Excel.**
  - Exporter writes UTF-8 without BOM → Excel shows Urdu names as mojibake.
  - Importer never strips BOM. Excel "CSV UTF-8" adds one → first header becomes `\uFEFFSection`; sections silently ignored or whole file fails with `import_unreadable` if Name is first column.
- [ ] **6. IP-based rate limits punish legitimate shared-IP users.** Storefront 60/min/IP, QR stricter, identity auth per IP+path. Diners on restaurant Wi-Fi and mobile-carrier CGNAT users (common in Pakistan) share one IP. Busy table-QR venue can lock out its own guests; storefront has no response caching (STR-NFR-004), so every scan hits the DB.
- [ ] **7. Platform admin actions have no persisted audit trail.** `PlatformAuthService` has no `IIdentityAuditRecorder`; MFA enrollment, MFA reset, TOTP lockouts exist only as log lines. `/platform` request audit middleware also logs to `ILogger` only. Highest-privilege surface should write to the audit table.

## Smaller correctness bugs

- [ ] **Price parsing:** `ParsePrice` uses `NumberStyles.Number`, so quoted `"12,50"` parses as 1250. No upper bound or scale check at staging. Out-of-range price fails only at confirm with generic "rolled back" message not naming the row (verify Catalog price column precision).
- [ ] **Export/import round trip:** `NeutralizeSpreadsheetFormula` prefixes `'` to names starting with `+`, `-`, `=`, `@` (e.g. "+Extra Cheese"). Import doesn't strip it → name matching fails, duplicates appear.
- [ ] **Export performance:** `BuildExportAsync` calls `variants.FirstOrDefault` inside items × variant-names loop. Group variants by product first.
- [ ] **Variant detection on import:** any numeric cell in an unknown column (Calories, Stock, SKU) becomes a variant candidate.
- [ ] **Payment date:** `SubmitPaymentAsync` — `PaidAtUtc` with `Kind=Unspecified` goes through `ToUniversalTime()`, assuming server-local time. No sanity bounds; future or years-old dates accepted.
- [ ] **Payment reference check:** `x.Reference.ToUpper() == …` compiles to `upper()` in SQL. Verify migration's unique index is on `upper(Reference)`; otherwise sequential scan and concurrent case-variant submissions not arbitrated.
- [ ] **Latent retry traps:** Identity, Access, Tenant already expose `EnableRetryOnFailure`. If enabled elsewhere, `ConfirmImportAsync` would double-count `applied`/`skipped` and keep stale tracked state across retries. Direct `BeginTransactionAsync` calls (e.g. `VerifyPaymentAsync`) would throw.
- [ ] **Email delivery:** reset/verification emails go through in-memory queue. Lost on restart, no retry after SMTP failure, silently dropped when queue full. Endpoints always answer "success" → no user feedback.
- [ ] **Password change:** `ChangePasswordAsync` limits only per IP; wrong current passwords don't count toward lockout. Stolen access token can brute-force the password.

## Scale-out and architecture

- [ ] **Per-process state:** rate limiters, `LoginRiskGate` counters, SecurityVersion/IsActive cache, reset cooldown, background queue are all in-memory. With N instances, limits become ~N× and password change/deactivation takes effect only on the handling instance until cache expires. Access cache has cross-instance mechanism; Identity cache doesn't.
- [ ] **JWT key handling:** one HS256 key, no rotation overlap. Public and platform audiences share it; password-reset MACs and legacy TOTP encryption derived from it. One leak has wide blast radius; rotation logs everyone out. TOTP ciphertext not bound to user id (AES-GCM has no AAD).
- [ ] **Row-level security:** RLS off by default (warns; only fails closed if `RequireInProduction` set). Uses session-level `set_config` on bare connections — verify with pooling mode, especially PgBouncer transaction mode. 85 `IgnoreQueryFilters` calls; Subscription ones read are permission-guarded, but each of the rest needs the same check.
- [ ] **Outbox:** delivery at-least-once and unordered; batch lease vs delivery timeout not checked here. Dead letters only log — no alerting or replay.
- [ ] **Sessions:** logout doesn't invalidate the access token (lives up to 120 min). Platform tokens have no logout path.
- [ ] **CORS:** `Cors:AllowedOrigins` is a static list — won't work for per-tenant custom domains without redeploying.
- [ ] **Login timing:** timing differs between unknown/locked/wrong-password paths by a few DB round trips. Minor against PBKDF2 cost.

## Capability gaps

- [ ] Payments are manual only: no proof-of-payment attachment, no segregation of duties (same person can submit as tenant owner and approve as operator), no reminders.
- [ ] Mobile validation is Pakistan-only (+92 3xx).
- [ ] One tenant per owner; trial farming with disposable emails unchecked.
- [ ] Password policy is length only; no breached-password blocklist.
- [ ] `Store` accepts `http://` URLs for logo, cover and website.
- [ ] `ImageUrl` validator in Catalog not verified.

## Not covered

Not reviewed: `Store` tables/branches/hours/resolver and the entitlement gate; Catalog variants/publishing/resolver; Tenant membership/settings/outbox; Subscription plan and lifecycle operations; Access maintenance/bootstrap; email senders; Contracts projects. Tests excluded from the file, so coverage can't be judged. Items 1, 2 and 4 above are the ones needing a regression test.
