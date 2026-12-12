# STALE — do not use as an API contract (audit E-14, 2026-12-12)

The Postman collection/environment in this repo root and this folder
predate several contract changes and are kept only as historical record:

- Login/refresh responses no longer contain a refresh token (cookie-only, A-01).
- Urdu fields are removed everywhere (D-151); manual-transfer payment is gone (D-149).
- COD collection lives under `/payments/cod/...`; generic delivery payment
  recording is refused.
- Public order placement requires `expectedTotal`.

The living HTTP contract evidence is `Dastarkhwan.WebHttp.Tests` plus the
module Contracts projects. Regenerate a collection from those if one is
needed; do not hand-patch this one back to life.
