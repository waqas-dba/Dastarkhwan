# Round-close docs freshness checklist (CTO-12)

Run at every round close, in the same round as the code — docs lagging
a day behind heads is the defect this closes. Content ownership stays
with the chosen docs vehicle (E-16/OB-12); this is only the process.

- [ ] `current-state.md` snapshot: BE head + FE head + date updated, or
      staleness banner re-dated with the reason.
- [ ] Backlog row(s): status + evidence SHA/CI verdict per task ID.
- [ ] Decision records: new D-record for any ruling made; superseded
      records bannered, index updated.
- [ ] Report to owner names both heads and explicitly supersedes the
      previous pull instructions.
- [ ] Workflow-file changes listed as web-editor landing steps (they
      cannot be pushed by tooling); local copies byte-identical.
- [ ] FE `AGENTS.md` still true (stack/verify/contract rules).
