using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenarios 1–5 and 16: cross-tenant read/insert/update/delete isolation and the
/// missing-context fail-closed case, run as the runtime role against real policies.
/// </summary>
public sealed class TenantIsolationTests : PgSecurityTestBase
{
    [Fact]
    public async Task TenantContext_SeesOnlyOwnRows_OnDirectTables()
    {
        RequireAvailable();

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(new[] { SeedData.TenantA },
                await GuidsAsync(c, t, """SELECT "TenantId" FROM store."STO_Stores" """));
            return 0;
        }, tenant: SeedData.TenantA);
    }

    [Fact]
    public async Task TenantContext_SeesOnlyOwnRows_AcrossSchemas()
    {
        RequireAvailable();

        foreach (var (sql, label) in new[]
        {
            ("""SELECT count(*) FROM catalog."CAT_Products" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "catalog other-tenant rows"),
            ("""SELECT count(*) FROM subscription."SUB_Subscriptions" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "subscription other-tenant rows"),
            ("""SELECT count(*) FROM tenant."TENANT_Settings" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "tenant other-tenant rows"),
            ("""SELECT count(*) FROM orders."ORD_Orders" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "orders other-tenant rows"),
            ("""SELECT count(*) FROM orders."ORD_OrderCounters" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "order counters other-tenant rows"),
            ("""SELECT count(*) FROM orders."ORD_OrderNotifications" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "order notifications other-tenant rows"),
            ("""SELECT count(*) FROM orders."ORD_TableSessions" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "table sessions other-tenant rows"),
            ("""SELECT count(*) FROM store."STO_StorefrontConfigs" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "storefront configs other-tenant rows"),
            ("""SELECT count(*) FROM store."STO_StoreDomains" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", "store domains other-tenant rows"),
        })
        {
            var other = await AsAppAsync((c, t) => CountAsync(c, t, sql), tenant: SeedData.TenantA);
            Assert.True(other == 0, $"{label}: expected 0, saw {other}");
        }

        var own = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM catalog."CAT_Products" """), tenant: SeedData.TenantA);
        Assert.Equal(1, own);

        var ownOrders = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM orders."ORD_Orders" """), tenant: SeedData.TenantA);
        Assert.Equal(1, ownOrders);

        // D-119: the staff notification inbox is tenant-direct like the
        // order root — tenant A sees exactly its own seeded notification.
        var ownNotifications = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM orders."ORD_OrderNotifications" """), tenant: SeedData.TenantA);
        Assert.Equal(1, ownNotifications);

        // Completion program (A5a/A5b): the storefront config and custom
        // domain tables are tenant-direct — tenant A sees exactly its
        // own seeded row of each.
        var ownConfigs = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_StorefrontConfigs" """), tenant: SeedData.TenantA);
        Assert.Equal(1, ownConfigs);
        var ownDomains = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_StoreDomains" """), tenant: SeedData.TenantA);
        Assert.Equal(1, ownDomains);
    }

    [Fact]
    public async Task NoContext_EveryPolicyTable_ReturnsZeroRows()
    {
        RequireAvailable();

        // Data-driven completeness: the table list comes from pg_policies itself, so this
        // fact covers every policy the migrations created — all 104 — not a curated subset.
        var tables = await AsAppAsync(async (c, t) =>
        {
            var list = new List<(string Schema, string Table)>();
            await using var command = new NpgsqlCommand(
                "SELECT DISTINCT schemaname, tablename FROM pg_policies ORDER BY 1, 2", c, t);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add((reader.GetString(0), reader.GetString(1)));
            return list;
        });

        // R3 nine schemas + Lane B activation tokens = 64, + Deals
        // CAT_DealComponents/ORD_OrderItemDealComponents = 66, +
        // reusable add-on groups CAT_ProductModifierGroups/
        // CAT_BranchModifierOverrides = 68, + DEL_DeliveryZones,
        // STO_StoreBoundaries and STO_BranchDineInVerifications
        // (2026-12-16) = 71, + ORD_OrderSuspiciousReviews (MVP-04),
        // SUB_MoneyCorrections (MVP-05), SUB_TenantAlertReads (MVP-15)
        // and CAT_BranchVariantOverrides (Q-09) (2026-12-17) = 75
        // distinct policied tables. Identity_EmailOutboxMessages is
        // the 13th unpolicied-by-design table (global identity,
        // StartupComposition); the tutorial tables (2026-12-18) are the
        // 14th/15th (per-account UX state, sub-claim scoped).
        // + Printing PRN_BranchPrintSettings/PRN_PrintingAuditLogs
        // (D-173) = 77, + FeatureFlags FLG_Features/
        // FLG_TenantOverrides/FLG_AuditLogs (VER-02) + two customer-policy tables = 82,
        // + Notifications 5 scope tables + scan cursors (twelfth schema) = 88,
        // + Google sign-in external logins + pending registrations = 90.
        Assert.Equal(109, tables.Count); // +2 Google sign-in, +SUB_CommissionRates (BILL-03), +4 BILL-04 commission tables, +SUB_CommissionAdjustments (BILL-05), +5 BILL-06 commission tables, +SUB_Agreements (J-09), +SUB_DefaultPlan +SUB_DefaultPlanChanges (DP), +SUB_CommissionDisclosures (CT-03), +NOT_PlatformNotificationReads (platform read state), +CAT_BranchDifferenceBatches (Prices smart batch idempotency), +CAT_MenuActivityEvents +CAT_MenuActivitySeen (menu activity)

        foreach (var (schema, table) in tables)
        {
            var count = await AsAppAsync((c, t) => CountAsync(c, t,
                $"SELECT count(*) FROM \"{schema}\".\"{table}\""));
            Assert.True(count == 0, $"{schema}.{table} returned {count} rows with no session context (must fail closed)");
        }
    }


    [Fact]
    public async Task EveryPolicyTable_PolicyContentIsGucBoundAndCoversAllCommands()
    {
        RequireAvailable();

        // FA-DB-03: the zero-row fact above is vacuous for tables the
        // fixture does not seed (~half). This fact makes it non-vacuous
        // for ALL 109: every PERMISSIVE policy must carry an app.* GUC leg
        // in qual/with_check (never 'true'), and permissive coverage must
        // span SELECT/INSERT/UPDATE/DELETE (FOR ALL or the split shape).
        // The sole exact exception is payments.PAY_PaymentsAuditLogs:
        // retained through tenant purge, so it deliberately has no DELETE
        // policy at all (fail closed) and UPDATE is system-only. Breaking
        // any table's policy to USING(true) turns this red even when that
        // table has no seeded row. Seeded coverage is asserted separately
        // below so the row-level proof cannot silently shrink.
        var violations = await AsAppAsync(async (c, t) =>
        {
            var list = new List<string>();
            await using var command = new NpgsqlCommand("""
                SELECT schemaname, tablename, policyname, cmd,
                       COALESCE(qual, ''), COALESCE(with_check, '')
                FROM pg_policies WHERE permissive = 'PERMISSIVE'
                ORDER BY 1, 2, 3
                """, c, t);
            var coverage = new Dictionary<string, HashSet<string>>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var table = $"{reader.GetString(0)}.{reader.GetString(1)}";
                var policy = reader.GetString(2);
                var cmd = reader.GetString(3);
                var qual = reader.GetString(4);
                var check = reader.GetString(5);
                // M-1 mirror of the startup probe: EACH non-empty
                // leg must carry the GUC — checking only qual (or
                // only the first non-empty leg) lets an unbound
                // WITH CHECK widen writes behind a bound USING.
                static bool LegBound(string leg)
                    => leg.Length == 0
                       || (leg != "true"
                           && leg.Contains("current_setting('app.", StringComparison.Ordinal));
                if ((qual.Length == 0 && check.Length == 0)
                    || !LegBound(qual) || !LegBound(check))
                    list.Add($"{table} policy {policy} ({cmd}) has no app.* GUC leg: qual={qual} with_check={check}");
                if (!coverage.TryGetValue(table, out var cmds))
                    coverage[table] = cmds = new HashSet<string>();
                // pg_policies reports FOR ALL policies as cmd = 'ALL'
                // (not '*'); that shape covers every command.
                if (cmd is "ALL" or "*") { cmds.UnionWith(new[] { "SELECT", "INSERT", "UPDATE", "DELETE" }); }
                else cmds.Add(cmd);
            }
            Assert.Equal(109, coverage.Count); // +Printing, FeatureFlags, Store customer policies, Notifications, Google sign-in, commission rates + BILL-04/05/06 commission tables, +SUB_Agreements (J-09), +SUB_DefaultPlan +SUB_DefaultPlanChanges (DP), +SUB_CommissionDisclosures (CT-03), +NOT_PlatformNotificationReads, +CAT_BranchDifferenceBatches, +CAT_MenuActivityEvents +CAT_MenuActivitySeen
            foreach (var (table, cmds) in coverage)
            {
                // Exact append-only/retained-audit shape: DELETE must stay
                // absent, not merely be allowed to be absent.
                var expected = table == "payments.PAY_PaymentsAuditLogs"
                    ? new[] { "SELECT", "INSERT", "UPDATE" }
                    : new[] { "SELECT", "INSERT", "UPDATE", "DELETE" };
                if (!expected.All(cmds.Contains) || cmds.Count != expected.Length)
                    list.Add($"{table} permissive coverage is only [{string.Join(",", cmds)}]");
            }
            return list;
        });
        Assert.True(violations.Count == 0, string.Join("\n", violations));

        // Seeded-row coverage floor: count policied tables holding at
        // least one row (owner view). If a future change guts the
        // fixture, this floor fails instead of the zero-row fact
        // silently proving less. Floor is below today's seeded count;
        // raise it when seeding more tables.
        await using var owner = await Db!.OpenOwnerAsync();
        var tables = new List<(string, string)>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT DISTINCT schemaname, tablename FROM pg_policies ORDER BY 1,2", owner))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add((reader.GetString(0), reader.GetString(1)));
        var seeded = 0;
        foreach (var (schema, table) in tables)
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT count(*) FROM \"{schema}\".\"{table}\"", owner);
            if ((long)(await cmd.ExecuteScalarAsync())! > 0) seeded++;
        }
        Assert.True(seeded >= 30,
            $"only {seeded}/109 policied tables are seeded; the zero-row proof is shrinking (FA-DB-03)");
    }

    [Fact]
    public async Task CrossTenantInsert_IsRejectedByWithCheck()
    {
        RequireAvailable();

        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO store."STO_Stores" ("Id","TenantId","Name","Slug","Status","DefaultCurrency","DefaultLocale","IsPublic","CreatedAtUtc","ConcurrencyStamp")
                VALUES (gen_random_uuid(), '{SeedData.TenantB}', 'Forged', 'forged', 'Active', 'PKR', 'en-PK', true, now(), gen_random_uuid())
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task OwnTenantInsert_Succeeds()
    {
        RequireAvailable();

        await AsAppCommittedAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO tenant."TENANT_Settings" ("TenantId","Key","Value","UpdatedAt")
                VALUES ('{SeedData.TenantA}', 'test.own-insert', 'ok', now())
                """);
            return 0;
        }, tenant: SeedData.TenantA);

        var seen = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM tenant."TENANT_Settings" WHERE "Key" = 'test.own-insert' """),
            tenant: SeedData.TenantA);
        Assert.Equal(1, seen);
    }

    [Fact]
    public async Task Update_CannotMoveRowToAnotherTenant_AndCannotTouchOtherTenantsRows()
    {
        RequireAvailable();

        // Moving own row to tenant B violates WITH CHECK.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                UPDATE store."STO_Stores" SET "TenantId" = '{SeedData.TenantB}' WHERE "Id" = '{SeedData.StoreA}'
                """);
            return 0;
        }, tenant: SeedData.TenantA));
        Assert.Equal("42501", ex.SqlState);

        // Updating tenant B's row from A's context: the row is invisible, so 0 rows change.
        var touched = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""UPDATE store."STO_Stores" SET "Name" = 'pwned' WHERE "Id" = '{SeedData.StoreB}'"""),
            tenant: SeedData.TenantA);
        Assert.Equal(0, touched);
    }

    [Fact]
    public async Task Delete_RemovesOnlyOwnTenantsRows()
    {
        RequireAvailable();

        // A throwaway product for tenant A, seeded as the owner inside this test.
        await using (var owner = await Db!.OpenOwnerAsync())
        {
            await using var cmd = new NpgsqlCommand($"""
                INSERT INTO catalog."CAT_Products" ("Id","TenantId","StoreId","Name","Currency","BasePrice","IsActive","CreatedAtUtc","ConcurrencyStamp")
                VALUES (gen_random_uuid(), '{SeedData.TenantA}', '{SeedData.StoreA}', 'Throwaway', 'PKR', 1, true, now(), gen_random_uuid())
                """, owner);
            await cmd.ExecuteNonQueryAsync();
        }

        // FK reality of the seeded graph (D-087): the seeded CAT_MenuItems row
        // references product A through FK_CAT_MenuItems_CAT_Products_ProductId,
        // whose delete action is RESTRICT, so an unqualified product DELETE is
        // blocked by the foreign key (CI #196: 23001) before it can demonstrate
        // anything about RLS. The fact therefore walks the graph children-first,
        // in the reverse of the seed's dependency order — every DELETE still
        // unqualified and policy-bounded to tenant A:
        //   CAT_MenuItems (RESTRICT child of CAT_Products; its own child
        //     CAT_BranchItemOverrides cascades from it; of the remaining
        //     CAT_Products children, CAT_ProductVariants and the group
        //     assignments CASCADE and CAT_ModifierGroups' origin leg is
        //     SET NULL (reusable groups, 2026-12-16), so no other seeded
        //     row can block the product delete).
        var (itemsDeleted, productsDeleted) = await AsAppAsync(async (c, t) =>
        {
            var items = await ExecAsync(c, t, """DELETE FROM catalog."CAT_MenuItems" """);
            var products = await ExecAsync(c, t, """DELETE FROM catalog."CAT_Products" """);
            return (items, products);
        }, tenant: SeedData.TenantA);
        Assert.Equal(1, itemsDeleted); // tenant A's seeded menu item only
        Assert.Equal(2, productsDeleted); // the seeded product A + the throwaway

        await using var verify = await Db.OpenOwnerAsync();
        await using var check = new NpgsqlCommand(
            """SELECT count(*) FROM catalog."CAT_Products" WHERE "TenantId" = '10000000-0000-0000-0000-00000000000b'""", verify);
        Assert.Equal(1L, (long)(await check.ExecuteScalarAsync())!);

        // Tenant B's menu item likewise survived A's policy-bounded child delete.
        await using var checkItems = new NpgsqlCommand(
            $"""SELECT count(*) FROM catalog."CAT_MenuItems" WHERE "Id" = '{SeedData.MenuItemB}'""", verify);
        Assert.Equal(1L, (long)(await checkItems.ExecuteScalarAsync())!);
    }
}
