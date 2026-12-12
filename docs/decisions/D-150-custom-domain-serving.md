# D-150 — Custom-domain serving (MVP)

**Status:** Implemented 2026-12-12 (audit Round 2). Extends D-141
(registration/verification) with serving.

## Decision

- A verified, Active, primary custom domain serves its store:
  `GET /domains/current` resolves the presented host to `{ slug }`;
  `GET /domains/current/storefront` returns the public profile by host;
  `GET /domains/resolve?host=` is retained. The FE then uses existing
  slug-addressed menu/order routes.
- Every failure — unknown, unverified, non-primary, suspended/closed/
  private store, inactive tenant, missing entitlement, platform host —
  returns the identical 404. No oracle.
- Serving and domain create/verify/set-primary require the Boolean
  entitlement `store.custom_domain`. Existing plans do not carry it until
  the feature is added to plans (launch data); until then domains fail
  closed. This is deliberate, not a bug.
- Abuse bounds (operational, owner-adjustable): at most **5 domains per
  store**; a Pending domain expires after **7 days** (pruned lazily,
  `pendingExpiresAtUtc` on the DTO). Platform hosts (`localhost`,
  `dastarkhwan.pk` and subdomains, plus deployment `Platform:Hosts`) can
  never be registered.
- Spoof safety: the host is taken from the request after forwarded-headers
  processing; only configured `ForwardedHeaders:KnownProxies` are trusted
  (garbage entries fail startup; configuring any clears loopback
  defaults). Platform routes stay host-gated separately and intact.
