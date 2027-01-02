using CoreKit.Access.Contracts;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Identity.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Printing.Persistence;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.Notifications.Persistence;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Services;
using CoreKit.Orders.Persistence;
using CoreKit.Payments.Persistence;
using CoreKit.Identity.Seeding;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Startup orchestration for the Web host (D-032): the database gate, the CORS
/// configuration warning, and the opt-in initial-admin seed. These are the Program.cs
/// post-Build blocks, moved unchanged and in their original order.
/// </summary>
public static class StartupComposition
{
    /// <summary>
    /// Development migrates every module database in place. Any other environment is a
    /// hard gate: every database must be reachable with no pending migrations (migrations
    /// are a deployment step), and the platform TOTP key must be configured (IDN-01).
    /// </summary>
    public static async Task ValidateDatabaseAsync(this WebApplication app)
    {
        // Owner console 2026-12-19 (connection refused on :5000): the
        // ValidateOnStart options (JWT signing key, captcha, cookie
        // session, email, media) were only validated by the host at
        // app.Run() — AFTER every Development migration, the seed and
        // role reconciliation. A bad key/config therefore meant the
        // port never opened for minutes and then the process exited,
        // indistinguishable from a dead backend in the browser. Run
        // the same startup validators first so invalid configuration
        // fails in seconds, before any database work, with the exact
        // option named. The host re-runs them at Run(); validation is
        // pure configuration checking, so running it twice is harmless.
        app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Dastarkhwan.Startup")
            .LogInformation("{Summary}",
                Dastarkhwan.Web.Configuration.CentralizedConfiguration.IntegrationSummary(app.Configuration));

        var postureLogger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Dastarkhwan.Startup");

        // OPS-02: log the effective logging posture once at startup so a
        // misconfigured level/formatter (or a missing correlation scope)
        // is visible before the first request, without logging config
        // values that can contain secrets.
        var logging = app.Configuration.GetSection("Logging");
        var formatter = app.Environment.IsDevelopment()
            ? "DastarkhwanConsole"
            : logging["Console:FormatterName"] ?? "json";
        postureLogger.LogInformation(
            "[STARTUP] Observability | Environment={Environment} | ConsoleFormatter={ConsoleFormatter} | IncludeScopes={IncludeScopes} | DefaultLevel={DefaultLevel} | EFCommandLevel={EFCommandLevel} | SqlDiagnostics={SqlDiagnostics} | CorrelationHeader={CorrelationHeader}",
            app.Environment.EnvironmentName,
            formatter,
            logging["Console:FormatterOptions:IncludeScopes"] ?? "true",
            logging["LogLevel:Default"] ?? "Information",
            logging["LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] ?? "Warning",
            logging.GetSection("DastarkhwanConsole")["ShowSql"] ?? "false",
            "X-Correlation-Id");
        foreach (var validator in app.Services.GetServices<IStartupValidator>())
            validator.Validate();

        // AUTH-PL-03: platform security posture guard + posture log line,
        // before any database work so a weakened production config fails
        // fast with the exact shortfall named.
        foreach (var line in PlatformSecurityPosture.Validate(
            app.Environment.IsDevelopment(),
            app.Configuration.GetValue<bool>("Identity:PlatformTotp:RequireMfa"),
            app.Configuration.GetValue<bool?>("Identity:CookieSession:RequireSecure") ?? !app.Environment.IsDevelopment(),
            app.Configuration.GetValue<bool>(PlatformSecurityPosture.AcknowledgementKey),
            app.Configuration.GetValue<bool>("Identity:Seed:Enabled"),
            app.Configuration.GetValue<bool?>("Identity:Seed:MustChangePassword") ?? true,
            app.Configuration.GetValue<bool>("Identity:CookieSession:CrossSite")))
        {
            if (line.StartsWith("WARNING", StringComparison.Ordinal))
                postureLogger.LogWarning("{Posture}", line);
            else
                postureLogger.LogInformation("{Posture}", line);
        }

        if (app.Environment.IsDevelopment())
        {
            // The port opens only after this block (Program.cs order),
            // so name each context as it migrates and name the failing
            // one on exit: a migration failure is otherwise just
            // "connection refused" in the browser with no module named
            // in the console (owner console 2026-12-19).
            using var scope = app.Services.CreateScope();
            var migrating = "Identity";
            try
            {
                postureLogger.LogInformation(
                    "Development startup: applying pending migrations (the API port opens after migrations, seed and role reconciliation).");
                await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
                migrating = "Tenant";
                await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.MigrateAsync();
                migrating = "Access";
                await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Database.MigrateAsync();
                migrating = "Subscription";
                await scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>().Database.MigrateAsync();
                // Delivery BEFORE Store/Orders: its Initial migration backfills
                // from the old Store/Orders delivery columns, which the later
                // Store/Orders migrations then drop.
                migrating = "Delivery";
                await scope.ServiceProvider.GetRequiredService<DeliveryDbContext>().Database.MigrateAsync();
                // Printing BEFORE Store (D-173): its Initial migration
                // backfills non-default branch print policy from the
                // Store columns the later Store migration then drops.
                // This order is load-bearing — reversing it loses
                // configured values.
                migrating = "Printing";
                await scope.ServiceProvider.GetRequiredService<PrintingDbContext>().Database.MigrateAsync();
                migrating = "Store";
                await scope.ServiceProvider.GetRequiredService<StoreDbContext>().Database.MigrateAsync();
                migrating = "Catalog";
                await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
                migrating = "Orders";
                await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
                // Payments LAST: its initial migration backfills COD rows from
                // existing delivery orders (D-149).
                migrating = "Payments";
                await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
                // VER-02: FeatureFlags is additive and order-free.
                migrating = "FeatureFlags";
                await scope.ServiceProvider.GetRequiredService<FeatureFlagsDbContext>().Database.MigrateAsync();
                // Notifications is additive and order-free (own schema,
                // no backfill from other modules).
                migrating = "Notifications";
                await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync();
                postureLogger.LogInformation("Development startup: migrations applied for all twelve contexts.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                postureLogger.LogCritical(ex,
                    "Development startup FAILED while migrating the {Context} database; the API port will not open. " +
                    "Fix the database error above (connection, permissions, or the named migration) and restart.",
                    migrating);
                throw;
            }
        }
        else
        {
            using var scope = app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            foreach (var context in new DbContext[]
            {
                sp.GetRequiredService<IdentityDbContext>(),
                sp.GetRequiredService<TenantDbContext>(),
                sp.GetRequiredService<AccessDbContext>(),
                sp.GetRequiredService<SubscriptionDbContext>(),
                sp.GetRequiredService<DeliveryDbContext>(),
                // Printing before Store in the pending list too: the
                // apply order Printing -> Store is load-bearing
                // (backfill before column drop, D-173).
                sp.GetRequiredService<PrintingDbContext>(),
                sp.GetRequiredService<StoreDbContext>(),
                sp.GetRequiredService<CatalogDbContext>(),
                sp.GetRequiredService<OrdersDbContext>(),
                sp.GetRequiredService<PaymentsDbContext>(),
                sp.GetRequiredService<FeatureFlagsDbContext>(),
                sp.GetRequiredService<NotificationsDbContext>()
            })
            {
                if (!await context.Database.CanConnectAsync())
                {
                    throw new InvalidOperationException(
                        $"Database for {context.GetType().Name} is not reachable. Apply migrations as a deployment step before starting the application.");
                }

                var pendingMigrations = await context.Database.GetPendingMigrationsAsync();
                if (pendingMigrations.Any())
                {
                    var logger = sp.GetRequiredService<ILogger<Program>>();
                    logger.LogError("Database {Context} has pending migrations: {Migrations}. Apply migrations before starting in production.",
                        context.GetType().Name, string.Join(", ", pendingMigrations));
                    throw new InvalidOperationException(
                        $"Database for {context.GetType().Name} has pending migrations: {string.Join(", ", pendingMigrations)}. Apply migrations as a deployment step before starting the application.");
                }
            }

            // Platform MFA secrets must not fall back to a key derived from the JWT signing key outside
            // Development (IDN-01): one leaked key must never both forge tokens and decrypt TOTP seeds.
            if (string.IsNullOrWhiteSpace(app.Configuration["Identity:PlatformTotp:EncryptionKey"]))
            {
                throw new InvalidOperationException(
                    "Identity:PlatformTotp:EncryptionKey is required outside Development. Set Identity__PlatformTotp__EncryptionKey to a dedicated base64 32-byte key.");
            }

            // D-145 production posture (review R1-09): platform MFA is
            // required in Production. appsettings.Production sets
            // RequireMfa=true, but an operator env override
            // (PLATFORM_REQUIRE_MFA=false in compose) would silently
            // defeat it — refuse startup instead of running platform
            // auth without MFA. Development/Staging keep the knob.
            if (app.Environment.IsProduction()
                && bool.TryParse(app.Configuration["Identity:PlatformTotp:RequireMfa"], out var requireMfa)
                && !requireMfa)
            {
                throw new InvalidOperationException(
                    "Identity:PlatformTotp:RequireMfa must be true in Production (D-145). " +
                    "Remove the PLATFORM_REQUIRE_MFA=false override; the first admin enrolls via the one-time seed token.");
            }

            // RLS startup gate (D-033, A-01/A-02): fail-closed when RequireInProduction is set,
            // warn clearly while pre-activation Enabled=false, and whenever RLS IS active on
            // PostgreSQL verify the runtime connection is NOT a superuser or BYPASSRLS role.
            var rlsOptions = sp.GetRequiredService<IOptions<RlsOptions>>().Value;
            if (rlsOptions.RequireInProduction && !rlsOptions.Enabled)
            {
                throw new InvalidOperationException(
                    "Access:Rls:Enabled must be true outside Development when Access:Rls:RequireInProduction is enabled (D-033 go-live gate).");
            }

            if (!rlsOptions.Enabled)
            {
                var startupLogger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Dastarkhwan.Startup");
                startupLogger.LogWarning(
                    "Access:Rls:Enabled is false; the D-033 §9 activation probe is skipped. " +
                    "Scope declaration (request + system legs) is unconditional, so migrated " +
                    "policies still bind the restricted runtime role.");
            }
            else
            {
                var accessDb = sp.GetRequiredService<AccessDbContext>();
                if (accessDb.Database.IsNpgsql())
                {
                    // B-01 (DB lifecycle audit): GetDbConnection returns
                    // the EF-owned connection — disposing it bypasses
                    // EF's open-count and the RLS closing reset. Open
                    // through EF and close through EF (lease below);
                    // only the commands/readers are ours to dispose.
                    // The FeatureFlagRegistrySynchronizer pattern.
                    await accessDb.Database.OpenConnectionAsync();
                    await using var connectionLease = new EfConnectionLease(accessDb);
                    var conn = accessDb.Database.GetDbConnection();
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync() && (reader.GetBoolean(0) || reader.GetBoolean(1)))
                    {
                        throw new InvalidOperationException(
                            "Access:Rls:Enabled is true, but the PostgreSQL runtime role has superuser or BYPASSRLS privileges, which bypasses row-level security. Connect as the restricted runtime role (e.g. dastarkhwan_app).");
                    }
                    await reader.CloseAsync();
                    // F-09 + Phase 2 Lane B (audit MEDIUM-2): enabled-but-
                    // unpolicied is the dangerous middle state. The probe
                    // inventories EVERY table in the twelve module schemas
                    // (not only relrowsecurity ones — a tenant table whose
                    // policy migration was never written is invisible to a
                    // relrowsecurity-only probe, which is how the D-154
                    // activation-token table shipped unpolicied). Every
                    // table must be ENABLE+FORCE+policy, or be one of the
                    // named intentional exclusions below; anything else —
                    // including a future table nobody classified — fails
                    // startup. Update this inventory in the same change
                    // that adds a table (D-033(d)).
                    var unpoliciedByDesign = new HashSet<string>(StringComparer.Ordinal)
                    {
                        // Global identity (pre-auth lookup has no tenant GUC).
                        "identity.Identity_Users",
                        "identity.Identity_RefreshTokens",
                        "identity.Identity_EmailVerificationTokens",
                        "identity.Identity_OutboxMessages",
                        // Email outbox (2026-12-17): global identity like
                        // Identity_OutboxMessages — pre-auth mail, no tenant
                        // GUC exists when it is written/drained; payload is
                        // AES-GCM ciphertext at rest.
                        "identity.Identity_EmailOutboxMessages",
                        // Tutorial state (2026-12-18, bilingual tutorials
                        // Phase B): per-account UX state like Identity_Users
                        // — no tenant leg (readable pre-tenant and across
                        // tenant switch); protection is sub-claim scoping.
                        "identity.Identity_UserTutorialStates",
                        "identity.Identity_UserTutorialProgress",
                        "identity.Identity_AuditLogs",
                        "identity.Identity_AccountDeletionRequests",
                        // Tenant registry: Id IS the tenant; resolved pre-context.
                        "tenant.TENANT_Tenants",
                        // Platform reference data (public plan catalogue).
                        "subscription.SUB_Plans",
                        "subscription.SUB_PlanVersions",
                        "subscription.SUB_Features",
                        "subscription.SUB_PlanEntitlements",
                        "subscription.SUB_PaymentInstructions",
                    };
                    // 64 + Deals (2026-12-15): CAT_DealComponents +
                    // ORD_OrderItemDealComponents, both policied in their
                    // creating migrations; + reusable add-on groups
                    // (2026-12-16): CAT_ProductModifierGroups +
                    // CAT_BranchModifierOverrides, likewise.
                    const int expectedPolicedTables = 109; // 77 base + 3 FeatureFlags + 2 Store customer-policy tables + 6 Notifications tables (5 scope tables + scan cursors) + 2 Google sign-in identity tables (external logins + pending registrations, system/platform-only) + SUB_CommissionRates (BILL-03 split policies) + 4 BILL-04 commission tables (enablements/accruals/exceptions split policies + sync states system-only) + SUB_CommissionAdjustments (BILL-05 split policies) + 5 BILL-06 commission tables (statements/tenant states/credits/applications split policies, refund drives system-only) + SUB_Agreements (J-09 split policies) + SUB_DefaultPlan + SUB_DefaultPlanChanges (D-175 split policies, system/platform-only) + SUB_CommissionDisclosures (CT-03 split policies) + NOT_PlatformNotificationReads (platform read state, scope_isolation + platform SELECT, FORCE RLS) + CAT_BranchDifferenceBatches (Prices smart batch idempotency, tenant-direct) + CAT_MenuActivityEvents + CAT_MenuActivitySeen (menu activity, tenant-direct); Identity_EmailOutboxMessages is unpolicied-by-design above
                    // Review R1-01: existence is not content. The five
                    // Access scope policies must carry the BRANCH leg
                    // (ScopeType='branch' AND EXISTS store.STO_Branches
                    // of the session tenant) in both USING and WITH
                    // CHECK — reverting only one of the paired branch-leg
                    // migrations removes it while history still claims it
                    // applied, and branch rows would silently vanish.
                    var branchLegTables = new HashSet<string>(StringComparer.Ordinal)
                    {
                        "access.ACCESS_Roles",
                        "access.ACCESS_Assignments",
                        "access.ACCESS_AuditEntries",
                        "access.ACCESS_RolePermissions",
                        "access.CacheInvalidations",
                    };
                    await using var probe = conn.CreateCommand();
                    probe.CommandText = """
                        SELECT n.nspname, c.relname,
                               c.relrowsecurity, c.relforcerowsecurity,
                               EXISTS (SELECT 1 FROM pg_policies p
                                       WHERE p.schemaname = n.nspname AND p.tablename = c.relname) AS has_policy,
                               pg_get_userbyid(c.relowner) = current_user AS owned_by_runtime,
                               EXISTS (SELECT 1 FROM pg_policies p
                                       WHERE p.schemaname = n.nspname AND p.tablename = c.relname
                                         AND p.policyname = 'scope_isolation'
                                         AND p.qual LIKE '%STO_Branches%'
                                         AND p.qual LIKE '%''branch''%'
                                         AND p.with_check LIKE '%STO_Branches%'
                                         AND p.with_check LIKE '%''branch''%') AS branch_leg,
                               -- FA-DB-02: policy CONTENT, not existence. A
                               -- permissive policy whose qual/with_check is
                               -- 'true' or carries no app.* GUC leg widens
                               -- access (permissive policies OR together);
                               -- coverage must span all four commands
                               -- (FOR ALL, or the split SELECT/INSERT/
                               -- UPDATE/DELETE shape Delivery/Payments use).
                               -- M-1: EACH non-null leg must carry the
                               -- GUC. The old COALESCE(qual, with_check)
                               -- let a GUC-bound USING hide an unbound
                               -- WITH CHECK (write-side widening).
                               EXISTS (SELECT 1 FROM pg_policies p
                                       WHERE p.schemaname = n.nspname AND p.tablename = c.relname
                                         AND p.permissive = 'PERMISSIVE'
                                         AND ((p.qual IS NOT NULL
                                               AND (p.qual = 'true'
                                                    OR p.qual NOT LIKE '%current_setting(''app.%'))
                                              OR (p.with_check IS NOT NULL
                                               AND (p.with_check = 'true'
                                                    OR p.with_check NOT LIKE '%current_setting(''app.%')))) AS permissive_without_guc,
                               (SELECT string_agg(DISTINCT p.cmd, ',') FROM pg_policies p
                                       WHERE p.schemaname = n.nspname AND p.tablename = c.relname
                                         AND p.permissive = 'PERMISSIVE') AS permissive_cmds,
                               c.relkind
                        FROM pg_class c
                        JOIN pg_namespace n ON n.oid = c.relnamespace
                        -- 'p' = partitioned parent: inventory it too, or a
                        -- future partitioned table escapes classification
                        -- entirely (review R1-01). Its partitions are 'r'
                        -- rows and must be classified on their own.
                        WHERE c.relkind IN ('r', 'p', 'v', 'm')
                          AND n.nspname IN ('identity','tenant','access','subscription',
                                            'delivery','printing','store','catalog','orders','payments','flags','notifications')
                          AND c.relname NOT LIKE '\_\_%MigrationsHistory'
                        ORDER BY n.nspname, c.relname
                        """;
                    var shortfalls = new List<string>();
                    var policied = 0;
                    var seenUnpolicied = new HashSet<string>(StringComparer.Ordinal);
                    await using (var probeReader = await probe.ExecuteReaderAsync())
                    {
                        while (await probeReader.ReadAsync())
                        {
                            var qualified = $"{probeReader.GetString(0)}.{probeReader.GetString(1)}";
                            var enabled = probeReader.GetBoolean(2);
                            var forced = probeReader.GetBoolean(3);
                            var hasPolicy = probeReader.GetBoolean(4);
                            var owned = probeReader.GetBoolean(5);
                            var branchLeg = probeReader.GetBoolean(6);
                            var permissiveWithoutGuc = probeReader.GetBoolean(7);
                            var permissiveCmds = probeReader.IsDBNull(8) ? "" : probeReader.GetString(8);
                            var relKind = probeReader.GetChar(9);
                            if (relKind is 'v' or 'm')
                            {
                                // FA-DB-02: views/materialized views in a
                                // module schema are uninventoried surface
                                // (none exist today); classify explicitly
                                // (security_invoker etc.) before adding one.
                                shortfalls.Add($"{qualified}: view/materialized view is not in the RLS inventory — classify it explicitly before startup");
                                continue;
                            }
                            if (unpoliciedByDesign.Contains(qualified))
                            {
                                seenUnpolicied.Add(qualified);
                                if (enabled || hasPolicy)
                                    shortfalls.Add($"{qualified}: classified unpolicied-by-design but RLS/policy present (inventory stale)");
                                continue;
                            }
                            policied++;
                            if (!enabled) shortfalls.Add($"{qualified}: ROW LEVEL SECURITY is not enabled");
                            if (!forced) shortfalls.Add($"{qualified}: FORCE ROW LEVEL SECURITY is off");
                            if (!hasPolicy) shortfalls.Add($"{qualified}: RLS enabled but no policy exists");
                            if (owned) shortfalls.Add($"{qualified}: owned by the runtime role");
                            if (hasPolicy && permissiveWithoutGuc)
                                shortfalls.Add($"{qualified}: a PERMISSIVE policy has no app.* GUC leg (or is USING/WITH CHECK (true)) — permissive policies OR together, so this widens row access");
                            // C-1: pg_policies reports FOR ALL as
                            // cmd = 'ALL', never '*' (the old probe
                            // therefore failed every FOR ALL table at
                            // RLS activation). Accept 'ALL', keep '*'
                            // defensively. A FOR ALL policy plus a
                            // narrower SELECT-only policy (the Access
                            // platform_scope leg) aggregates to
                            // "ALL,SELECT" — the ALL leg already covers
                            // every command.
                            // Sole exact exception, mirroring
                            // TenantIsolationTests: payments audit log
                            // is retained through tenant purge, so it
                            // deliberately has NO DELETE policy (fail
                            // closed) and UPDATE is system-only;
                            // coverage must be exactly
                            // SELECT/INSERT/UPDATE — a DELETE or
                            // FOR ALL policy appearing there is a
                            // shortfall, not a pass.
                            var cmds = permissiveCmds.Split(',', StringSplitOptions.RemoveEmptyEntries);
                            var coversAll = cmds.Contains("ALL") || cmds.Contains("*");
                            if (hasPolicy && qualified == "payments.PAY_PaymentsAuditLogs")
                            {
                                if (coversAll || cmds.Contains("DELETE")
                                    || !new[] { "SELECT", "INSERT", "UPDATE" }.All(cmds.Contains))
                                    shortfalls.Add($"{qualified}: permissive policies cover [{permissiveCmds}], expected exactly SELECT/INSERT/UPDATE with no DELETE (retained append-only audit log)");
                            }
                            else if (hasPolicy && !coversAll
                                && !new[] { "SELECT", "INSERT", "UPDATE", "DELETE" }
                                    .All(cmds.Contains))
                                shortfalls.Add($"{qualified}: permissive policies cover only [{permissiveCmds}], not all of SELECT/INSERT/UPDATE/DELETE");
                            if (branchLegTables.Contains(qualified) && !branchLeg)
                                shortfalls.Add($"{qualified}: scope_isolation policy is missing the branch leg " +
                                    "(STO_Branches EXISTS in USING and WITH CHECK) — apply BOTH paired " +
                                    "branch-leg migrations (Access + Store); a partial rollback hides branch rows");
                        }
                    }
                    foreach (var missing in unpoliciedByDesign.Except(seenUnpolicied).OrderBy(x => x, StringComparer.Ordinal))
                        shortfalls.Add($"{missing}: expected table not found (inventory stale)");
                    if (policied < expectedPolicedTables)
                        shortfalls.Add($"only {policied} policied tables found, expected at least {expectedPolicedTables} (policy migrations not applied?)");
                    if (shortfalls.Count > 0)
                        throw new InvalidOperationException(
                            "Access:Rls:Enabled is true but the database is short of the RLS activation checklist: "
                            + string.Join("; ", shortfalls)
                            + ". Complete docs/database/RLS-IMPLEMENTATION-PLAN.md §9 as one act; do not run half-activated.");
                }
            }
        }

        // Feature definitions are code-owned and synchronized after the
        // schema gate in every environment. Existing operational settings
        // remain database-owned and are not reset during application upgrades.
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FeatureFlagRegistrySynchronizer>()
                .SynchronizeAsync();
        }

        // C-2/C-3 (auth audit 2026-12-22): name every Google gate at
        // startup (config / flag / redirect host — states only, no
        // values) so a missing button is diagnosable from the log,
        // and refuse startup when config is enabled but the Google
        // tables are unreachable (migration not applied) instead of
        // showing a button whose /start 500s.
        var googleConfigEnabled =
            app.Configuration.GetValue<bool>("Identity:Google:Enabled");
        using (var scope = app.Services.CreateScope())
        {
            await Dastarkhwan.Web.Configuration.GoogleStartupGuard.EnsureTablesPresentAsync(
                scope.ServiceProvider.GetRequiredService<IdentityDbContext>(),
                googleConfigEnabled);
            var flagState = "not-evaluated";
            if (scope.ServiceProvider.GetService<IFeatureFlagEvaluator>() is { } flags)
            {
                try
                {
                    // Same fixed platform scope the sign-in surface
                    // evaluates at (pre-tenant; GoogleSignInService).
                    flagState = await flags.IsEnabledAsync(
                        KnownFeatureFlags.IdentityGoogleSignIn,
                        Guid.Parse("00000000-0000-0000-0000-000000000001"))
                        ? "enabled" : "disabled";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    flagState = "unavailable";
                }
            }
            postureLogger.LogInformation("{GoogleGates}",
                Dastarkhwan.Web.Configuration.GoogleStartupGuard.GateSummary(
                    app.Configuration, flagState));
        }
    }

    /// <summary>FIX (low): an empty origin list blocks every browser in production, and nothing said so.</summary>
    public static WebApplication LogCorsConfigurationWarning(this WebApplication app, string[] allowedOrigins)
    {
        if (!app.Environment.IsDevelopment() && allowedOrigins.Length == 0)
        {
            var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Dastarkhwan.Startup");
            startupLogger.LogWarning(
                "Cors:AllowedOrigins is empty. Browsers will be blocked by CORS. Ignore this only if the API is used by non-browser clients.");
        }

        return app;
    }

    /// <summary>
    /// Security: seeding only runs when explicitly opted-in (Enabled = true).
    /// NEVER enable in Production appsettings; gate via env-var Identity__Seed__Enabled=true
    /// only during the initial deployment ceremony, then remove it.
    /// </summary>
    public static async Task SeedInitialAdminAsync(this WebApplication app)
    {
        var seedOptions = app.Configuration.GetSection("Identity:Seed").Get<IdentitySeedOptions>();
        if (seedOptions is { Enabled: true } && string.IsNullOrWhiteSpace(seedOptions.AdminEmail))
        {
            // Phase 2 Lane C: an enabled-but-incomplete ceremony must be
            // loud, not a silent no-op the operator mistakes for success.
            app.Logger.LogWarning(
                "Identity:Seed:Enabled is true but Identity:Seed:AdminEmail is empty; " +
                "no administrator was seeded. Complete the seed variables or disable seeding.");
        }
        if (seedOptions is { Enabled: true } && !string.IsNullOrWhiteSpace(seedOptions.AdminEmail))
        {
            // RLS system scope (RLS plan §5): bootstrap writes platform-scope
            // Access rows. RlsContext is registered unconditionally, so this
            // declares system scope even while Access:Rls:Enabled is off.
            using var _ = app.Services.GetService<RlsContext>()?.EnterSystem();
            using var scope = app.Services.CreateScope();
            var bootstrap = scope.ServiceProvider.GetRequiredService<IAccessBootstrap>();
            if (await bootstrap.IsInitialPlatformAdminBootstrapAvailableAsync())
            {
                // Audit A-02 (pre-hijack): bootstrap ONLY the identity the
                // seeder itself just created from the seed configuration.
                // A pre-existing account with the seed email proves nothing
                // about operator ownership — abort loudly instead of
                // granting it platform Administrator.
                var createdUserId = await scope.ServiceProvider.SeedIdentityAsync();
                if (createdUserId is not { } adminUserId)
                    throw new InvalidOperationException(
                        "Identity seed bootstrap aborted: no administrator identity was created from the seed configuration " +
                        "(a user with Identity:Seed:AdminEmail may already exist, or the seed password is missing). " +
                        "Refusing to grant platform Administrator to a pre-existing account. " +
                        "Resolve the existing account deliberately, then re-run the seed ceremony.");
                await bootstrap.BootstrapInitialPlatformAdminAsync(adminUserId);
            }
            else
            {
                // Self-disabling bootstrap, made visible: seed variables
                // left set after provisioning do nothing, and the operator
                // is told to remove them (they carry a password + token).
                app.Logger.LogWarning(
                    "Identity seed variables are set but a platform member already exists; " +
                    "seeding is disabled and nothing was created. Remove all Identity__Seed__* " +
                    "variables from the environment and restart.");
            }
        }
    }

    /// <summary>Pairs one EF <c>OpenConnectionAsync</c> with its
    /// <c>CloseConnectionAsync</c> so the startup RLS probe returns the
    /// EF-owned connection through EF (open-count + RLS closing reset)
    /// instead of disposing it (B-01). Disposal order in the probe
    /// scope disposes commands/readers before this lease.</summary>
    private sealed class EfConnectionLease(AccessDbContext db) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
            => await db.Database.CloseConnectionAsync();
    }
}
