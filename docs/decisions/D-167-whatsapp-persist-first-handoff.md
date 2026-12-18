# D-167 — WhatsApp ordering is persist-first; staff-confirm-first is superseded

**Status:** Owner ruling captured 2026-12-17 (MVP-22/OB-12 reconciliation);
persist-first handoff is the shipped behaviour (see also D-138 message
composition).

## Decision

- A WhatsApp order is **persisted first**: the order is created in
  Dastarkhwan through the normal ordering path (validation, pricing,
  snapshots, anti-spam), and only then is the customer handed off to
  WhatsApp with the composed message referencing that saved order.
- Any spec requiring staff to confirm in WhatsApp **before** the order
  exists (staff-confirm-first) is superseded and must not be built. Staff
  confirmation happens on the persisted order through the normal order
  workflow.
- WhatsApp is a handoff channel, not a second ordering system: no order
  exists only in a chat thread, and no pricing or availability truth is
  decided inside WhatsApp.
- Tenant alerts remain in-portal inbox + manual WhatsApp share; automated
  WhatsApp sending stays deferred until the owner rules otherwise.

## Consequences

Order counts, receipts, kitchen flow and reporting include WhatsApp orders
exactly like other channels, because the order row exists before the
handoff. Reversing the order of persistence and handoff requires a new
owner ruling superseding this record.
