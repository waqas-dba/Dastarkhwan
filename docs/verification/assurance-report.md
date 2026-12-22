# Dastarkhwan Independent Assurance Report

**Status: In progress**
**Purpose:** Record reproducible evidence from the requested independent verification programme. This report is not a release approval.

## 1. Baseline

Baseline captured before this report was created:

| Repository | Local path | Branch | HEAD | Commit date | Working tree |
|---|---|---|---|---|---|
| Backend | `F:\Developer\waqas-dba\waqas-dba\Dastarkhwan` | `master` | `518806ab198d80c788068c6f8031ece7b4e73be1` | `2026-12-21T21:36:48+05:00` | Two pre-existing modified lockfiles; no staged or untracked changes reported |
| Frontend | `F:\Developer\waqas-dba\waqas-dba\Dastarkhwan-Web` | `main` | `a391e728f05abe6694c3bbe2aba9eca81122be14` | `2026-12-21T21:53:48+05:00` | Clean |

The backend lockfile changes are limited to new `CoreKit.Identity` dependency entries (`CoreKit.FeatureFlags.Contracts` and `Microsoft.IdentityModel.Protocols.OpenIdConnect`) in `CoreKit.Tenant.Tests/packages.lock.json` and `Dastarkhwan.Integration.Tests/packages.lock.json`. They are preserved and excluded from this audit report's changes. The frontend Git baseline used a command-scoped `safe.directory` setting; no Git configuration was changed.

Local process discovery found three `node` and eleven `postgres` processes, with no `dotnet` process. Their purpose and database targets were not identified, and no process or database was contacted. A listener inventory was blocked by `Get-NetTCPConnection` returning `Access denied`. The frontend checkout contains `node_modules`, build/test artifact directories, and a `.env` file; the `.env` contents were not read. External CI job state was not queried.

## 2. Source-of-truth reconciliation

1. The verification request says signup automatically assigns a trial and skips plan selection. Binding decision D-168 says D-146F supersedes D-026: plan selection is required during store creation and signup does not start a trial. **Resolved by owner clarification (2026-12-21):** use D-168/D-146F as the audit oracle.
2. The request lists entitlement names such as `max_branches` and `whatsapp`; binding decisions use qualified identifiers such as `store.max_branches` and `ordering.whatsapp`. **Resolved by owner clarification (2026-12-21):** treat the request's names as shorthand and verify the canonical repository identifiers.

## 3. Initial requirements register

This first register covers the highest-risk gates. It is not the complete product traceability matrix; further requirements will be added as each source area is inspected.

| Requirement ID | Expected behaviour | Current implementation evidence | Test evidence | Risk | Result |
|---|---|---|---|---|---|
| REQ-TRIAL-01 | Plan selection is required at store creation; signup does not automatically start a trial | D-168/D-146F plus onboarding and subscription source reviewed; business creation leaves subscription unset and the plan step precedes branch creation | Mock onboarding journey passed; no live signup/API/database journey run | High | PARTIALLY VERIFIED |
| REQ-ENT-KEY-01 | Use only the approved canonical entitlement identifiers | Owner confirms brief names are shorthand; the registry, Store keys, and main backend gates use qualified names | Static key trace below; live workflow and all-endpoint enforcement remain unverified | High | PARTIALLY VERIFIED |
| REQ-TENANT-01 | Tenant A cannot read or modify Tenant B data through APIs or direct database access | App-layer guards, query filters, RLS policies, and restricted-role tests exist in source | SQLite/in-process tests passed; local PostgreSQL scenarios did not execute; positive tenant A/B proof across all policy tables is absent | Critical | PARTIALLY VERIFIED |
| REQ-RLS-01 | Restricted PostgreSQL role fails closed without context and enforces cross-tenant SELECT/INSERT/UPDATE/DELETE | Tests enumerate 90 policy tables and policy command coverage; test fixture seeds at least 30 | PostgresSecurity reported 62 passes but all scenarios returned before database assertions; all-table tenant A/B row proof not established | Critical | NOT VERIFIED |
| REQ-BRANCH-LIMIT-01 | Backend prevents branch creation above the active plan limit | `CreateBranchAsync` reads entitlement before locking, then serializes count checks | Sequential downgrade/limit tests exist; no concurrent downgrade/create test found | High | FAILED |
| REQ-E2E-ORDER-01 | Live frontend/backend/database order workflow persists and completes correctly | Live browser suite currently covers readiness, registration refusal, invalid password, and signed-out guard | No live journey run; onboarding/menu/order/kitchen/COD journey is listed as future work | High | NOT VERIFIED |

### Canonical entitlement key trace (source-level)

`KnownEntitlementKeys` in `CoreKit.Subscription.Contracts/SubscriptionContracts.cs:133-179` and `StoreFeatureKeys` in `CoreKit.Store.Contracts/StoreContracts.cs:2212-2285` pin the following repository identifiers. This is a static route through the primary gates; SQLite tests do not prove PostgreSQL behavior or a live frontend-to-API workflow.

| Brief shorthand | Canonical key | Main enforcement path | Focused test evidence |
|---|---|---|---|
| `digital_menu` | `store.digital_menu` | Catalog read/write gate (`CoreKit.Catalog/Services/CatalogResolver.cs:160-165`, `CatalogService.cs:477`); public order gate (`CoreKit.Orders/Services/OrderService.cs:653`) | `CatalogEntitlementGateTests.cs`, `OrdersDigitalMenuGateTests.cs` |
| `dine_in` | `ordering.dine_in` | Store channel and verification gates (`StoreService.DineInVerification.cs:99`, `StoreResolver.cs:573`); order placement check (`OrderService.cs:1786`) | `StoreDineInVerificationTests.cs`, `OrdersDineInPlacementTests.cs` |
| `takeaway` | `ordering.takeaway` | Store channel entitlement gate (`StoreService.Channels.cs:89`) and order channel eligibility | `StoreChannelServiceTests.cs`, `ChannelOrderabilityAndPauseTests.cs`, `OrdersCreationTests.cs` |
| `whatsapp` | `ordering.whatsapp` | Store channel gate and WhatsApp handoff endpoint (`Dastarkhwan.Integration/Endpoints/OrdersEndpointExtensions.cs:597`) | `StoreChannelServiceTests.cs`, `StoreWhatsAppNumberTests.cs`, `OrdersCreationTests.cs` |
| `delivery` | `ordering.delivery` | Delivery key registry (`CoreKit.Delivery.Contracts/DeliveryContracts.cs:39`), Store channel gate, and order delivery eligibility (`OrderService.cs:929-943`) | `DeliveryQuoteTests.cs`, `OrdersDeliveryChannelTests.cs`, `OrdersDeliveryAreaTests.cs` |
| `custom_domain` | `store.custom_domain` | Domain management gate (`CoreKit.Store/Services/StoreService.Domains.cs:95,151,224,336`) and public resolver (`StoreResolver.cs:974`) | `StoreDomainTests.cs` |
| `max_branches` | `store.max_branches` | Numeric limit read in `StoreEntitlementGate.cs:173-179`, enforced during branch creation (`StoreService.Branches.cs:131-153`) | `StoreBranchServiceTests.cs`; concurrent downgrade interleaving is absent and is the confirmed defect above |
| `storefront.customization` | `storefront.customization` | Draft/publish writes (`StoreService.StorefrontConfig.cs:70,127`) | `StoreStorefrontConfigTests.cs`, `StoreCustomizationPhase01Tests.cs` |
| `max_employees_per_branch` | `store.max_employees_per_branch` | Numeric gate (`StoreEntitlementGate.cs:183-191`) through Access/Integration seat-limit check (`Dastarkhwan.Integration/Endpoints/EmployeeEndpointExtensions.cs:40`) | `CoreKit.Access.Tests/EmployeeSeatLimitTests.cs`, `StoreEntitlementGateTests.cs` |

## 4. Confirmed findings and assurance gaps

| ID | Severity | Finding | Evidence and status |
|---|---|---|---|
| VER-RLS-001 | Medium | RLS activation instructions contradict current unconditional scope wiring. | `docs/database/RLS-IMPLEMENTATION-PLAN.md:85,95,151-156` says the RLS context/interceptors and GUC scope are gated by `Access:Rls:Enabled`; `CoreKit.Access/Rls/RlsServiceCollectionExtensions.cs:85-145` and `Dastarkhwan.Web/Composition/ServiceComposition.cs:184-201` register them unconditionally. Confirmed documentation defect; no DB runtime claim. |
| VER-DEP-001 | Medium | Deployment and RLS rehearsal instructions describe ten modules/schemas, while current host startup and the role script include twelve. | `docs/deployment/DEPLOYMENT.md:13,130,397-398` and `docs/database/SEC03-RLS-REHEARSAL.md:40` say ten; production `ServiceComposition.cs:189-201`, `StartupComposition.cs:137-153`, and `docs/database/sql/create-app-role.sql:35` cover twelve. Reconcile module inventory before using these runbooks to verify deployment readiness. |
| VER-RLS-002 | Medium | The test named `Startup_WithRlsEnabled_AsAppRole_AllContextsReady_AndCatalogFlows` checks only 8 contexts, while production composition and startup migration inventory contain 12; it also does not call the production startup validation method. | `CoreKit.PostgresSecurity.Tests/RoleAndStartupTests.cs:218-276` omits Printing, FeatureFlags, Notifications, and Payments and manually checks selected context migrations/queries. `Dastarkhwan.Web/Program.cs:41` calls `ValidateDatabaseAsync`; the test does not. `ServiceComposition.cs:189-201` and `StartupComposition.cs:137-153` include all 12 contexts. Startup/interceptor readiness and actual startup failure paths for all 12 contexts are **NOT VERIFIED**. |
| VER-RLS-003 | High assurance gap | Existing tests do not establish positive tenant A/B row isolation for every RLS-protected table. | `TenantIsolationTests.cs:72-106` tests no-context empty reads across all 90 policy tables; lines 118-203 check policy GUC shape/commands and require only `seeded >= 30`. This is useful evidence, but leaves positive row isolation on remaining policy tables **NOT VERIFIED**. This is a release-gate evidence gap, not proof of an RLS policy defect. |
| VER-RLS-004 | Medium assurance gap | A local green PostgreSQL security test run can execute zero PostgreSQL assertions while reporting all tests passed. | `PgSecurityTestBase.cs:8-16` allows `Db` to be null when `ConnectionStrings__Default` is absent and `COREKIT_REQUIRE_POSTGRES` is not `1`; each RLS scenario then returns early. The local run below reported 62 passed, 0 skipped, but did not contact PostgreSQL. CI source sets `COREKIT_REQUIRE_POSTGRES=1` (`.github/workflows/ci.yml:158-188`), which makes missing PostgreSQL fail there. Local green output is not database evidence. |
| VER-E2E-001 | High assurance gap | The live backend browser suite does not cover the critical commercial ordering journey. | Frontend `e2e-real/core-real.spec.ts:17-51` covers health, registration/duplicate refusal, bad password, and signed-out navigation. `e2e-real/README.md:30-35` lists onboarding → plan → publish menu → storefront order → kitchen → COD as a future seeded journey. Runtime functionality for that path is **NOT VERIFIED**. |
| VER-STORE-001 | High | Concurrent branch creation can exceed a newly lowered plan limit. | `CoreKit.Store/Services/StoreService.Branches.cs:131` captures the entitlement before the per-store lock at lines 147-150, then compares each locked count against that captured value at line 153. If several requests capture an old limit of 5 while the current count is 1, and the limit falls to 2 before they acquire the lock, they can serialize and create until count reaches 5. Sequential tests at `CoreKit.Store.Tests/StoreBranchServiceTests.cs:237-249` do not cover this interleaving. **Source-level defect confirmed independently; PostgreSQL reproduction remains pending.** |
| VER-FE-001 | Medium | Catalog variant deletion workflow test fails reproducibly. | `src/features/catalog/catalogP1.test.tsx:408` expects `deleteVariant('p1','v1')`, but the mock records no call. It also fails when run alone. The editor confirmation handler is at `src/features/catalog/VariantsExtrasEditor.tsx:207-226`; whether the defect is in the UI action or test setup is **NOT VERIFIED**. |
| VER-FE-002 | Medium | Storefront dine-in test does not perform the selection required by the UI before asserting the dine-in banner. | `src/features/storefront/StorefrontPage.test.tsx:708` clicks Continue and expects `Dine-in only at Main`; `LocationSheet.tsx:116` initializes the method as delivery, and the visible Dine-in option must be selected to change it. The test fails alone. This appears to be a stale/incomplete test action; no product defect is established. |
| VER-FE-003 | Medium assurance gap | Mock browser suite did not finish green under the available browser harness. | External Playwright run: 122 passed / 70 failed. The installed Playwright expects Chromium 1259, while the only cached executable was Chromium 1255. A misescaped density regex in the temporary config ran the four density cases in both desktop and mobile and matched none in the dedicated density project, so the run selected 192 cases instead of the checked-in config's 188. Failures span storefront loading, policy editor, density keyboard, Google sign-in, phone alerts, authentication persistence, printing, customization, and variants. Individual failures remain unresolved; this run is not an authoritative green result. |

## 5. Preliminary verification notes

- The frontend's mock-API Playwright suite was run against the external production bundle. Several principal workflows passed, including checkout, onboarding, kitchen order handling, and COD. The run was not green and used a cached Chromium revision older than the pinned Playwright revision; see VER-FE-003 and the execution register below.
- The frontend also contains a real-backend Playwright suite, but its own instructions require a throwaway API/database stack. No live browser journey was run. Mock-API journeys do not establish live contract correctness.
- The repository's current-state documentation marks production RLS activation and several other launch-owner actions as pending. Historical test results in that document are not treated as evidence for the current HEAD.
- Independent source review confirmed that current RLS tests inspect policy coverage but do not establish positive tenant A/B row isolation for every policy table, and that the RLS/deployment runbooks lag current 12-module composition. These remain assurance gaps; they are not proof of an RLS policy defect.

## 6. Execution register

| Phase | Status | Evidence / limitation |
|---|---|---|
| 0. Repository discovery and baseline | Completed | Both local Git baselines captured. Existing processes identified by name only; active job purpose and DB targets remain unknown. |
| 1. Requirements source and traceability | In progress | Binding docs reviewed. Owner confirmed D-168/D-146F and canonical entitlement names. Initial high-risk requirement trace is recorded; full traceability remains. |
| 2–4. Code, architecture and business rules | In progress | Initial static review found a confirmed branch-limit concurrency defect, two stale operational documents, and frontend test failures; broader requirements trace remains. |
| 5–12. Independent tests, PostgreSQL, contracts, security, browser, performance and test quality | In progress | Fifteen backend suites other than PostgresSecurity passed 4,086 cases; frontend unit suite had two failures; mock browser run had 70 failures. PostgreSQL/RLS, live frontend/backend journey, mutation/property/fuzz, dependency security, load and recovery evidence remain pending or blocked. |
| 13–15. Defect register, remediation and independent final verification | Pending | Remediation must follow the initial evidence report and applicable project approval/review boundaries. |

## 7. Current evidence boundary

No application code, test, configuration, migration, or frontend file has been edited. The two pre-existing backend lockfile changes remain untouched. The backend suite commands and evidence are:

| Command | Result | Scope / limitation |
|---|---|---|
| `dotnet test CoreKit.Store.Tests/CoreKit.Store.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false` | Passed 617/617, 0 failed, 0 skipped; duration 44s | SQLite-backed Store tests only. No PostgreSQL connection was configured, so this does not prove advisory-lock concurrency or real PostgreSQL behaviour. Build emitted two `EF1002` warnings in `CoreKit.Store.Tests/StoreCustomerPolicyTests.cs:495,499`; the interpolated schema is selected only from the fixed values `store.` or empty string. |
| `dotnet test CoreKit.Subscription.Tests/CoreKit.Subscription.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false` | Passed 370/370, 0 failed, 0 skipped; duration 33s | SQLite-backed Subscription tests only. Build emitted `CS8602` at `CoreKit.Subscription.Tests/SubscriptionServiceTests.cs:331` on test access to a success result's value. PostgreSQL-backed behavior remains unverified. |
| `dotnet test CoreKit.Catalog.Tests/CoreKit.Catalog.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false` | Passed 369/369, 0 failed, 0 skipped; duration 37s | SQLite-backed Catalog tests only. Build emitted 5 production nullable warnings (`CatalogService.Copy.cs:203,418`, `CatalogService.FirstFood.cs:55` twice, `CatalogService.Items.cs:165`) and 3 test warnings (`CatalogSeed.cs:3` duplicate using; nullable warnings in `CatalogBfixRound6Tests.cs:262` and `CatalogImportExportTests.cs:1311`). No PostgreSQL import/migration behavior was verified. |
| `dotnet test CoreKit.Orders.Tests/CoreKit.Orders.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false` | Passed 512/512, 0 failed, 0 skipped; duration 46s | SQLite-backed Orders tests only. Build emitted `CS8602` in `OrdersBfixRound6Tests.cs:183` and xUnit style warning `xUnit2013` in `OrdersIntegrityFixTests.cs:164`. PostgreSQL concurrency and live frontend/backend order flow remain unverified. |
| `dotnet test Dastarkhwan.WebHttp.Tests/Dastarkhwan.WebHttp.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -e COREKIT_SOLUTION_DIR=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan` | Build failed before test execution with `MSB3027`/`MSB3021` | The pre-existing `Dastarkhwan.Web` process held shared Web binaries. It remained active and was left untouched. |
| `dotnet test Dastarkhwan.WebHttp.Tests/Dastarkhwan.WebHttp.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -e COREKIT_SOLUTION_DIR=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan -p:UseArtifactsOutput=true -p:ArtifactsPath=C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\webhttp-artifacts` | 128 passed, 162 failed, 0 skipped | Assembly output outside checkout broke `WebHttpHost`'s search above `AppContext.BaseDirectory` for the repository root. Failures reflected test layout, not product assertions. |
| `dotnet test Dastarkhwan.WebHttp.Tests/Dastarkhwan.WebHttp.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -e COREKIT_SOLUTION_DIR=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\Dastarkhwan.WebHttp.Tests\bin\assurance\` | 129 passed, 161 failed, 0 skipped | Harness found the checkout, but Windows' default Event Log provider threw `Access denied` when EF logged SQLite schema warnings. |
| `dotnet test Dastarkhwan.WebHttp.Tests/Dastarkhwan.WebHttp.Tests.csproj --no-build --no-restore --verbosity minimal -m:1 -nr:false -e Logging__EventLog__LogLevel__Default=Error -e COREKIT_SOLUTION_DIR=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\Dastarkhwan.WebHttp.Tests\bin\assurance\` | Passed 290/290, 0 failed, 0 skipped; duration 8m 32s | HTTP pipeline tests against a manually composed host and temporary SQLite databases (`EnsureCreated`, not real migrations). Event Log filtering was a one-process environment override. Build emitted nullable warnings in Identity and Catalog plus xUnit2017 at `RoleTemplateCompositionTests.cs:194,222`. Does not establish PostgreSQL, RLS or live frontend workflow behaviour. |
| `dotnet test CoreKit.Architecture.Tests/CoreKit.Architecture.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Architecture.Tests\bin\assurance\` | Passed 277/277, 0 failed, 0 skipped; duration 11m 33s | Architecture and module-boundary checks, including project-reference evaluation through MSBuild subprocesses. Uses source and project metadata in this checkout; does not establish runtime PostgreSQL, security, browser or performance behaviour. Test SDK emitted a notice that `VSTEST_ARTIFACTS_DIRECTORY` is unset and used a user-private temporary directory. |
| `dotnet test CoreKit.Access.Tests/CoreKit.Access.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Access.Tests\bin\assurance\` | Passed 338/338, 0 failed, 0 skipped; duration 12s | In-process Access tests. PostgreSQL scratch scenarios were unavailable because no connection string is configured; this is not RLS evidence. |
| `dotnet test CoreKit.Delivery.Tests/CoreKit.Delivery.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Delivery.Tests\bin\assurance\` | Passed 103/103, 0 failed, 0 skipped; duration 9s | Delivery module tests and migration SQL checks. No live PostgreSQL migration was run. |
| `dotnet test CoreKit.FeatureFlags.Tests/CoreKit.FeatureFlags.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.FeatureFlags.Tests\bin\assurance\` | Passed 81/81, 0 failed, 0 skipped; duration 8s | In-process FeatureFlags module tests. No database or production configuration was contacted. |
| `dotnet test CoreKit.Identity.Tests/CoreKit.Identity.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Identity.Tests\bin\assurance\` | Passed 477/477, 0 failed, 0 skipped; duration 4m 25s | SQLite/in-process Identity tests. Build emitted CS8619 at `IdentityAdminQueries.cs:58` and CS8604 at `AuthService.cs:515`; the latter call follows request password validation. No live authentication system or PostgreSQL behavior was exercised. |
| `dotnet test CoreKit.Notifications.Tests/CoreKit.Notifications.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Notifications.Tests\bin\assurance\` | Passed 82/82, 0 failed, 0 skipped; duration 9s | In-process Notifications tests. No FCM provider or live device delivery was contacted. |
| `dotnet test CoreKit.Payments.Tests/CoreKit.Payments.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Payments.Tests\bin\assurance\` | Passed 33/33, 0 failed, 0 skipped; duration 10s | In-process payment/COD tests. No payment provider was contacted. |
| `dotnet test CoreKit.Printing.Tests/CoreKit.Printing.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Printing.Tests\bin\assurance\` | Passed 36/36, 0 failed, 0 skipped; duration 6s | In-process Printing tests. No physical printer bench was available or used. |
| `dotnet test CoreKit.Tenant.Tests/CoreKit.Tenant.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.Tenant.Tests\bin\assurance\` | Passed 380/380, 0 failed, 0 skipped; duration 15s | SQLite/in-process tenant tests. These do not prove PostgreSQL RLS behavior. Identity nullable warnings recurred during dependency build. |
| `dotnet test Dastarkhwan.Integration.Tests/Dastarkhwan.Integration.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\Dastarkhwan.Integration.Tests\bin\assurance\` | Passed 121/121, 0 failed, 0 skipped; duration 10s | Cross-module integration tests use SQLite/in-process composition. Build repeated Identity and Catalog nullable warnings and emitted three CS8767 fake-repository nullability warnings in `IntegrationRegistrationTests.cs:299,306,309`. No live service or PostgreSQL integration was exercised. |
| `dotnet test CoreKit.PostgresSecurity.Tests/CoreKit.PostgresSecurity.Tests.csproj --no-restore --verbosity minimal -m:1 -nr:false -p:BaseOutputPath=F:\Developer\waqas-dba\waqas-dba\Dastarkhwan\CoreKit.PostgresSecurity.Tests\bin\assurance\` | Reported 62 passed, 0 failed, 0 skipped; duration 725ms | **No PostgreSQL scenario ran.** The guarded command first confirmed `ConnectionStrings__Default` was absent and `COREKIT_REQUIRE_POSTGRES` was not `1`; RLS tests returned before assertions. This documents the harness behavior, not successful PostgreSQL evidence. |

The completed backend test projects other than `CoreKit.PostgresSecurity.Tests` reported 4,086 passed, 0 failed, and 0 skipped across SQLite, in-process HTTP, and source/architecture checks. The 62 PostgresSecurity cases are excluded from that exercised-test count because they returned before database assertions.

Frontend checks and outcomes:

| Command / check | Result | Scope / limitation |
|---|---|---|
| `node node_modules/vitest/vitest.mjs run --config=C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\frontend-assurance\vitest.config.mjs --configLoader=runner --maxWorkers=1` with `NODE_OPTIONS=--localstorage-file=C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\frontend-assurance\node-localstorage.txt` | **1,969 passed, 2 failed** across 182 files | External temporary config and storage file kept generated state outside the frontend checkout. Failures: catalog Edit variant deletion did not call the mocked delete API (VER-FE-001); dine-in storefront test omitted selection of the visible Dine-in method before asserting its banner (VER-FE-002). Initial runs without valid Node localStorage and with Vite's default config loader failed in the harness before test execution; the recorded full run used a valid localstorage file and `--configLoader runner`. |
| `node node_modules/typescript/bin/tsc --noEmit --tsBuildInfoFile C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\frontend-assurance\tsconfig.tsbuildinfo` | Passed (exit 0) | Frontend type check; build metadata outside checkout. |
| `node node_modules/eslint/bin/eslint.js . --no-cache` | Passed (exit 0) | Frontend lint. |
| `node node_modules/vite/bin/vite.js build --config vite.config.ts --configLoader runner --outDir C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\frontend-assurance\dist --emptyOutDir`, with the external bootstrap supplied through `NODE_OPTIONS` | Built successfully in 45.40s; 3,134 modules transformed | Output stayed external. Rollup removed `@__PURE__` comments in two Zod files. |
| `node F:\Developer\waqas-dba\waqas-dba\Dastarkhwan-Web\scripts\check-bundle.mjs` (run with the external build directory as current directory) | Passed: entry + vendor 170.0 KB gzip / 170 KB; storefront 8.2 KB / 16 KB; largest chunk 106.5 KB / 320 KB | Bundle budget check only. |
| `node node_modules/@playwright/test/cli.js test --config=C:\Users\waqas\.codex\visualizations\2026\12\21\01a2998e-2ee7-7313-a386-30ca065b2368\frontend-assurance\playwright-assurance.config.cjs --workers=4` | **122 passed, 70 failed** of 192 selected; checked-in `playwright.config.ts --list` reports 188 tests | External production preview and test output; no API/database. Used cached Chromium 1255 because pinned 1259 was unavailable. A misescaped density regex ran four density cases in both desktop and mobile and none in the dedicated density project. Several core mock workflows passed, but this run is not a green verdict and did not use the checked-in webServer/build command. Failure traces and error contexts are external. |

The 62 PostgresSecurity cases remain excluded from the exercised-test count because they returned before database assertions. Live PostgreSQL, full positive RLS row isolation, a live frontend/backend journey, security/dependency scans, load and recovery evidence remain pending or unavailable. No commit or push has been made. `docs/verification/assurance-report.md` is the only audit-created repository file so far; generated backend build outputs are under ignored `bin/` directories and frontend test outputs are in the approved external assurance directory.

Final verdict and release recommendation remain **NOT VERIFIED**. The report records completed local evidence and current blockers; it does not approve release or close the unresolved defects and assurance gaps.

## 8. Continuation — independent audit of remediation lanes (2026-12-22)

Appended by the independent auditor; sections 1–7 above are preserved as
history and are superseded only where this section says so. Trees: backend
`35d8878` (= `518806a` + this report), frontend `a391e72`, both with
uncommitted lane changes; owner approved build/test on the cloned trees.
**No commit, no push. Production remains NOT READY; this is not a release
approval.** Full synthesis, changed-file inventory and ranked residual risks:
`00-final-synthesis.md` in the continuation programme files. Auth §9 is taken
as reported (PASS WITH OBSERVATIONS, separate uncommitted trees, no auth edits
here); the combined auth + assurance integrated state has not been verified
together.

Method: `git status`/`diff` inspection of both trees (`git grep` only for
searches), assertion-structure review of the new test files, and auditor spot
re-runs of the two FE tests in dispute. PostgreSQL/live evidence below is the
lanes' execution on disposable PostgreSQL 16.16 (xUnit console runner; vstest
testhost would not connect in the sandbox) — CI on PostgreSQL 18 and the owner
live retest remain the authoritative verdicts.

| ID | Status | Continuation verdict |
|---|---|---|
| VER-STORE-001 | PARTIALLY | Queued-create defect verified fixed (entitlement resolved inside the per-store advisory lock; reproduced red-before 7/9, green-after 9/9 on real PostgreSQL). Residual: one in-flight create can still linearize before a concurrent downgrade, and cross-instance visibility is bounded by the 60 s gate TTL; closing that needs a designed cross-module fence. |
| VER-RLS-001 | VERIFIED FIXED | RLS plan + SEC03 rehearsal reconciled: twelve schemas, unconditional scope declaration, flag gates only the §9 activation probe; history preserved under a dated reconciliation box. Production activation not performed. |
| VER-RLS-002 | VERIFIED FIXED | Startup fact now drives production `ValidateDatabaseAsync` over all twelve contexts as the restricted role with the probe armed; executed green on disposable PG16. PG18/CI owed. |
| VER-RLS-003 | VERIFIED FIXED | All 90 policy tables seeded (90/90, empty seed-gap/masked-probe allowlists asserted exact) and CRUD-probed as `dastarkhwan_app`: 3,432 outcomes, 0 failures, incl. no-context/unknown/malformed GUC. PG16 boundary as above. |
| VER-RLS-004 | VERIFIED FIXED | Silent pass eliminated: 59 scenario guards + 2 migration guards now fail explicitly as NOT EXECUTED without PostgreSQL (auditor grep-verified; lane executed the no-server run). Local no-server runs are red by design. |
| VER-DEP-001 | VERIFIED FIXED | Deployment + backup-restore docs reconciled ten→twelve modules/schemas/contexts, migration order and `RLS_ENABLED` semantics corrected. |
| VER-FE-001 | VERIFIED FIXED | Real defect: change/delete buttons were not disabled while busy, so a confirmed deletion could be silently dropped. Fixed and test strengthened; auditor re-ran the variant test green (954 ms). |
| VER-FE-002 | CONFIRMED | **Still failing; lane evidence mis-scoped.** The original failure (`StorefrontPage.test.tsx:708`, FA-RW-12) was not re-run by its lane, which tested TablePage/table-dine-in instead. Auditor re-ran FA-RW-12: 1 failed / 42 skipped. Product-vs-stale-test not established; item remains open. |
| VER-FE-003 | PARTIALLY | Pinned-Chromium environment fixed; mock suite 178/188 in one default-parallel pass, all 10 failures green on single-worker rerun. Not green in one default pass on this CPU budget; mock-API evidence only. |
| VER-E2E-001 | PARTIALLY | Commercial journey verified live on a disposable stack (105/105 API steps, restart persistence, browser checks), but the checked-in `e2e-real` suite still does not cover it and is red (stale duplicate-registration expectation vs anti-enumeration 202). |
| REQ-TRIAL-01 | PARTIALLY | No auto-trial observed live; plan request → invoice → manual payment → verify → Active; no-plan writes refused. Owner journey retest owed. |
| REQ-ENT-KEY-01 | PARTIALLY | 13 canonical keys pinned and spot-verified at gates, created live; not an exhaustive per-endpoint audit. Per-plan values remain the owner's (unset = refused by design). |
| REQ-TENANT-01 | PARTIALLY | All-table A/B probes + live API isolation strong in the tested shape; boundary is PG16/Development posture and unperformed production §9 activation. |
| REQ-RLS-01 | PARTIALLY | Restricted role fails closed on all 90 tables as executed; same environment boundary. |
| REQ-BRANCH-LIMIT-01 | PARTIALLY | See VER-STORE-001 residual window. |
| REQ-E2E-ORDER-01 | PARTIALLY | See VER-E2E-001. |

New observations from the live lane, ranked in the synthesis: `tenant.write`
20/min/actor is hit by normal work (P1); bundle first-load margin 0.1 KB
(169.9/170 KB gzip); startup port-closed window 18–57 s; fresh-DB entitlement
feature asymmetry (`store.custom_domain` pre-seeded, other 12 absent);
`npm audit` blocked by registry policy (no FE vulnerability verdict);
solution-wide NuGet scan inconclusive (Web project clean). Owner items
unchanged: live retest on his real account, migrations in order +
`create-app-role.sql`, Firebase/Google custody, born-dark flag enablement,
per-plan values, physical printer bench, §9 RLS activation act.
