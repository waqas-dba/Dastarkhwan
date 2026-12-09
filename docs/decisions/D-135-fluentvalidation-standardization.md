# D-135 — FluentValidation standardization: D-089 gradual adoption completed (FluentValidation Stage 4)

- **Status:** Implemented (FluentValidation Stage 4 program, 2026-12-09).
  Owner authorization: Waqas, 2026-12-09 — Stage 4 approved with the
  plan's defaults: the D-059 envelope is KEPT (item 4 below), builds and
  tests authorized, and the standing auto-push authorization applies to
  this program (superseding the audit master prompt's §17 owner-only Git
  regime for this program). Audit and plan:
  `~/workspace/Dastarkhwan-FluentValidation-Audit-2026-12-09.md`
  (Stages 1–3, baseline `96dea55`).
- **Baseline:** `96dea55` (D-134 addendum). One module round per push,
  in the audit's §C.5 order: Identity, Subscription, Access, Tenant,
  Store, Catalog, Orders, then Integration + cross-cutting tests + this
  record. Format follows D-118..D-134.

1. **The standardization.** FluentValidation 12.0.0
   (`FluentValidation.DependencyInjectionExtensions`) is now the one
   request-shape validation mechanism application-wide, completing the
   gradual adoption D-089 began with the single Identity registration
   slice. 114 validators: Identity 14 (13 new + the D-089 original),
   Access 5, Tenant 6, Subscription 16, Store 28, Catalog 21, Orders 21,
   Integration 3 (its own DTOs only, item 7). Before this program,
   coverage was 1 of ~110 request types; every other module validated
   manually inside its services.
2. **Placement and registration.** One validator per request DTO, in the
   OWNING module's implementation project, in its `Validation/` folder,
   named `<RequestType>Validator`, `sealed`, deriving
   `AbstractValidator<T>`. Contracts projects stay pure — no
   FluentValidation reference was added to any `*.Contracts` project,
   and the project-reference graph is unchanged (package references
   only, added to the 7 projects that lacked one). Registration is one
   `AddValidatorsFromAssemblyContaining<…>()` line in each module's
   existing registration extension — no central registration in Web or
   Integration; Web itself changed not at all.
3. **Execution: the service boundary, once.** Each owning service
   constructor-injects `IValidator<TRequest>` as an OPTIONAL trailing
   parameter falling back to `new <T>Validator()` (so hand-built
   instances in tools and tests keep working; production composition
   supplies the registered validator). The first statement at the
   position the manual check ran — after any authorization or
   feature gate that today precedes validation — is
   `await validator.ValidateAsync(request, ct)` with the caller's own
   cancellation token; on failure the service returns its EXISTING
   validation result (its existing code — `validation.failed`,
   `subscription.validation`, `store.validation`, `orders.validation`,
   the Catalog/Tenant/Access equivalents), which already renders as the
   canonical ProblemDetails through the existing result extensions /
   `CanonicalProblem`. No new error type, no new envelope, exactly-once
   execution. The D-089 slice's own defects were fixed in passing:
   `RegistrationService` now validates with `ValidateAsync(request, ct)`
   instead of the synchronous, token-less `Validate`.
4. **D-059 is NOT reopened (owner decision).** A validation failure
   still renders the canonical RFC 9457 envelope: `type` =
   `urn:corekit:{module}:error:{errorCode}`, generic title, `detail` =
   the FIRST validation message only, `errorCode` + `traceId`
   extensions, no `instance`. The master prompt's §9 field-dictionary
   shape (`errors: { field: […] }`) was NOT adopted: no `errors`
   dictionary, no `code` key, no `Results.ValidationProblem` anywhere —
   the Architecture.Tests envelope pins stand unchanged.
5. **Rules are lifted, not invented.** Every rule cites the manual
   check, constant or static helper it replaces (Subscription's
   40/120/160/64/80 limits, Store's ranges and hours caps, Catalog's
   caps, Orders' line/quantity caps, Identity's
   `EmailValidator`/`MobileValidator`/`DisplayNameValidator`/
   `PasswordPolicy`, Tenant's `TenantValidation`). Where no prior limit
   existed, validators enforce required/format basics only. Manual
   checks were removed ONLY where an executing validator replaced them
   in the same method, proven by the new validator tests.
6. **What deliberately did NOT move.** Authorization and scope validity
   (Access services/filters — where a condition fused authorization and
   shape operands, only the shape operand migrated), tenant
   resolution/ownership/membership, business invariants and lifecycle
   transitions, entitlement gating, DB existence/uniqueness
   (PostgreSQL remains the arbiter, including duplicate races), and
   Catalog's per-row staged import errors (a bad row is staged with a
   visible error, never rejected wholesale — only the stage-request
   envelope is FV-validated). `ICatalogOrderValidator` is untouched: it
   is the business pricing authority, not request validation.
7. **No DB-dependent validators in phase 1.** No `MustAsync`, no
   injected repositories/DbContexts, no service dependencies in any
   validator — the entire validation-time race class stays out of the
   design by construction, and registration ordering (e.g. Identity's
   hash-before-duplicate-lookup anti-enumeration) is undisturbed.
   Validators are dependency-free and acyclic (child validators for
   nested DTOs are owned by the same module); no validator invokes the
   pipeline, so validation cannot recurse.
8. **Integration validates only its own three DTOs.**
   `CreateOnboardingBusinessRequestValidator` (name rules lifted from
   `TenantValidation`; executed in `OnboardingBusinessService` after its
   authentication preconditions, returning the identical
   `validation.failed`/400/first-message result the Tenant path produced;
   Tenant's own core re-check is retained), `SwitchTenantRequestValidator`
   (lifts the endpoint's inline empty-tenantId check verbatim; executed
   in the switch-tenant handler, rendered through the same
   `CanonicalProblem` call), and `ValidateTableQrRequestValidator` —
   deliberately RULE-FREE: the table-QR route is oracle-free by design
   (ST-08), so any rule could only manufacture a distinguishable failure;
   the handler executes the validator and maps any failure to the
   route's one singular `store.qr_invalid` 404, and today it passes
   every token, leaving Store's resolver syntactic gate as the only
   shape check, exactly as before. Integration gained NO validators for
   other modules' DTOs — its Contracts-only boundary for
   Store/Catalog/Orders stands.
9. **Cross-cutting HTTP proof.** `Dastarkhwan.WebHttp.Tests` gained
   `ValidationEnvelopeHttpTests` (4 facts): Identity register,
   Subscription plan request and Store tax update each answer an invalid
   request with 400 and the canonical envelope asserted field by field
   (type/errorCode/traceId present; `errors`, `code`, `instance`
   absent), a valid request proceeds past validation (the Subscription
   case reaches the business layer's `subscription.plan_unavailable`),
   and a failed request changes no state (the register email stays
   registerable; the store's tax rate is untouched). Per-module
   validator unit tests live in each suite's `Validation/` folder (22
   files across the module suites + 1 in Integration.Tests).
10. **The proposed architecture pin was NOT added.** The audit's §F.1
    suggestion — a source scan pinning "every `*Request` DTO has a
    validator" — was reviewed and skipped as brittle: coverage is
    intentionally not a naive 1:1 name mapping
    (`SetTenantSettingRequest` is validated by wrapping into
    `SetTenantSettingsRequest` inside the service; import-row DTOs are
    excluded by design per item 6; query DTOs are not boundary request
    shapes; two validators are rule-free by design). A scan would need
    a maintained exception list and would false-fail on sanctioned
    shapes. The existing envelope-convergence and module-boundary pins
    already guard the properties that matter (one envelope, Contracts
    purity, no new project references).

**Consequences:** Request-shape validation is now uniform, testable in
isolation, and executed exactly once per operation at the service
boundary, for HTTP and internal callers alike. `ENGINEERING-GUIDELINES.md`
gained a short validation section under §8 recording the conventions
(where validators live, how they register and execute, what stays in
services, the D-059 error rule, how to add one). NOT decided here:
field-level error surfacing (any move to multi-message or dictionary
shapes reopens D-059 and needs its own decision), DB-dependent
validators (a phase-2 question, not assumed), and the tenant-name
uniqueness race (a database-constraint question FV does not address).
Executed verification is the post-push CI run — the local sandbox
cannot execute the test host; all affected projects build with 0
errors locally (Integration.Tests, WebHttp.Tests, Architecture.Tests,
Web, and each module suite as its round landed).
