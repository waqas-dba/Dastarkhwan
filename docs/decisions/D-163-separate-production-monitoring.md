# D-163 — Separate production monitoring service

**Status:** Binding owner decision, 2026-12-16 (recorded 2026-12-17, E-16). Owner approved recording in the E-16 documentation truth reset; wording reconstructed from the owner's directives — owner spot-check invited.

## Decision

- Monitoring is independent of the main API: modular monolith + worker, separate database, email-only alerts. No Redis/Kafka/Grafana/Prometheus/paid services.
- Covers availability, grouped errors, DB health, backup verification/restore-test status, disk/memory/CPU, SSL, incidents, heartbeat. Unknown never shows as healthy. No secrets or PII in events or emails.
- Status at recording: MVP built locally only, not pushed, no GitHub repo. Repo/hosting/SMTP/production URLs/backup wiring/first restore test are the owner's.
