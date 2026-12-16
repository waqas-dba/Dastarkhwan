using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Audit §K scenarios 6 and 9: child tables inherit isolation from their parents via the
/// EXISTS policies — including Catalog's two two-hop chains — and the cross-tenant
/// foreign-key cases keep their decided semantics.
/// </summary>
public sealed class ChildTablePolicyTests : PgSecurityTestBase
{
    [Fact]
    public async Task ChildTables_FollowTheirParentTenant()
    {
        if (!Available) return;

        foreach (var (sql, label) in new[]
        {
            ("""SELECT count(*) FROM store."STO_Branches" """, "branches"),
            ("""SELECT count(*) FROM store."STO_StoreSlugAliases" """, "slug aliases"),
            ("""SELECT count(*) FROM catalog."CAT_MenuItems" """, "menu items"),
            ("""SELECT count(*) FROM subscription."SUB_InvoiceLines" """, "invoice lines"),
            ("""SELECT count(*) FROM subscription."SUB_Overrides" """, "overrides"),
            ("""SELECT count(*) FROM catalog."CAT_ImportRows" """, "import rows (none seeded)"),
            ("""SELECT count(*) FROM orders."ORD_OrderItems" """, "order items"),
            ("""SELECT count(*) FROM orders."ORD_OrderItemModifiers" """, "order item modifiers"),
            ("""SELECT count(*) FROM orders."ORD_OrderStatusHistory" """, "order status history"),
            ("""SELECT count(*) FROM orders."ORD_OrderPayments" """, "order payments"),
        })
        {
            var count = await AsAppAsync((c, t) => CountAsync(c, t, sql), tenant: SeedData.TenantA);
            var expected = label.Contains("none seeded") ? 0 : 1;
            Assert.True(count == expected, $"{label}: expected {expected} for tenant A, saw {count}");
        }
    }

    [Fact]
    public async Task TwoHopChildren_FollowTheirGrandparentTenant()
    {
        if (!Available) return;

        // CAT_Modifiers: GroupId -> CAT_ModifierGroups.TenantId (direct since reusable groups, 2026-12-16).
        // CAT_BranchItemOverrides: MenuItemId -> CAT_MenuItems.MenuId -> CAT_Menus.TenantId.
        var forA = await AsAppAsync(async (c, t) => (
            await CountAsync(c, t, """SELECT count(*) FROM catalog."CAT_Modifiers" """),
            await CountAsync(c, t, """SELECT count(*) FROM catalog."CAT_BranchItemOverrides" """)),
            tenant: SeedData.TenantA);
        Assert.Equal((1L, 1L), forA);

        var forB = await AsAppAsync(async (c, t) => (
            await CountAsync(c, t, """SELECT count(*) FROM catalog."CAT_Modifiers" """),
            await CountAsync(c, t, """SELECT count(*) FROM catalog."CAT_BranchItemOverrides" """)),
            tenant: SeedData.TenantB);
        Assert.Equal((0L, 0L), forB);
    }

    [Fact]
    public async Task StoreQrs_FollowTheirParentStore()
    {
        if (!Available) return;

        // D-134 (A-02): STO_StoreQrs is classification (b) child via parent
        // over STO_Stores (the always-present StoreId). Tenant A sees its
        // own store-scope row and NOT tenant B's branch-scope row; tenant B
        // the mirror; the system scope sees both.
        var forA = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_StoreQrs" """), tenant: SeedData.TenantA);
        Assert.Equal(1, forA);
        var aRowUnderB = await AsAppAsync((c, t) => CountAsync(c, t,
            $"""SELECT count(*) FROM store."STO_StoreQrs" WHERE "Id" = '{SeedData.StoreQrA}' """), tenant: SeedData.TenantB);
        Assert.Equal(0, aRowUnderB);
        var forSystem = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM store."STO_StoreQrs" """), system: true);
        Assert.Equal(2, forSystem);
    }

    [Fact]
    public async Task ChildInsert_StoreQrUnderAnotherTenantsStore_IsRejected()
    {
        if (!Available) return;

        // A store QR under tenant B's store, attempted from tenant A's
        // context: the EXISTS-over-parent WITH CHECK fails even though the
        // row carries no tenant id of its own.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO store."STO_StoreQrs" ("Id","StoreId","BranchId","Scope","TokenHash","Status","CreatedAtUtc")
                VALUES (gen_random_uuid(), '{SeedData.StoreB}', NULL, 'Store', '{new string('d', 64)}', 'Active', now())
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task ChildInsert_WithAnotherTenantsParent_IsRejected()
    {
        if (!Available) return;

        // A menu item under tenant B's menu, attempted from tenant A's context: the
        // EXISTS-over-parent WITH CHECK fails even though the row would carry no tenant id.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp")
                VALUES (gen_random_uuid(), '{SeedData.MenuB}', '{SeedData.ProductA}', 100, true, 0, true, true, false, false, now(), gen_random_uuid())
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task ChildInsert_WithOwnParent_AndAnotherTenantsProduct_IsBoundByTheMenuChain()
    {
        if (!Available) return;

        // Decided semantics (plan §2.3, audit §D.6): CAT_MenuItems' authoritative tenant
        // chain is MenuId; the ProductId leg is same-tenant by application construction.
        // The policy therefore admits the row under A's menu even when it references B's
        // product — and binds its visibility to A. This pins that behaviour deliberately.
        var itemId = Guid.NewGuid();
        await AsAppCommittedAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp")
                VALUES ('{itemId}', '{SeedData.MenuA}', '{SeedData.ProductB}', 100, true, 9, true, true, false, false, now(), gen_random_uuid())
                """);
            return 0;
        }, tenant: SeedData.TenantA);

        var seenByA = await AsAppAsync((c, t) => CountAsync(c, t,
            $"""SELECT count(*) FROM catalog."CAT_MenuItems" WHERE "Id" = '{itemId}' """), tenant: SeedData.TenantA);
        var seenByB = await AsAppAsync((c, t) => CountAsync(c, t,
            $"""SELECT count(*) FROM catalog."CAT_MenuItems" WHERE "Id" = '{itemId}' """), tenant: SeedData.TenantB);
        Assert.Equal(1, seenByA);
        Assert.Equal(0, seenByB);

        // Restore the fixture for the other facts in this class.
        await AsAppCommittedAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""DELETE FROM catalog."CAT_MenuItems" WHERE "Id" = '{itemId}' """);
            return 0;
        }, tenant: SeedData.TenantA);
    }

    [Fact]
    public async Task ChildInsert_OrderItemUnderAnotherTenantsOrder_IsRejected()
    {
        if (!Available) return;

        // The Orders analogue of the menu-item case (design §9 classification
        // (c)): ORD_OrderItems binds through its parent ORD_Orders row, so an
        // item under tenant B's order is a policy violation from tenant A's
        // context even though the row carries no tenant id of its own.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO orders."ORD_OrderItems" ("Id","OrderId","MenuItemId","ProductName","Quantity","UnitPrice","LineTotal")
                VALUES (gen_random_uuid(), '{SeedData.OrderB}', '{SeedData.MenuItemA}', 'Forged item', 1, 100, 100)
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task ChildInsert_InvoiceLineUnderAnotherTenantsInvoice_IsRejected()
    {
        if (!Available) return;

        // The scenario-9 Subscription analogue of the menu-item case: SUB_InvoiceLines
        // binds through its parent invoice, so a line under tenant B's invoice is a
        // policy violation from tenant A's context.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO subscription."SUB_InvoiceLines" ("Id","InvoiceId","Description","Quantity","UnitPrice","Amount")
                VALUES (gen_random_uuid(), '{SeedData.InvoiceB}', 'cross-tenant line', 1, 100, 100)
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task ChildInsert_WithNonexistentParent_IsAnRlsDenial_AndTheUnchainedFkStillSurfaces()
    {
        if (!Available) return;

        // The original form of this fact (audit scenario 13) expected a nonexistent
        // parent to surface as 23503 (foreign_key_violation). CI #196 proved that
        // premise unimplementable for the CHAINED leg, and the corrected semantics are
        // pinned here instead (D-087):
        //
        // PostgreSQL evaluates an INSERT's WITH CHECK as the new tuple is checked
        // against the policy — before the AFTER ROW referential-integrity trigger
        // that would raise the FK violation. CAT_MenuItems' policy is template (c):
        // WITH CHECK is EXISTS over the parent CAT_Menus row, additionally requiring
        // the parent's TenantId to match the session tenant. A parent that does not
        // exist makes EXISTS false in exactly the same way as a parent owned by
        // another tenant (compare ChildInsert_WithAnotherTenantsParent_IsRejected),
        // so the two cases are indistinguishable BY DESIGN — the policy is an
        // oracle-free existence boundary (D-079 classification) — and the denial is
        // 42501. The MenuId FK is unreachable whenever the policy denies, so 23503
        // can never surface on the chained leg; no scope rescues it either, because
        // the scope flags only relax the tenant predicate INSIDE the EXISTS — they
        // do not conjure the missing parent row.
        var chained = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp")
                VALUES (gen_random_uuid(), gen_random_uuid(), '{SeedData.ProductA}', 100, true, 0, true, true, false, false, now(), gen_random_uuid())
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("42501", chained.SqlState);

        // The FK-vs-RLS distinction IS decidable on the leg the policy does not chain
        // through: ProductId is deliberately outside CAT_MenuItems' tenant chain
        // (decided semantics — see
        // ChildInsert_WithOwnParent_AndAnotherTenantsProduct_IsBoundByTheMenuChain).
        // Under tenant A's own menu the policy ADMITS the row, and only then does the
        // referential-integrity trigger run — so a nonexistent product surfaces as a
        // genuine 23503, proving foreign keys are alive and unmasked wherever RLS
        // admits the row. That is the property scenario 13 actually exists to prove.
        var unchained = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp")
                VALUES (gen_random_uuid(), '{SeedData.MenuA}', gen_random_uuid(), 100, true, 0, true, true, false, false, now(), gen_random_uuid())
                """);
            return 0;
        }, tenant: SeedData.TenantA));

        Assert.Equal("23503", unchained.SqlState);
    }
}
