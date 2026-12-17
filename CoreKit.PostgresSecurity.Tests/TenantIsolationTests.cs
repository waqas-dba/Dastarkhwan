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
        if (!Available) return;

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
        if (!Available) return;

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
        if (!Available) return;

        // Data-driven completeness: the table list comes from pg_policies itself, so this
        // fact covers every policy the migrations created — all 71 — not a curated subset.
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
        // (2026-12-16) = 71 distinct policied tables.
        Assert.Equal(71, tables.Count);

        foreach (var (schema, table) in tables)
        {
            var count = await AsAppAsync((c, t) => CountAsync(c, t,
                $"SELECT count(*) FROM \"{schema}\".\"{table}\""));
            Assert.True(count == 0, $"{schema}.{table} returned {count} rows with no session context (must fail closed)");
        }
    }

    [Fact]
    public async Task CrossTenantInsert_IsRejectedByWithCheck()
    {
        if (!Available) return;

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
        if (!Available) return;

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
        if (!Available) return;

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
        if (!Available) return;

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
