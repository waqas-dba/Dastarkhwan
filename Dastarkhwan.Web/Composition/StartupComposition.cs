using CoreKit.Access.Contracts;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Identity.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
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
        // AUTH-PL-03: platform security posture guard + posture log line,
        // before any database work so a weakened production config fails
        // fast with the exact shortfall named.
        var postureLogger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Dastarkhwan.Startup");
        foreach (var line in PlatformSecurityPosture.Validate(
            app.Environment.IsDevelopment(),
            app.Configuration.GetValue<bool>("Identity:PlatformTotp:RequireMfa"),
            app.Configuration.GetValue<bool?>("Identity:CookieSession:RequireSecure") ?? true,
            app.Configuration.GetValue<bool>(PlatformSecurityPosture.AcknowledgementKey),
            app.Configuration.GetValue<bool>("Identity:Seed:Enabled"),
            app.Configuration.GetValue<bool?>("Identity:Seed:MustChangePassword") ?? true))
        {
            if (line.StartsWith("WARNING", StringComparison.Ordinal))
                postureLogger.LogWarning("{Posture}", line);
            else
                postureLogger.LogInformation("{Posture}", line);
        }

        if (app.Environment.IsDevelopment())
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>().Database.MigrateAsync();
            // Delivery BEFORE Store/Orders: its Initial migration backfills
            // from the old Store/Orders delivery columns, which the later
            // Store/Orders migrations then drop.
            await scope.ServiceProvider.GetRequiredService<DeliveryDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<StoreDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
            // Payments LAST: its initial migration backfills COD rows from
            // existing delivery orders (D-149).
            await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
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
                sp.GetRequiredService<StoreDbContext>(),
                sp.GetRequiredService<CatalogDbContext>(),
                sp.GetRequiredService<OrdersDbContext>(),
                sp.GetRequiredService<PaymentsDbContext>()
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
                    "Access:Rls:Enabled is false; database-level row isolation is NOT active (D-033 go-live gate).");
            }
            else
            {
                var accessDb = sp.GetRequiredService<AccessDbContext>();
                if (accessDb.Database.IsNpgsql())
                {
                    await using var conn = accessDb.Database.GetDbConnection();
                    if (conn.State != System.Data.ConnectionState.Open)
                        await conn.OpenAsync();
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
                    // inventories EVERY table in the nine module schemas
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
                    const int expectedPolicedTables = 75; // 71 + ORD_OrderSuspiciousReviews + SUB_MoneyCorrections + SUB_TenantAlertReads + CAT_BranchVariantOverrides (Q-09) (2026-12-17), policied in their creating migrations; Identity_EmailOutboxMessages is unpolicied-by-design above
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
                               EXISTS (SELECT 1 FROM pg_policies p
                                       WHERE p.schemaname = n.nspname AND p.tablename = c.relname
                                         AND p.permissive = 'PERMISSIVE'
                                         AND (COALESCE(p.qual, p.with_check, '') NOT LIKE '%current_setting(''app.%'
                                              OR COALESCE(p.qual, '') = 'true'
                                              OR COALESCE(p.with_check, '') = 'true')) AS permissive_without_guc,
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
                                            'delivery','store','catalog','orders','payments')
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
                            // FA-DB-01: a FOR ALL policy plus a narrower
                            // SELECT-only policy (the Access platform_scope
                            // leg) aggregates to "*,SELECT" — the "*" leg
                            // already covers every command.
                            if (hasPolicy && !permissiveCmds.Split(',').Contains("*")
                                && !new[] { "SELECT", "INSERT", "UPDATE", "DELETE" }
                                    .All(cmd => permissiveCmds.Split(',').Contains(cmd)))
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
            // Access rows. RlsContext is registered only when Access:Rls:Enabled
            // is true, so GetService returns null while the flag is off and this
            // path runs identically.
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
}
