# D-173 — Printing module extraction: CoreKit.Printing owns branch print policy + print documents

**Status:** Owner-approved 2026-12-20, reversing D-172's "no new
module" leg only. Full text lives in root `decisions.md` (D-173);
this file is the one-file index entry. Implemented on BE `c6ebb69` /
FE `a19d2ec` baselines; landed at BE `32d6ecb` / FE `e67931c`.

## Decision (summary; root text governs)

- Separate backend module `CoreKit.Printing` (+ Contracts) owns
  branch print policy (`printing.PRN_BranchPrintSettings`, no row =
  defaults) and the receipt/kitchen print document contract.
- Endpoints: `GET|PUT /printing/branches/{branchId}/settings`
  (read `store.view|orders.view|kitchen.view`, write fresh
  `store.manage|branches.manage`, own-branch), receipt document
  (`orders.view`), kitchen document (`kitchen.view|orders.view`).
  Kitchen DTO structurally carries no phone/address/money; customer
  DTO no prep-notes/discount-reason. Foreign order/branch ≡ 404.
- No new permission or entitlement; printing is not plan-gated.
- **Migration sequence (owner-applied, load-bearing order):**
  Printing `20261220063417_InitialPrintingModule` FIRST, then Store
  `20261220063520_RemoveBranchPrintSettingsColumns`.
  `20261219181624_AddBranchPrintSettings` is superseded — never
  apply it alone. Policied tables 75 → 77 across ten schemas.
- Browser printing only (D-172 rules stand); physical bench test
  pending; production remains NOT READY on the recorded owner gates.
