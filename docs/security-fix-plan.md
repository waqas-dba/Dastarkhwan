# Security Fix Plan (Multi-Phase)

## Phase 1 — Catalog CSV correctness (done)
- [x] UTF-8 BOM on export; strip BOM on import
- [x] ParsePrice: drop NumberStyles.Number thousands separator
- [x] Strip formula-neutralization quote on import
- [x] Variant detection deny-list for non-variant numeric columns
- [x] Export: group variants by product

## Phase 2 — Platform auth & MFA (highest risk)
- [ ] Enrollment requires admin-issued one-time token or existing platform session (not password alone)
- [ ] Persisted audit trail for MFA enroll/reset/lockout + /platform request audit
- [ ] Platform tokens get a logout path

## Phase 3 — Onboarding & subscription lifecycle
- [ ] Trial start idempotent ("ensure subscription exists") on both paths + reconcile job
- [ ] SubscriptionLifecycleWorker backoff corrected (empty pass waits longer than full pass)
- [ ] Mobile/email squatting closed (SMS OTP verification before uniqueness counts)

## Phase 4 — Import/export & payments
- [ ] CSV import strips BOM (done), round-trips formula prefix (done)
- [ ] Payment date: fix Kind=Unspecified ToUniversalTime; add sanity bounds
- [ ] Verify migration unique index on upper(Reference)
- [ ] ConfirmImportAsync retry-safety (idempotent applied/skipped, no stale tracked state)
- [ ] Email delivery: durable queue with retry + user feedback

## Phase 5 — Scale-out & architecture
- [ ] Per-process state (rate limiters, LoginRiskGate, caches, queue) → distributed
- [ ] JWT key rotation overlap; separate audiences/keys; bind TOTP ciphertext to user id (AAD)
- [ ] RLS: default-on in prod, verify pooling mode, audit 85 IgnoreQueryFilters
- [ ] Outbox: ordering/lease checks, dead-letter alerting + replay
- [ ] Logout invalidates access token; platform logout path
- [ ] CORS per-tenant domains

## Phase 6 — Capability gaps
- [ ] Payments: proof-of-payment, segregation of duties, reminders
- [ ] Mobile validation beyond Pakistan
- [ ] One-tenant-per-owner / trial-farming controls
- [ ] Breached-password blocklist
- [ ] Store http:// URL rejection; verify Catalog ImageUrl validator

## Client-side CSV
- Move CSV/Excel preprocessing to client; remove server-side import processing endpoints (separate task).
