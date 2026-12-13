using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Phase 2 Lane B: the two RLS gaps the 2026-12-13 audit left open —
/// HIGH-2, the missing Access branch leg (D-153 §5: branch-scoped
/// roles/assignments/audit/cache rows were invisible and unwritable
/// under FORCE RLS), and HIGH-1, the unpolicied D-154 activation-token
/// table. Branch rows are admitted only when the branch belongs to the
/// session tenant; activation tokens follow the direct-TenantId
/// template with system scope for anonymous redemption.
/// </summary>
public sealed class BranchAndActivationRlsTests : PgSecurityTestBase
{
    [Fact]
    public async Task BranchRows_AnswerOnlyToTheOwningTenant()
    {
        if (!Available) return;

        // Reads: each tenant sees its own branch rows on every
        // scope-keyed table, never the other tenant's branch.
        foreach (var (tenant, branch) in new[]
                 { (SeedData.TenantA, SeedData.BranchA), (SeedData.TenantB, SeedData.BranchB) })
        {
            var roles = await AsAppAsync((c, t) => GuidsAsync(c, t,
                """SELECT "Id" FROM access."ACCESS_Roles" WHERE "ScopeType" = 'branch'"""),
                tenant: tenant);
            Assert.Single(roles);

            var assignments = await AsAppAsync((c, t) => CountAsync(c, t,
                $"""SELECT count(*) FROM access."ACCESS_Assignments" WHERE "ScopeType" = 'branch' AND "ScopeId" = '{branch}'"""),
                tenant: tenant);
            Assert.Equal(1, assignments);

            var audit = await AsAppAsync((c, t) => CountAsync(c, t,
                """SELECT count(*) FROM access."ACCESS_AuditEntries" WHERE "ScopeType" = 'branch'"""),
                tenant: tenant);
            Assert.Equal(1, audit);

            var invalidations = await AsAppAsync((c, t) => CountAsync(c, t,
                """SELECT count(*) FROM access."CacheInvalidations" WHERE "ScopeType" = 'branch'"""),
                tenant: tenant);
            Assert.Equal(1, invalidations);
        }

        // No context: branch rows fail closed like every policied row.
        var asNobody = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM access."ACCESS_Roles" WHERE "ScopeType" = 'branch'"""));
        Assert.Equal(0, asNobody);

        // Writes: tenant A cannot create a branch role for tenant B's
        // branch (WITH CHECK), cannot update or delete B's branch role,
        // and can create one for its own branch.
        var insertForeign = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync((c, t) => ExecAsync(c, t,
                $"""
                INSERT INTO access."ACCESS_Roles"
                  ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp")
                VALUES (gen_random_uuid(),'branch','{SeedData.BranchB}','Waiter','WAITER',now(),
                        '00000000-0000-0000-0000-0000000000aa')
                """), tenant: SeedData.TenantA));
        Assert.Equal("42501", insertForeign.SqlState);

        var updatedForeign = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""UPDATE access."ACCESS_Roles" SET "Name" = 'Hacked' WHERE "Id" = '{SeedData.RoleBranchB}'"""),
            tenant: SeedData.TenantA);
        Assert.Equal(0, updatedForeign);

        var deletedForeign = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""DELETE FROM access."ACCESS_Assignments" WHERE "ScopeType" = 'branch' AND "ScopeId" = '{SeedData.BranchB}'"""),
            tenant: SeedData.TenantA);
        Assert.Equal(0, deletedForeign);

        var insertedOwn = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""
            INSERT INTO access."ACCESS_Roles"
              ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp")
            VALUES (gen_random_uuid(),'branch','{SeedData.BranchA}','Waiter','WAITER',now(),
                    '00000000-0000-0000-0000-0000000000aa')
            """), tenant: SeedData.TenantA);
        Assert.Equal(1, insertedOwn);
    }

    [Fact]
    public async Task BranchLeg_UnknownBranch_MissingAndInvalidContext_AllDeny()
    {
        if (!Available) return;

        // A branch id that exists in no tenant is admitted for nobody:
        // the leg is an EXISTS over store."STO_Branches", not a shape check.
        var unknownBranch = Guid.Parse("31000000-0000-0000-0000-0000000000ee");
        var insertUnknown = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync((c, t) => ExecAsync(c, t,
                $"""
                INSERT INTO access."ACCESS_Roles"
                  ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp")
                VALUES (gen_random_uuid(),'branch','{unknownBranch}','Waiter','WAITER',now(),
                        '00000000-0000-0000-0000-0000000000aa')
                """), tenant: SeedData.TenantA));
        Assert.Equal("42501", insertUnknown.SqlState);

        // Empty tenant GUC (RlsSession's cleared shape) denies.
        var emptyContext = await AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.current_tenant_id', '', true)");
            return await CountAsync(c, t, """SELECT count(*) FROM access."ACCESS_Roles" """);
        });
        Assert.Equal(0, emptyContext);

        // A malformed tenant GUC errors instead of matching: fail-closed,
        // never fail-open. (RlsSession only ever writes Guid-or-empty;
        // this pins the raw-SQL shape.)
        var invalid = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync(async (c, t) =>
            {
                await ExecAsync(c, t, "SELECT set_config('app.current_tenant_id', 'not-a-uuid', true)");
                return await CountAsync(c, t, """SELECT count(*) FROM access."ACCESS_Roles" """);
            }));
        Assert.Equal("22P02", invalid.SqlState);
    }

    [Fact]
    public async Task ActivationTokens_AreTenantIsolated()
    {
        if (!Available) return;

        var asA = await AsAppAsync((c, t) => GuidsAsync(c, t,
            """SELECT "Id" FROM identity."Identity_AccountActivationTokens" """),
            tenant: SeedData.TenantA);
        Assert.Equal(new[] { SeedData.ActivationTokenA }, asA);

        var asB = await AsAppAsync((c, t) => GuidsAsync(c, t,
            """SELECT "Id" FROM identity."Identity_AccountActivationTokens" """),
            tenant: SeedData.TenantB);
        Assert.Equal(new[] { SeedData.ActivationTokenB }, asB);

        var asNobody = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM identity."Identity_AccountActivationTokens" """));
        Assert.Equal(0, asNobody);

        // Tenant A cannot revoke (update) or delete tenant B's token,
        // and cannot mint a token stamped with B's TenantId.
        var revokedForeign = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""UPDATE identity."Identity_AccountActivationTokens" SET "RevokedAt" = now() WHERE "Id" = '{SeedData.ActivationTokenB}'"""),
            tenant: SeedData.TenantA);
        Assert.Equal(0, revokedForeign);

        var deletedForeign = await AsAppAsync((c, t) => ExecAsync(c, t,
            $"""DELETE FROM identity."Identity_AccountActivationTokens" WHERE "Id" = '{SeedData.ActivationTokenB}'"""),
            tenant: SeedData.TenantA);
        Assert.Equal(0, deletedForeign);

        var insertForeign = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync((c, t) => ExecAsync(c, t,
                $"""
                INSERT INTO identity."Identity_AccountActivationTokens"
                  ("Id","UserId","TenantId","CreatedByUserId","TokenHash","CreatedAt","ExpiresAt")
                VALUES (gen_random_uuid(),'{SeedData.EmployeeUserB}','{SeedData.TenantB}',
                        '{SeedData.UserA}','seed-activation-hash-foreign',now(),now() + interval '72 hours')
                """), tenant: SeedData.TenantA));
        Assert.Equal("42501", insertForeign.SqlState);
    }

    [Fact]
    public async Task ActivationRedemptionShape_SystemScopeClaims_TenantScopeCannotClaimForeign()
    {
        if (!Available) return;

        // The anonymous redeem path enters system scope (no tenant GUC
        // exists pre-auth): lookup by hash + atomic single-use claim.
        var claimedAsSystem = await AsAppAsync((c, t) => ExecAsync(c, t,
            """
            UPDATE identity."Identity_AccountActivationTokens" SET "UsedAt" = now()
            WHERE "TokenHash" = 'seed-activation-hash-a' AND "UsedAt" IS NULL AND "RevokedAt" IS NULL
            """), system: true);
        Assert.Equal(1, claimedAsSystem);

        // The same claim from another tenant's context touches nothing.
        var claimedAsForeignTenant = await AsAppAsync((c, t) => ExecAsync(c, t,
            """
            UPDATE identity."Identity_AccountActivationTokens" SET "UsedAt" = now()
            WHERE "TokenHash" = 'seed-activation-hash-a' AND "UsedAt" IS NULL AND "RevokedAt" IS NULL
            """), tenant: SeedData.TenantB);
        Assert.Equal(0, claimedAsForeignTenant);

        // Platform scope sees both tenants' tokens (support/repair leg),
        // tenant scope never widens into it.
        var asPlatform = await AsAppAsync((c, t) => CountAsync(c, t,
            """SELECT count(*) FROM identity."Identity_AccountActivationTokens" """),
            platform: true);
        Assert.Equal(2, asPlatform);
    }

    [Fact]
    public async Task ExplicitFalsePlatformAndSystemLegs_DoNotWidenTenantScope()
    {
        if (!Available) return;

        // RlsSession always writes all four GUCs; the false shape must
        // behave exactly like tenant-only (no accidental bypass from a
        // present-but-false leg).
        var roles = await AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, "SELECT set_config('app.is_platform_admin', 'false', true)");
            await ExecAsync(c, t, "SELECT set_config('app.is_system', 'false', true)");
            return await CountAsync(c, t, """SELECT count(*) FROM access."ACCESS_Roles" """);
        }, tenant: SeedData.TenantA);
        Assert.Equal(2, roles); // tenant A role + branch A role only
    }

    [Fact]
    public async Task StartupProbeBranchLegPredicate_DetectsMissingLeg()
    {
        if (!Available) return;

        // Review R1-01: the startup probe asserts policy CONTENT for the
        // five Access scope tables — the branch leg (STO_Branches EXISTS
        // + 'branch') in both USING (qual) and WITH CHECK (with_check).
        // This fact runs the probe's exact EXISTS predicate against the
        // migrated database (all five present), then proves it detects
        // the partial-rollback shape (tenant-only policy) inside a
        // transaction that is rolled back, leaving the scratch DB intact.
        const string probePredicate = """
            SELECT EXISTS (SELECT 1 FROM pg_policies p
                           WHERE p.schemaname = 'access' AND p.tablename = $1
                             AND p.policyname = 'scope_isolation'
                             AND p.qual LIKE '%STO_Branches%'
                             AND p.qual LIKE '%''branch''%'
                             AND p.with_check LIKE '%STO_Branches%'
                             AND p.with_check LIKE '%''branch''%')
            """;
        await using var owner = await Db!.OpenOwnerAsync();
        foreach (var table in new[]
                 {
                     "ACCESS_Roles", "ACCESS_Assignments", "ACCESS_AuditEntries",
                     "ACCESS_RolePermissions", "CacheInvalidations",
                 })
        {
            await using var cmd = new NpgsqlCommand(probePredicate, owner);
            cmd.Parameters.AddWithValue(table);
            Assert.True((bool)(await cmd.ExecuteScalarAsync())!,
                $"{table}: branch leg must be present in scope_isolation");
        }

        await using var tx = await owner.BeginTransactionAsync();
        await using (var drop = new NpgsqlCommand(
            """DROP POLICY scope_isolation ON access."ACCESS_Roles" """, owner, tx))
            await drop.ExecuteNonQueryAsync();
        await using (var create = new NpgsqlCommand("""
            CREATE POLICY scope_isolation ON access."ACCESS_Roles" FOR ALL
            USING ("ScopeType" = 'tenant')
            WITH CHECK ("ScopeType" = 'tenant')
            """, owner, tx))
            await create.ExecuteNonQueryAsync();
        await using (var cmd = new NpgsqlCommand(probePredicate, owner, tx))
        {
            cmd.Parameters.AddWithValue("ACCESS_Roles");
            Assert.False((bool)(await cmd.ExecuteScalarAsync())!,
                "tenant-only policy (partial rollback) must fail the probe predicate");
        }
        await tx.RollbackAsync();
    }
}
