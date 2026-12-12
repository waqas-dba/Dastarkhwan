using CoreKit.PostgresSecurity.Tests.Support;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Review R3: H-2 (platform revoked tokens under FORCE RLS — invisible
/// with no context, visible/writable only under system scope, which is
/// what PlatformTokenRevocation now enters) and M-5 (history tables:
/// tenant context cannot delete/update, system scope can delete so
/// tenant purge works post-activation).
/// </summary>
public sealed class ReviewRound3RlsTests : PgSecurityTestBase
{
    private static string Hash => new('a', 64);

    [Fact]
    public async Task RevokedTokens_SystemScopeOnly()
    {
        if (!Available) return;

        // Insert under system scope (the logout write path).
        await AsAppCommittedAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO identity."Identity_PlatformRevokedTokens"
                    ("Id", "JtiHash", "ExpiresAtUtc", "RevokedAtUtc")
                VALUES (gen_random_uuid(), '{Hash}', now() + interval '10 minutes', now())
                """);
            return 0;
        }, system: true);

        // No context (the pre-UseRls authentication position without the
        // H-2 scope): invisible — this is the failure the scope prevents.
        var noContext = await AsAppAsync((c, t) => CountAsync(c, t,
            $"""SELECT count(*) FROM identity."Identity_PlatformRevokedTokens" WHERE "JtiHash" = '{Hash}'"""));
        Assert.Equal(0, noContext);

        // System scope (what the revocation check now enters): visible.
        var system = await AsAppAsync((c, t) => CountAsync(c, t,
            $"""SELECT count(*) FROM identity."Identity_PlatformRevokedTokens" WHERE "JtiHash" = '{Hash}'"""),
            system: true);
        Assert.Equal(1, system);

        // No-context insert is refused by the policy WITH CHECK.
        await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO identity."Identity_PlatformRevokedTokens"
                    ("Id", "JtiHash", "ExpiresAtUtc", "RevokedAtUtc")
                VALUES (gen_random_uuid(), '{new string('b', 64)}', now() + interval '10 minutes', now())
                """);
            return 0;
        }));
    }

    [Fact]
    public async Task HistoryTables_TenantCannotDeleteOrUpdate_SystemCanDelete()
    {
        if (!Available) return;
        var tenant = SeedData.TenantA;
        var orderId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var codId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        await AsAppCommittedAsync(async (c, t) =>
        {
            await ExecAsync(c, t, $"""
                INSERT INTO payments."PAY_CodPayments"
                    ("Id", "TenantId", "OrderId", "BranchId", "Status",
                     "ExpectedAmount", "Currency", "CreatedAtUtc", "ConcurrencyStamp")
                VALUES ('{codId}', '{tenant}', '{orderId}', '{branchId}', 'Pending',
                        100, 'PKR', now(), gen_random_uuid());
                INSERT INTO payments."PAY_CodPaymentHistory"
                    ("Id", "TenantId", "CodPaymentId", "OrderId", "ToStatus", "CreatedAtUtc")
                VALUES (gen_random_uuid(), '{tenant}', '{codId}', '{orderId}', 'Pending', now());
                INSERT INTO delivery."DEL_DeliveryJobs"
                    ("Id", "TenantId", "OrderId", "BranchId", "Status", "CreatedAtUtc", "ConcurrencyStamp")
                VALUES ('{jobId}', '{tenant}', '{orderId}', '{branchId}',
                        'AwaitingDispatch', now(), gen_random_uuid());
                INSERT INTO delivery."DEL_DeliveryHistory"
                    ("Id", "TenantId", "JobId", "OrderId", "ToStatus", "CreatedAtUtc")
                VALUES (gen_random_uuid(), '{tenant}', '{jobId}', '{orderId}', 'AwaitingDispatch', now());
                """);
            return 0;
        }, system: true);

        // Tenant context: DELETE matches zero rows (system_delete policy),
        // UPDATE is grant-revoked (append-only).
        var tenantDeleted = await AsAppAsync(async (c, t) =>
            await ExecAsync(c, t,
                $"""DELETE FROM payments."PAY_CodPaymentHistory" WHERE "TenantId" = '{tenant}'""")
            + await ExecAsync(c, t,
                $"""DELETE FROM delivery."DEL_DeliveryHistory" WHERE "TenantId" = '{tenant}'"""),
            tenant: tenant);
        Assert.Equal(0, tenantDeleted);

        await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(async (c, t) =>
        {
            await ExecAsync(c, t,
                $"""UPDATE payments."PAY_CodPaymentHistory" SET "Reason" = 'x' WHERE "TenantId" = '{tenant}'""");
            return 0;
        }, tenant: tenant));

        // System scope (tenant purge): DELETE works on both history tables.
        var systemDeleted = await AsAppAsync(async (c, t) =>
            await ExecAsync(c, t,
                $"""DELETE FROM payments."PAY_CodPaymentHistory" WHERE "TenantId" = '{tenant}'""")
            + await ExecAsync(c, t,
                $"""DELETE FROM delivery."DEL_DeliveryHistory" WHERE "TenantId" = '{tenant}'"""),
            system: true);
        Assert.Equal(2, systemDeleted);
    }
}
