using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Identity.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenarios 12, 17 and 18: the policy inventory matches the classification,
/// the runtime role cannot bypass RLS or run DDL and holds exactly the least-privilege
/// grants, and the composed application starts cleanly with the gate enabled under the
/// runtime role — including a Catalog flow.
/// </summary>
public sealed class RoleAndStartupTests : PgSecurityTestBase
{
    [Fact]
    public async Task PolicyInventory_MatchesTheClassification_AndEveryPolicyTableIsForced()
    {
        if (!Available) return;

        await using var owner = await Db!.OpenOwnerAsync();

        await using (var counts = new NpgsqlCommand(
            "SELECT schemaname, count(*) FROM pg_policies GROUP BY schemaname", owner))
        await using (var reader = await counts.ExecuteReaderAsync())
        {
            var bySchema = new Dictionary<string, long>();
            while (await reader.ReadAsync())
                bySchema[reader.GetString(0)] = reader.GetInt64(1);

            Assert.Equal(4, bySchema["tenant"]);
            // FA-DB-01 must-fix: each of the 6 Access tables carries its
            // FOR ALL scope/platform policy plus a SELECT-only
            // *_platform_select policy (platform_scope leg) = 12.
            Assert.Equal(12, bySchema["access"]);
            // MVP-05: SUB_MoneyCorrections (tenant-direct) takes subscription 7 → 8.
            // MVP-15: SUB_TenantAlertReads (tenant-direct) takes it 8 → 9.
            Assert.Equal(9, bySchema["subscription"]);
            // D-134 (A-02): STO_StoreQrs (child-via-parent over STO_Stores)
            // takes store 9 → 10.
            // Completion program (A5a/A5b): STO_StorefrontConfigs and
            // STO_StoreDomains (both tenant-direct) take store 10 → 12.
            // Store boundary (2026-12-16): STO_StoreBoundaries
            // (tenant-direct) takes store 12 → 13. Branch dine-in
            // verification (2026-12-16): STO_BranchDineInVerifications
            // (tenant-direct) takes store 13 → 14. Customer policies
            // (checkpoint 2026-12-20): STO_CustomerPolicies +
            // STO_CustomerPolicyVersions (both tenant-direct) take
            // store 14 → 16.
            Assert.Equal(16, bySchema["store"]);
            // Deals (2026-12-15): CAT_DealComponents (child-via-parent)
            // takes catalog 13 -> 14. Reusable add-on groups (2026-12-16):
            // CAT_ProductModifierGroups + CAT_BranchModifierOverrides
            // (both child-via-parent) take catalog 14 -> 16. Q-09 branch
            // size prices: CAT_BranchVariantOverrides takes catalog 16 -> 17.
            Assert.Equal(17, bySchema["catalog"]);
            // D-119: ORD_OrderNotifications (tenant-direct) takes orders 6 → 7.
            // D-121: ORD_TableSessions (tenant-direct) takes orders 7 → 8.
            // D-124 (B-06): ORD_OrderNotificationReads (child-via-parent) takes orders 8 → 9.
            // D-128 (B-21): ORD_DataErasureLogs (tenant-direct) takes orders 9 → 10.
            // D-131 (A-01): ORD_Customers (tenant-direct) + ORD_CustomerAddresses
            // (child-via-parent) take orders 10 → 12.
            // Deals (2026-12-15): ORD_OrderItemDealComponents (two-hop
            // child) takes orders 12 -> 13.
            // MVP-04: ORD_OrderSuspiciousReviews (tenant-direct) takes orders 13 → 14.
            Assert.Equal(14, bySchema["orders"]);
            // D-148: Delivery tables; R2 added assignment history and R3
            // (M-5) split both history tables into SELECT/INSERT/UPDATE/
            // DELETE policies: settings 1 + jobs 1 + history 4 +
            // assignment history 4 + audit 1 = 11. Multiple zones
            // (2026-12-16): DEL_DeliveryZones tenant_isolation = 12.
            Assert.Equal(12, bySchema["delivery"]);
            // R2 Payments: COD 1 + history split 4 + audit split 3 = 8.
            // Identity: revoked-token system-only policy (R2/R3 H-2).
            Assert.Equal(8, bySchema["payments"]);
            // Phase 2 Lane B: + activation-token tenant_isolation = 2;
            // Google sign-in external logins + pending registrations
            // (system/platform-only) = 4.
            Assert.Equal(4, bySchema["identity"]);
            // VER-02: FLG_Features + FLG_TenantOverrides + FLG_AuditLogs.
            Assert.Equal(3, bySchema["flags"]);
            // D-173: PRN_BranchPrintSettings + PRN_PrintingAuditLogs.
            Assert.Equal(2, bySchema["printing"]);
            // Notifications: 5 scope tables x (scope_isolation FOR ALL
            // + platform SELECT leg) + scan-cursor system_only = 11.
            Assert.Equal(11, bySchema["notifications"]);
        }

        // Every table that carries a policy is ENABLEd and FORCEd (pg_class flags).
        await using var forced = new NpgsqlCommand("""
            SELECT count(*) FROM pg_class cl
            JOIN pg_namespace n ON n.oid = cl.relnamespace
            WHERE cl.relkind = 'r' AND cl.relrowsecurity AND cl.relforcerowsecurity
              AND n.nspname IN ('identity','tenant','access','subscription','delivery','printing','store','catalog','orders','payments','flags','notifications')
            """, owner);
        // 58 + R2 assignment history + R2 Payments three tables +
        // identity revoked tokens = 63, + Phase 2 Lane B activation
        // tokens = 64, + Deals CAT_DealComponents and
        // ORD_OrderItemDealComponents = 66, + reusable add-on groups
        // CAT_ProductModifierGroups and CAT_BranchModifierOverrides
        // = 68, + delivery zones DEL_DeliveryZones, store boundary
        // STO_StoreBoundaries and branch dine-in verification
        // STO_BranchDineInVerifications (2026-12-16) = 71 (then nine
        // schemas; 88 tables, 13 unpolicied by design —
        // see StartupComposition probe inventory).
        // MVP-04 + MVP-05 + MVP-15 tenant-direct tables + Q-09 branch
        // size prices CAT_BranchVariantOverrides = 75 policied;
        // Identity_EmailOutboxMessages (2026-12-17) is unpolicied-by-design
        // (global identity) and the tutorial tables
        // Identity_UserTutorialStates/Progress (2026-12-18) likewise
        // (per-account UX state, sub-claim scoped). + Printing
        // PRN_BranchPrintSettings + PRN_PrintingAuditLogs (D-173,
        // tenth schema) = 77 policied.
        // VER-02: + FLG_Features/FLG_TenantOverrides/FLG_AuditLogs
        // (eleventh schema, flags) = 80; Store customer policies add two = 82.
        // Notifications (twelfth schema): 5 scope tables + scan cursors = 88;
        // Google sign-in external logins + pending registrations = 90.
        Assert.Equal(90L, (long)(await forced.ExecuteScalarAsync())!); // +2 Google sign-in identity tables
    }

    [Fact]
    public async Task AppRole_IsNotSuperuser_CannotBypassRls_AndCannotRunDdl()
    {
        if (!Available) return;

        await using var owner = await Db!.OpenOwnerAsync();
        await using (var roles = new NpgsqlCommand(
            "SELECT rolsuper, rolbypassrls, rolcreatedb, rolcreaterole FROM pg_roles WHERE rolname = 'dastarkhwan_app'", owner))
        await using (var reader = await roles.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.GetBoolean(0), "dastarkhwan_app must not be a superuser");
            Assert.False(reader.GetBoolean(1), "dastarkhwan_app must not bypass RLS");
            Assert.False(reader.GetBoolean(2), "dastarkhwan_app must not create databases");
            Assert.False(reader.GetBoolean(3), "dastarkhwan_app must not create roles");
        }

        var ex = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var app = await Db.OpenAppAsync();
            await using var ddl = new NpgsqlCommand("""CREATE TABLE store."Evil" ("Id" int)""", app);
            await ddl.ExecuteNonQueryAsync();
        });
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task AppRole_GrantsMatchTheLeastPrivilegeMatrix()
    {
        if (!Available) return;

        await using var owner = await Db!.OpenOwnerAsync();

        async Task<bool> Has(string table, string privilege)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT has_table_privilege('dastarkhwan_app', '{table}', '{privilege}')", owner);
            return (bool)(await command.ExecuteScalarAsync())!;
        }

        // Operational DML where the workflows need it.
        Assert.True(await Has("catalog.\"CAT_Products\"", "SELECT"));
        Assert.True(await Has("orders.\"ORD_Orders\"", "SELECT"));
        Assert.True(await Has("subscription.\"SUB_PlanEntitlements\"", "DELETE")); // entitlement re-sync
        Assert.True(await Has("tenant.\"TENANT_Tenants\"", "DELETE"));               // archived-tenant deletion

        // Audit tables are append-only for the runtime role (F-08 tightening).
        Assert.True(await Has("identity.\"Identity_AuditLogs\"", "INSERT"));
        Assert.False(await Has("identity.\"Identity_AuditLogs\"", "UPDATE"));
        Assert.False(await Has("catalog.\"CAT_AuditLogs\"", "DELETE"));

        // Migrations-history tables are read-only for the runtime role.
        Assert.True(await Has("tenant.\"__TenantMigrationsHistory\"", "SELECT"));
        Assert.False(await Has("tenant.\"__TenantMigrationsHistory\"", "INSERT"));
        Assert.False(await Has("catalog.\"__CatalogMigrationsHistory\"", "UPDATE"));
        Assert.True(await Has("orders.\"__OrdersMigrationsHistory\"", "SELECT"));
        Assert.False(await Has("orders.\"__OrdersMigrationsHistory\"", "UPDATE"));
        // Notifications (twelfth schema): operational DML on its
        // tables, history read-only like every other module.
        Assert.True(await Has("notifications.\"NOT_PushDeliveries\"", "SELECT"));
        Assert.True(await Has("notifications.\"NOT_DeviceRegistrations\"", "DELETE"));
        Assert.True(await Has("notifications.\"__NotificationsMigrationsHistory\"", "SELECT"));
        Assert.False(await Has("notifications.\"__NotificationsMigrationsHistory\"", "INSERT"));

        // Reference data with no hard-delete workflow lost DELETE (F-05);
        // features/instructions keep it for the platform safe-delete paths.
        Assert.False(await Has("subscription.\"SUB_Plans\"", "DELETE"));
        Assert.False(await Has("subscription.\"SUB_PlanVersions\"", "DELETE"));
        Assert.True(await Has("subscription.\"SUB_Features\"", "DELETE"));
        Assert.True(await Has("subscription.\"SUB_PaymentInstructions\"", "DELETE"));
        Assert.False(await Has("orders.\"ORD_DataErasureLogs\"", "UPDATE"));
        Assert.False(await Has("orders.\"ORD_DataErasureLogs\"", "DELETE"));

        // Customer policies (checkpoint 2026-12-20): drafts are mutable;
        // published versions are immutable evidence — UPDATE revoked,
        // DELETE kept for tenant-deletion purge.
        Assert.True(await Has("store.\"STO_CustomerPolicies\"", "UPDATE"));
        Assert.True(await Has("store.\"STO_CustomerPolicyVersions\"", "INSERT"));
        Assert.False(await Has("store.\"STO_CustomerPolicyVersions\"", "UPDATE"));
        Assert.True(await Has("store.\"STO_CustomerPolicyVersions\"", "DELETE"));
        // Google sign-in identity tables: operational DML for the
        // auth flow (system-scope policy still binds row visibility).
        Assert.True(await Has("identity.\"Identity_ExternalLogins\"", "SELECT"));
        Assert.True(await Has("identity.\"Identity_ExternalLogins\"", "DELETE"));
        Assert.True(await Has("identity.\"Identity_PendingExternalRegistrations\"", "INSERT"));
        Assert.True(await Has("identity.\"Identity_PendingExternalRegistrations\"", "DELETE"));
    }

    [Fact]
    public async Task Startup_WithRlsEnabled_AsAppRole_AllContextsReady_AndCatalogFlows()
    {
        if (!Available) return;

        // The Web host's composition shape (ServiceComposition): the eight contexts over
        // the runtime role's connection, AddAccessRls enabled, interceptors attached
        // to every context through the builder. Each context is registered through its
        // own module's production options wiring (configurator for Identity/Tenant/
        // Access, the DI lambda for Subscription/Store/Catalog/Orders) — bare UseNpgsql
        // registrations would make the pending-migration gate below read EF's default
        // history table, which a production-shaped database does not have, and report
        // every migration as pending (D-084).
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Access:Rls:Enabled"] = "true",
            })
            .Build();

        var appConnectionString = Db!.AppConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<IdentityDbContext>(o => IdentityDbContextConfigurator.Configure(o, appConnectionString));
        services.AddDbContext<TenantDbContext>(o => TenantDbContextConfigurator.Configure(o, appConnectionString));
        services.AddDbContext<AccessDbContext>(o => AccessDbContextConfigurator.Configure(o, appConnectionString));
        services.AddDbContext<SubscriptionDbContext>(o => o.UseNpgsql(appConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema)));
        services.AddDbContext<DeliveryDbContext>(o => o.UseNpgsql(appConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(DeliveryDbContext.MigrationsHistoryTable, DeliveryDbContext.Schema)));
        services.AddDbContext<StoreDbContext>(o => o.UseNpgsql(appConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema)));
        services.AddDbContext<CatalogDbContext>(o => o.UseNpgsql(appConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(CatalogDbContext.MigrationsHistoryTable, CatalogDbContext.Schema)));
        services.AddDbContext<OrdersDbContext>(o => o.UseNpgsql(appConnectionString,
            npgsql => npgsql.MigrationsHistoryTable(OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema)));
        services.AddAccessRls(configuration, rls => rls
            .On<IdentityDbContext>()
            .On<TenantDbContext>()
            .On<AccessDbContext>()
            .On<SubscriptionDbContext>()
            .On<DeliveryDbContext>()
            .On<StoreDbContext>()
            .On<CatalogDbContext>()
            .On<OrdersDbContext>());

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        // The startup pending-migration gate, per context, as the runtime role: the
        // history tables are readable (SELECT grant) and nothing is pending.
        Assert.Empty(await sp.GetRequiredService<IdentityDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<TenantDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<AccessDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<SubscriptionDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<DeliveryDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<StoreDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<CatalogDbContext>().Database.GetPendingMigrationsAsync());
        Assert.Empty(await sp.GetRequiredService<OrdersDbContext>().Database.GetPendingMigrationsAsync());

        // A Catalog flow under the gate: tenant A's product is visible in A's scope and
        // invisible in B's, with EF filters bypassed so RLS alone draws the line.
        var rls = sp.GetRequiredService<RlsContext>();
        var catalog = sp.GetRequiredService<CatalogDbContext>();

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            var products = await catalog.Products.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(new[] { SeedData.ProductA }, products.Select(p => p.Id));
        }

        using (rls.Enter(null, SeedData.TenantB, isPlatformAdmin: false))
        {
            var products = await catalog.Products.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(new[] { SeedData.ProductB }, products.Select(p => p.Id));
        }

        // The same line for Orders: tenant A's order is visible in A's scope and
        // invisible in B's, with EF filters bypassed so RLS alone draws the line.
        var orders = sp.GetRequiredService<OrdersDbContext>();

        using (rls.Enter(null, SeedData.TenantA, isPlatformAdmin: false))
        {
            var visible = await orders.Orders.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(new[] { SeedData.OrderA }, visible.Select(o => o.Id));
        }

        using (rls.Enter(null, SeedData.TenantB, isPlatformAdmin: false))
        {
            var visible = await orders.Orders.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(new[] { SeedData.OrderB }, visible.Select(o => o.Id));
        }
    }
}
