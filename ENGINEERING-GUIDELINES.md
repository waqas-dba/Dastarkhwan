# Dastarkhwan / CoreKit — Engineering Instructions

## 1. Product scope

Build Dastarkhwan: restaurant/food-business SaaS for Pakistan/AJK — one tenant, one store, one or more branches; public storefront ordering (delivery/takeaway/dine-in table QR), tenant workspace, platform portal. Dine-in is built and binding (D-161 scan-and-order default); the old dine-in exclusion is superseded (2026-12-17 truth reset). No marketplace, no hotel vertical, no online payment anywhere (COD only, D-149). Parcel is not a current product surface.

Product requirements baseline: `product-requirements.md`. Binding decisions: root `decisions.md` + `docs/decisions/` (index README there). Current implementation truth: `current-state.md` Truth reset section.
## 2. Project source of truth

- `roadmap.md` — milestone order and completion criteria.
- `architecture.md` — target architecture and module boundaries.
- `current-state.md` — implementation status and supporting evidence.
- `decisions.md` — accepted decisions and open questions.
- `ai-tasks.md` — agent roles, task workflow, handovers, review templates, the mandatory nine-part task briefing and owner actions (§13), and the mandatory documentation, code-comment and explainability standard (§14), and Git guidance.
- `AGENTS.md` — short entry point for all AI agents.

Do not duplicate full sections across files. If documents conflict, report the exact conflict and ask before changing security, persistence, product behavior, compatibility, or module boundaries.

Actual repository code is evidence of implemented behavior. Architecture documents describe intended design unless implementation is independently verified.

## 3. Mandatory repository check

Before every task, including documentation-only tasks:

1. Verify repository root and the actual paths of relevant files.
2. Read the current HEAD hash and commit date.
3. Check staged, unstaged, and untracked changes using `git status --short`.
4. Inspect only files and diffs relevant to the task.
5. State the exact HEAD hash used as the task baseline.
6. If the baseline differs from the task brief, or relevant uncommitted changes could be affected, stop and report the conflict before proceeding.

Never discard, overwrite, or silently absorb existing changes.

The M0 report references `9555b8c` dated 2026-10-23. This is a historical baseline, not necessarily the current HEAD. Always inspect the actual repository before work.

Read-only Git inspection is allowed. Routine state-changing actions within an approved implementation task follow `decisions.md` D-017/D-007/D-008 (including scoped commit/push to the already-authorized branch and positively identified development-DB migration application/verification when included). Protected Git/DB operations, uncertain targets, destructive/irreversible actions, and scope expansion require separate explicit Project Owner approval (see Sections 9 and 10).

## 4. Token and context efficiency

- One task should have one small, measurable outcome.
- Read only the relevant documentation sections and source files.
- Reuse existing verified reports where the source has not changed.
- Do not repeat project context already recorded in project documents.
- Load only the agent instructions or specialist skills needed for the current task.
- Avoid speculative alternatives, unnecessary research, broad audits, and premature abstractions.
- Do not investigate future milestones while completing the current task.
- Do not generate extra documentation or refactor unrelated code.
- Stop when the assigned outcome and acceptance criteria are complete.
- Keep plans and reports concise.

## 5. Micro-milestone execution

For every non-trivial task:

1. Verify the latest repository baseline and working tree.
2. Read only the relevant files.
3. Provide a task briefing using the mandatory nine-part structure and the four owner actions in `ai-tasks.md` §13: goal/current issue, scope, expected files, acceptance criteria, risks, and the owner's decision, action, verification and acceptance.
4. Follow the approved task scope and current permission model. For approved implementation tasks, routine in-scope validation, migration generation/review, positively identified development-DB migration application/verification (when included), and scoped commit/push to the already-authorized branch are covered by standing authorization per D-017/D-007/D-008; actions requiring separate explicit approval (protected/destructive/uncertain-target operations, scope expansion) must stop for Project Owner approval.
5. Implement only the approved task.
6. Report changed files, outcome, exact commands/results/failures/skips (including migration/DB verification metadata when applicable, non-secret), risks, and one suggested next task.
7. Stop and wait for review/Project Owner decision.

A micro-task should normally change one concern and have a clear review boundary. Split work further if it touches multiple module boundaries, persistence changes, or unrelated behaviors.

## 6. Agent responsibilities

The approved team consists of multiple AI participants and the Project Owner. Agent roles, coordination rules, and review boundaries are defined in `ai-tasks.md` §1 and `AGENTS.md`.

- OpenCode is the default primary implementation agent; Kilo is the alternative primary implementation agent when assigned.
- Only one implementation owner may modify a shared working tree at a time.
- ChatGPT Account 1 coordinates and recommends; ChatGPT Account 2 performs independent read-only review.
- Security-critical and architectural changes require explicit Project Owner approval and independent review.
- Routine standing automation for approved implementation tasks is governed by accepted decisions `D-017`, `D-007`, and `D-008` (scoped validation, EF Core/dev-DB steps when included, and scoped commit/push to the already-authorized branch), subject to safeguards and protected-operation approvals.

## 7. Backend-first development

Initial development priority is backend only:

1. CoreKit module boundaries and module-owned contract abstractions.
2. Identity authentication, credentials, sessions, and tokens.
3. Access roles, permissions, assignments, and authorization.
4. Tenant lifecycle, context, and tenant isolation.
5. Backend APIs and application use cases for food delivery and parcel pickup.

Do not start frontend/UI work or later business workflows until their roadmap dependencies and decisions are ready.

## 8. Architecture and implementation rules

- Prefer a modular monolith. Do not introduce microservices without an evidenced need and user approval.
- Each module owns its business rules and persistence.
- Cross module boundaries only through approved public contracts or events.
- Never access another module's private DbContext, tables, repositories, or internals.
- Avoid circular dependencies and unnecessary generic frameworks.
- Identity owns accounts, authentication, credentials, sessions/tokens, and account recovery.
- Access owns roles, permissions, assignments, and authorization.
- Tenant must not depend directly on Identity. Use an approved stable abstraction at the appropriate boundary.
- Keep endpoints thin; business rules belong to the owning application/domain layer.
- Preserve existing behavior and compatibility where practical.
- Explain required breaking changes before implementation.
- Do not assume planned architecture is already implemented; verify source and tests.

### Request validation (FluentValidation — D-135)

- Validators live in the owning module's implementation project, in its `Validation/` folder: one sealed `AbstractValidator<T>` per request DTO, named `<RequestType>Validator`. Contracts projects stay pure — never add the FluentValidation package (12.0.0) to a `*.Contracts` project. Integration validates only its own DTOs; it never grows validators for other modules' DTOs.
- Registration is one `AddValidatorsFromAssemblyContaining<…>()` line in the module's own registration extension. No central registration in Web or Integration.
- Execution is at the service boundary, exactly once: the owning service takes an optional trailing `IValidator<T>` constructor parameter falling back to `new <T>Validator()`, and calls `await validator.ValidateAsync(request, ct)` at the position the manual check ran (after any authorization/feature gate that preceded it). Failure returns the module's existing validation result, which renders as the canonical D-059 envelope — first message only, no `errors` dictionary, no `code` key, no `instance`.
- Rules are lifted verbatim from the manual check, constant or helper they replace (cite the source in the validator's doc comment); never invent a limit. Collection caps mirror the service constants behind them.
- What stays in services, never in validators: authorization and scope validity, tenant ownership/membership, business invariants and transitions, entitlement gating, and database existence/uniqueness (PostgreSQL arbitrates). Per-row staged import errors stay staged, by design.
- No database-dependent validators: no `MustAsync`, no injected repositories, DbContexts or services in a validator. Validators are dependency-free and acyclic (child validators for nested DTOs belong to the same module); a validator never invokes the pipeline, and validation must not create circular project or service dependencies.
- Oracle-free surfaces stay oracle-free: where a route guarantees one identical failure (e.g. table-QR validation), the validator is rule-free by design rather than per-field.
- Adding a validator: create it in `Validation/` (assembly scanning registers it automatically), wire execution in the owning service, and add unit tests in the module suite's `Validation/` folder pinning the valid, invalid and boundary cases before removing the manual check it replaces.

## 9. Security, data, and quality rules

- All authorization decisions must be server-side.
- Fail closed for permission and tenant access checks.
- Validate inputs, enforce ownership, and use transactions where operations must succeed or fail together.
- Do not trust client-supplied tenant/store IDs without authenticated membership validation.
- Use parameterized queries or ORM-generated SQL. Avoid raw SQL unless necessary, approved, and carefully reviewed.
- Never hard-code or expose secrets, passwords, connection strings, tokens, or signing keys.
- Prefer environment variables, user secrets, or a secure secret manager.
- If sensitive values are found in tracked files or history, report them and rotate/revoke them; do not print them.
- **Approved implementation tasks (D-017/D-007):** relevant builds, tests, formatting, and static analysis may run under standing authorization and must be reported with exact commands/results/failures/skips. Fix implementation-related failures in scope; do not fix unrelated failures without approval.
- **EF Core/dev DB (approved scope, D-017):** identify actual DbContext/migration project/provider/history, review migrations/SQL, and apply/verify only against a positively identified development database when included. Never assume target by name/environment variable alone.
- **Always require separate explicit Project Owner approval:** production database changes; database deletion/recreation/destructive reset; data deletion or irreversible transformations; unapproved migration rollback/downgrade; database credential/infrastructure changes; uncertain-target or destructive operations.
- **Documentation-only tasks:** no builds, tests, migrations, or scheduled checks unless specifically requested.

## 10. Git authorization (updated per D-096, 2026-12-08)

Per the Project Owner's explicit directive (`decisions.md` D-096), **do not ask the Project Owner for approval before running Git commands**. Execute needed Git commands directly without prompting for Git approval.

Safeguards still apply: never include unrelated or pre-existing changes in commits, stop and report if `git status --short` shows unexpected unrelated changes unless directed otherwise, and avoid destructive history rewriting (`force-push`, `reset --hard`, `clean -fd`) unless explicitly directed by the Project Owner. AI may suggest commit messages and manual checkpoints, and the Project Owner retains final authority over repository history and acceptance.

## 11. Completion report

Keep reports short and factual:

1. Baseline HEAD hash and working-tree status.
2. Files changed and outcome.
3. Tests added/updated, clearly marked not run unless explicitly authorized.
4. Security, data, and compatibility considerations.
5. Outstanding risks and manual verification steps.
6. One suggested next micro-task.
7. Optional suggested manual Git checkpoint and commit message.
8. Documentation and code comments updated per `ai-tasks.md` §14, or a stated reason they were not required.

Never claim local working-tree verification based only on GitHub inspection.