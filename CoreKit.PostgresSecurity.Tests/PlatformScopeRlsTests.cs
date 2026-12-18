using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// FA-DB-01: the platform RLS legs are split. app.platform_scope (the
/// check-then-scope leg) admits only platform-plane rows -
/// ScopeType='platform' Access rows and platform members - SELECT-only,
/// and never tenant rows. app.is_platform_admin (the DB-confirmed
/// administrator leg) still reads across tenants. Must-fix: after a
/// SPECIFIC platform permission passes, the endpoint filter/service
/// enters app.is_system for the handler, because platform services are
/// cross-tenant by design; the facts below pin both halves under FORCE
/// RLS as the runtime role (subscriptions-manage-only staff shape).
/// </summary>
public sealed class PlatformScopeRlsTests : PgSecurityTestBase
{
    [Fact]
    public async Task PlatformScopeLeg_AdmitsPlatformRowsOnly_NeverTenantRows()
    {
        if (!Available) return;

        var counts = await AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            return (
                PlatformRoles: await CountAsync(c, t,
                    """SELECT count(*) FROM access."ACCESS_Roles" WHERE "ScopeType" = 'platform'"""),
                TenantRoles: await CountAsync(c, t,
                    """SELECT count(*) FROM access."ACCESS_Roles" WHERE "ScopeType" <> 'platform'"""),
                PlatformMembers: await CountAsync(c, t,
                    """SELECT count(*) FROM access."ACCESS_PlatformMembers" """),
                Stores: await CountAsync(c, t,
                    """SELECT count(*) FROM store."STO_Stores" """),
                Orders: await CountAsync(c, t,
                    """SELECT count(*) FROM orders."ORD_Orders" """));
        });

        Assert.Equal(1, counts.PlatformRoles);
        Assert.Equal(0, counts.TenantRoles);
        Assert.Equal(1, counts.PlatformMembers);
        Assert.Equal(0, counts.Stores);
        Assert.Equal(0, counts.Orders);
    }

    [Fact]
    public async Task PlatformScopeLeg_IsSelectOnlyOnAccessTables()
    {
        if (!Available) return;

        // UPDATE/DELETE under platform_scope alone touch zero rows: the
        // FOR ALL policy carries no platform_scope leg, and the
        // *_platform_select policy governs SELECT only.
        var writes = await AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            return (
                RoleUpdate: await ExecAsync(c, t,
                    """UPDATE access."ACCESS_Roles" SET "Name" = 'Renamed' WHERE "ScopeType" = 'platform'"""),
                MemberDelete: await ExecAsync(c, t,
                    """DELETE FROM access."ACCESS_PlatformMembers" """),
                AssignmentDelete: await ExecAsync(c, t,
                    """DELETE FROM access."ACCESS_Assignments" WHERE "ScopeType" = 'platform'"""));
        });
        Assert.Equal(0, writes.RoleUpdate);
        Assert.Equal(0, writes.MemberDelete);
        Assert.Equal(0, writes.AssignmentDelete);

        // INSERTs are refused by WITH CHECK (42501), each in its own
        // transaction because the failure aborts it.
        var roleInsert = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            await ExecAsync(c, t, $"""
                INSERT INTO access."ACCESS_Roles"
                    ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp")
                VALUES (gen_random_uuid(),'platform','{SeedData.PlatformScopeId}',
                        'Forged','FORGED',now(),gen_random_uuid())
                """);
        }));
        Assert.Equal("42501", roleInsert.SqlState);

        var memberInsert = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            await ExecAsync(c, t, $"""
                INSERT INTO access."ACCESS_PlatformMembers"
                    ("PlatformId","UserId","JoinedAt","MembershipGeneration")
                VALUES ('{SeedData.PlatformScopeId}',gen_random_uuid(),now(),1)
                """);
        }));
        Assert.Equal("42501", memberInsert.SqlState);
    }

    /// <summary>
    /// The subscriptions-manage-only staff shape under FORCE RLS: this
    /// member holds platform.subscriptions.manage but NOT
    /// platform.members.manage, so RlsMiddleware never sets
    /// is_platform_admin for them. platform_scope alone (the pre-fix
    /// handler posture) reads/writes zero subscription rows; the
    /// must-fix handler posture - is_system entered only after the
    /// specific permission passes - reads across tenants and writes,
    /// including a money-correction row. The members-manage write leg
    /// is proven in the same system posture (its service enters system
    /// scope after its own members-manage check).
    /// </summary>
    [Fact]
    public async Task SubscriptionsManageOnlyStaff_SystemScopeAfterPermission_WorksCrossTenant()
    {
        if (!Available) return;

        var forced = await AsAppAsync((c, t) => CountAsync(c, t, """
            SELECT count(*) FROM pg_class cl
            JOIN pg_namespace n ON n.oid = cl.relnamespace
            WHERE cl.relforcerowsecurity
              AND (n.nspname, cl.relname) IN
                  (('subscription','SUB_Subscriptions'),
                   ('subscription','SUB_MoneyCorrections'),
                   ('access','ACCESS_Roles'),
                   ('access','ACCESS_PlatformMembers'))
            """));
        Assert.Equal(4, forced);

        // Pre-fix posture: platform_scope only.
        var narrow = await AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            return (
                Subscriptions: await CountAsync(c, t,
                    """SELECT count(*) FROM subscription."SUB_Subscriptions" """),
                Invoices: await CountAsync(c, t,
                    """SELECT count(*) FROM subscription."SUB_Invoices" """),
                TenantsOrders: await CountAsync(c, t,
                    """SELECT count(*) FROM orders."ORD_Orders" """));
        });
        Assert.Equal(0, narrow.Subscriptions);
        Assert.Equal(0, narrow.Invoices);
        Assert.Equal(0, narrow.TenantsOrders);

        var correctionDenied = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.platform_scope', 'true', true)");
            await ExecAsync(c, t, $"""
                INSERT INTO subscription."SUB_MoneyCorrections"
                    ("Id","TenantId","Kind","Amount","Currency","Days","Reason","Before","After","CreatedAtUtc")
                VALUES (gen_random_uuid(),'{SeedData.TenantA}','Credit',100,'PKR',0,
                        'must-fix probe','0','100',now())
                """);
        }));
        Assert.Equal("42501", correctionDenied.SqlState);

        // Must-fix posture: is_system, entered by the filter/service
        // only after platform.subscriptions.manage passed.
        var work = await AsAppAsync(async (c, t) => (
            Subscriptions: await CountAsync(c, t,
                """SELECT count(*) FROM subscription."SUB_Subscriptions" """),
            Invoices: await CountAsync(c, t,
                """SELECT count(*) FROM subscription."SUB_Invoices" """),
            Orders: await CountAsync(c, t,
                """SELECT count(*) FROM orders."ORD_Orders" """),
            CorrectionInsert: await ExecAsync(c, t, $"""
                INSERT INTO subscription."SUB_MoneyCorrections"
                    ("Id","TenantId","Kind","Amount","Currency","Days","Reason","Before","After","CreatedAtUtc")
                VALUES (gen_random_uuid(),'{SeedData.TenantA}','Credit',100,'PKR',0,
                        'must-fix probe','0','100',now())
                """),
            InvoiceUpdate: await ExecAsync(c, t,
                $"""UPDATE subscription."SUB_Invoices" SET "Paid" = "Paid" WHERE "Id" = '{SeedData.InvoiceA}'"""),
            // Members-manage proven: the member write succeeds in the
            // post-check system posture even though platform_scope is
            // SELECT-only on the Access tables.
            MemberInsert: await ExecAsync(c, t, $"""
                INSERT INTO access."ACCESS_PlatformMembers"
                    ("PlatformId","UserId","JoinedAt","MembershipGeneration")
                VALUES ('{SeedData.PlatformScopeId}',gen_random_uuid(),now(),1)
                """),
            PlatformRoleUpdate: await ExecAsync(c, t,
                """UPDATE access."ACCESS_Roles" SET "Name" = "Name" WHERE "ScopeType" = 'platform'""")
        ), system: true);

        Assert.True(work.Subscriptions >= 2);
        Assert.True(work.Invoices >= 2);
        Assert.True(work.Orders >= 2);
        Assert.Equal(1, work.CorrectionInsert);
        Assert.Equal(1, work.InvoiceUpdate);
        Assert.Equal(1, work.MemberInsert);
        Assert.Equal(1, work.PlatformRoleUpdate);
    }

    [Fact]
    public async Task PlatformAdminLeg_StillReadsAcrossTenants()
    {
        if (!Available) return;

        var stores = await AsAppAsync(
            (c, t) => CountAsync(c, t, """SELECT count(*) FROM store."STO_Stores" """),
            platform: true);
        Assert.True(stores >= 2);
    }
}
