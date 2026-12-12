# D-151 — Urdu removed entirely (English only)

**Status:** Implemented 2026-12-12 (audit Round 2, owner decision).
Supersedes every hidden/preserved-Urdu posture.

## Decision

- `NameUrdu` / `DescriptionUrdu` / `ProductNameUrdu` are removed from
  Catalog and Orders entities, contracts, DTOs, requests, validators,
  import/export and seed/demo data. Migrations drop the Urdu columns.
- **Data loss is Urdu values only.** Nothing else is dropped by this
  decision. The drop is irreversible; take the pre-migration backup
  (F-12) if Urdu values must be archived first.
- Store locale `ur-PK` is removed; existing store rows are migrated to
  `en-PK`. `DefaultLocale` itself remains.
- Catalog CSV export no longer emits an `Urdu Name` column; import still
  recognizes the legacy header and ignores its values, so old exports do
  not break or turn into variant prices.
- Published-menu JSON snapshots written before removal still deserialize
  (unknown JSON properties are ignored); they republish without Urdu.
