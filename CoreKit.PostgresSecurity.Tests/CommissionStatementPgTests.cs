using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// BILL-06 PostgreSQL proofs for commission statements that
/// SQLite cannot arbitrate (D-174, BILL-02 §7/§8.5/§12):
/// concurrent generate-due / final claim exactly-once under the
/// enablement + per-tenant money advisory locks with totals from
/// the claimed set only (UPDATE…WHERE StatementId IS NULL
/// RETURNING), claim-predicate boundary/owner/cross-tenant
/// exactness, negative-final credit mint exactly once, RLS legs
/// for the five BILL-06 tables (statements/tenant states/
/// credits/applications split policies, refund drives
/// system-only), credit-application XOR + composite-FK shapes,
/// commission invoice-line shape, money-correction idempotency
/// unique, and migration Down refusal / empty Down-Up with
/// refund-drive marker backfill. Env-gated exactly like the
/// rest of this suite; contexts connect as the owner
/// (system-scope equivalent), RLS legs run as dastarkhwan_app.
/// Seed episode anchor is 2026-12-01 (monthly), enablement
/// seeded from 2026-12-20, so the first canonical slice is
/// [2026-12-20, 2026-12-31) and generation runs at 2027-01-05.
/// </summary>
public sealed class CommissionStatementPgTests : PgSecurityTestBase
{
    private static readonly DateTimeOffset GenerationNow =
        new(2027, 1, 5, 10, 0, 0, TimeSpan.Zero);
    private readonly Flags _flags = new();

    [Fact]
    public async Task ConcurrentGenerateDue_ExactlyOnce_TotalsFromClaimedSet()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        for (var i = 0; i < 20; i++)
            await OwnerSqlAsync(AccrualSql(Guid.NewGuid(), SeedData.TenantA,
                "2026-12-24 10:00:00+00", amount: 30m));
        await OwnerSqlAsync(ManualAdjustmentSql(SeedData.TenantA,
            "ManualDebit", 5m, "2026-12-24 11:00:00+00", "pg-manual-1"));
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionAdjustments\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"AccrualId\",\"OrderId\",\"Kind\","
            + "\"OrderPaymentId\",\"RefundedAmount\",\"CumulativeRefundedAfter\","
            + "\"CumulativeReversedAfter\",\"Amount\",\"Currency\",\"IsShadow\",\"CreatedAtUtc\") "
            + $"SELECT gen_random_uuid(),'{SeedData.TenantA}','{SeedData.BranchA}',"
            + "\"Id\",\"OrderId\",'RefundReversal',gen_random_uuid(),333,333,10,10,"
            + "'PKR',false,TIMESTAMPTZ '2026-12-24 12:00:00+00' "
            + "FROM subscription.\"SUB_CommissionAccruals\" "
            + $"WHERE \"TenantId\" = '{SeedData.TenantA}' LIMIT 1;");

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().GenerateDueAsync(
                SeedData.TenantA, SeedData.PlatformUser);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Sum(x => x.Generated.Count));
        await using var sub = SubContext();
        var statement = Assert.Single(await sub.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal("Canonical", statement.Kind);
        Assert.Equal(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc),
            statement.PeriodStartUtc);
        Assert.Equal(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            statement.PeriodEndUtc);
        Assert.Equal(600m, statement.GrossCommission);
        Assert.Equal(10m, statement.ReversalTotal);
        Assert.Equal(5m, statement.ManualAdjustmentNet);
        Assert.Equal(595m, statement.PreCreditNetAmount);
        // BILL-07: issued in the claim transaction, exactly one
        // commission invoice across the concurrent generators.
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);
        var invoice = Assert.Single(await sub.Invoices.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.Purpose == "Commission").ToListAsync());
        Assert.Equal(statement.InvoiceId, invoice.Id);
        Assert.Equal(595m, invoice.Total);
        Assert.Equal(595m, statement.AmountDueAtIssue);
        Assert.Equal(20, statement.AccrualCount);
        Assert.Equal(2, statement.AdjustmentCount);
        Assert.Equal(20, await sub.CommissionAccruals.IgnoreQueryFilters()
            .CountAsync(x => x.StatementId == statement.Id));
        Assert.Equal(2, await sub.CommissionAdjustments.IgnoreQueryFilters()
            .CountAsync(x => x.StatementId == statement.Id));
        Assert.Single(await sub.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "commission.statement_issued").ToListAsync());
        var state = Assert.Single(await sub.CommissionTenantStates
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            state.LastStatementPeriodEndUtc);
    }

    [Fact]
    public async Task ConcurrentFinal_NegativeNet_CreditMintedExactlyOnce()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: true);
        await OwnerSqlAsync(ManualAdjustmentSql(SeedData.TenantA,
            "ManualCredit", 50m, "2026-12-24 11:00:00+00", "pg-final-neg"));

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().GenerateFinalAsync(
                SeedData.TenantA, SeedData.PlatformUser, force: false, reason: null);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Sum(x => x.Generated.Count));
        await using var sub = SubContext();
        var statement = Assert.Single(await sub.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal("Final", statement.Kind);
        Assert.Equal(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc),
            statement.PeriodStartUtc);
        Assert.Equal(new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc),
            statement.PeriodEndUtc);
        Assert.Equal(-50m, statement.PreCreditNetAmount);
        Assert.Equal(50m, statement.CreditEarned);
        Assert.Equal("NotRequired", statement.IssuanceState);
        var credit = Assert.Single(await sub.CommissionCredits
            .IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(50m, credit.Amount);
        Assert.Equal(statement.Id, credit.SourceStatementId);
        Assert.Equal(1, await sub.CommissionAdjustments.IgnoreQueryFilters()
            .CountAsync(x => x.StatementId == statement.Id));
    }

    [Fact]
    public async Task ClaimPredicate_BoundaryShadowCrossTenantAndCutoffExact()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        await SeedEnablementAsync(SeedData.TenantB, closed: false);
        var inside = Guid.NewGuid();
        var boundary = Guid.NewGuid();
        var shadow = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        await OwnerSqlAsync(
            AccrualSql(inside, SeedData.TenantA, "2026-12-24 10:00:00+00", 30m)
            + AccrualSql(boundary, SeedData.TenantA, "2026-12-31 00:00:00+00", 30m)
            + AccrualSql(shadow, SeedData.TenantA, "2026-12-24 10:00:00+00", 30m,
                shadow: true)
            + AccrualSql(otherTenant, SeedData.TenantB, "2026-12-24 10:00:00+00", 30m));
        // Manual inside the slice claims; manual created after
        // the period end waits for the next slice (cutoff).
        await OwnerSqlAsync(ManualAdjustmentSql(SeedData.TenantA,
            "ManualDebit", 5m, "2026-12-24 11:00:00+00", "pg-inside"));
        await OwnerSqlAsync(ManualAdjustmentSql(SeedData.TenantA,
            "ManualDebit", 7m, "2027-01-02 11:00:00+00", "pg-after"));

        var generated = await Statements().GenerateDueAsync(
            SeedData.TenantA, SeedData.PlatformUser);
        var statement = Assert.Single(generated.Generated);
        Assert.Equal(35m, statement.PreCreditNetAmount);
        Assert.Equal(1, statement.AccrualCount);
        Assert.Equal(1, statement.AdjustmentCount);

        await using var sub = SubContext();
        var accruals = await sub.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync();
        Assert.Equal(statement.Id,
            accruals.Single(x => x.OrderId == inside).StatementId);
        Assert.Null(accruals.Single(x => x.OrderId == boundary).StatementId);
        Assert.Null(accruals.Single(x => x.OrderId == shadow).StatementId);
        Assert.Null(accruals.Single(x => x.OrderId == otherTenant).StatementId);
        var adjustments = await sub.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync();
        Assert.Equal(statement.Id,
            adjustments.Single(x => x.IdempotencyKey == "pg-inside").StatementId);
        Assert.Null(adjustments.Single(x => x.IdempotencyKey == "pg-after").StatementId);
    }

    [Fact]
    public async Task Bill06Tables_RlsLegs_TenantPlatformSystem()
    {
        RequireAvailable();
        var statementA = Guid.NewGuid();
        var statementB = Guid.NewGuid();
        var creditA = Guid.NewGuid();
        var creditB = Guid.NewGuid();
        await OwnerSqlAsync(
            StatementSql(statementA, SeedData.TenantA, SeedData.SubscriptionA)
            + StatementSql(statementB, SeedData.TenantB, SeedData.SubscriptionB)
            + CreditSql(creditA, SeedData.TenantA, statementA)
            + CreditSql(creditB, SeedData.TenantB, statementB)
            + ApplicationSql(SeedData.TenantA, creditA, statementA, SeedData.InvoiceA)
            + ApplicationSql(SeedData.TenantB, creditB, statementB, SeedData.InvoiceB)
            + $"INSERT INTO subscription.\"SUB_CommissionTenantStates\" "
            + "(\"TenantId\",\"LastStatementPeriodEndUtc\",\"SlicePatternAnchorUtc\","
            + "\"SlicePatternCycle\",\"UpdatedAtUtc\") VALUES "
            + $"('{SeedData.TenantA}',TIMESTAMPTZ '2026-12-31+00',"
            + "TIMESTAMPTZ '2026-12-01+00','Monthly',TIMESTAMPTZ '2027-01-05+00'),"
            + $"('{SeedData.TenantB}',TIMESTAMPTZ '2026-12-31+00',"
            + "TIMESTAMPTZ '2026-12-01+00','Monthly',TIMESTAMPTZ '2027-01-05+00');"
            + "INSERT INTO subscription.\"SUB_CommissionRefundDrives\" "
            + "(\"OrderId\",\"TenantId\",\"CreatedAtUtc\",\"UpdatedAtUtc\",\"AttemptCount\") VALUES "
            + $"(gen_random_uuid(),'{SeedData.TenantA}',now(),now(),0),"
            + $"(gen_random_uuid(),'{SeedData.TenantB}',now(),now(),0);");

        // Tenant scope: own split-policy rows readable, writes
        // refused by policy, refund drives invisible (system-only).
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\""));
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionCredits\""));
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionCreditApplications\""));
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionTenantStates\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionRefundDrives\""));
            Assert.Equal(0, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionStatements\" SET \"Status\" = \"Status\""));
            Assert.Equal(0, await ExecAsync(c, t,
                "DELETE FROM subscription.\"SUB_CommissionStatements\""));
        }, tenant: SeedData.TenantA);

        var insertRefused = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync(async (c, t) =>
            {
                await ExecAsync(c, t, StatementSql(Guid.NewGuid(),
                    SeedData.TenantA, SeedData.SubscriptionA, suffix: "tenant-insert"));
            }, tenant: SeedData.TenantA));
        Assert.Equal("42501", insertRefused.SqlState);

        // No context: fail closed everywhere.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionRefundDrives\""));
        });

        // Platform reads across tenants; system drives markers.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(2, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionRefundDrives\""));
        }, platform: true);

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(2, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionRefundDrives\""));
            Assert.Equal(2, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionRefundDrives\" "
                + "SET \"AttemptCount\" = \"AttemptCount\" + 1"));
        }, system: true);
    }

    [Fact]
    public async Task CreditSchemaShapes_XorCompositeFkInvoiceLineIdempotency()
    {
        RequireAvailable();
        var statementA = Guid.NewGuid();
        var creditA = Guid.NewGuid();
        var creditB = Guid.NewGuid();
        var statementB = Guid.NewGuid();
        await OwnerSqlAsync(
            StatementSql(statementA, SeedData.TenantA, SeedData.SubscriptionA)
            + StatementSql(statementB, SeedData.TenantB, SeedData.SubscriptionB)
            + CreditSql(creditA, SeedData.TenantA, statementA)
            + CreditSql(creditB, SeedData.TenantB, statementB));

        // XOR: statement without invoice refused by check.
        var xor = await Assert.ThrowsAsync<PostgresException>(() => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionCreditApplications\" "
            + "(\"Id\",\"TenantId\",\"CreditId\",\"StatementId\",\"Amount\",\"CreatedAtUtc\") "
            + $"VALUES (gen_random_uuid(),'{SeedData.TenantA}','{creditA}',"
            + $"'{statementA}',5,now());"));
        Assert.Equal("23514", xor.SqlState);

        // Composite FK: tenant A application over tenant B credit
        // refused even with A's own statement/invoice.
        var crossTenant = await Assert.ThrowsAsync<PostgresException>(() =>
            OwnerSqlAsync(ApplicationSql(SeedData.TenantA, creditB,
                statementA, SeedData.InvoiceA)));
        Assert.Equal("23503", crossTenant.SqlState);

        // Claim FK: accrual stamped with another tenant's
        // statement refused by the composite FK.
        var orderId = Guid.NewGuid();
        await OwnerSqlAsync(AccrualSql(orderId, SeedData.TenantA,
            "2026-12-24 10:00:00+00", 30m));
        var claimFk = await Assert.ThrowsAsync<PostgresException>(() => OwnerSqlAsync(
            "UPDATE subscription.\"SUB_CommissionAccruals\" "
            + $"SET \"StatementId\" = '{statementB}', \"StatementedAtUtc\" = now() "
            + $"WHERE \"OrderId\" = '{orderId}';"));
        Assert.Equal("23503", claimFk.SqlState);

        // Commission invoice-line shape: Commission kind requires
        // the statement leg; with it, the line inserts.
        var lineShape = await Assert.ThrowsAsync<PostgresException>(() => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_InvoiceLines\" "
            + "(\"Id\",\"InvoiceId\",\"Description\",\"Quantity\",\"UnitPrice\",\"Amount\","
            + "\"LineKind\") VALUES "
            + $"(gen_random_uuid(),'{SeedData.InvoiceA}','Commission',1,30,30,'Commission');"));
        Assert.Equal("23514", lineShape.SqlState);
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_InvoiceLines\" "
            + "(\"Id\",\"InvoiceId\",\"Description\",\"Quantity\",\"UnitPrice\",\"Amount\","
            + "\"LineKind\",\"CommissionStatementId\") VALUES "
            + $"(gen_random_uuid(),'{SeedData.InvoiceA}','Commission',1,30,30,"
            + $"'Commission','{statementA}');");

        // Money-correction conversion idempotency: unique per
        // tenant where set; same key on another tenant is fine.
        await OwnerSqlAsync(MoneyCorrectionSql(SeedData.TenantA, "conv-key"));
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            OwnerSqlAsync(MoneyCorrectionSql(SeedData.TenantA, "conv-key")));
        Assert.Equal("23505", duplicate.SqlState);
        await OwnerSqlAsync(MoneyCorrectionSql(SeedData.TenantB, "conv-key"));
        await OwnerSqlAsync(MoneyCorrectionSql(SeedData.TenantA, null));
        await OwnerSqlAsync(MoneyCorrectionSql(SeedData.TenantA, null));
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private SubscriptionDbContext SubContext()
        => Db!.CreateContext<SubscriptionDbContext>(
            Db.OwnerConnectionString, o => new SubscriptionDbContext(o));

    private CommissionStatementService Statements()
    {
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", SeedData.PlatformUser.ToString()) }, "test")),
            },
        };
        var port = new FactsPort(Db!);
        return new CommissionStatementService(SubContext(), http,
            new FixedTime(GenerationNow), new AllowAllPermissions(),
            new AllowAllScope(), _flags, port, port);
    }

    private async Task OwnerSqlAsync(string sql)
    {
        await using var connection = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task SeedEnablementAsync(Guid tenantId, bool closed)
        => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionEnablements\" "
            + "(\"Id\",\"TenantId\",\"Mode\",\"FromUtc\",\"ToUtc\",\"Reason\","
            + "\"CreatedAtUtc\",\"FinalForceRequested\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','Live',"
            + "TIMESTAMPTZ '2026-12-20 00:00:00+00',"
            + (closed ? "TIMESTAMPTZ '2026-12-25 00:00:00+00'" : "NULL")
            + ",'pg test',TIMESTAMPTZ '2026-12-20 00:00:00+00',false);");

    private static string AccrualSql(Guid orderId, Guid tenantId,
        string completedAt, decimal amount, bool shadow = false)
        => "INSERT INTO subscription.\"SUB_CommissionAccruals\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
            + "\"OrderType\",\"OrderTotal\",\"Currency\",\"RatePercent\",\"RateSource\","
            + "\"CommissionAmount\",\"CompletedAtUtc\",\"AccruedAtUtc\",\"IsShadow\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','{SeedData.BranchA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',3,"
            + $"'RecoveryOverride',{Amount(amount)},TIMESTAMPTZ '{completedAt}',"
            + $"TIMESTAMPTZ '{completedAt}',{(shadow ? "true" : "false")});";

    private static string ManualAdjustmentSql(Guid tenantId, string kind,
        decimal amount, string createdAt, string key)
        => "INSERT INTO subscription.\"SUB_CommissionAdjustments\" "
            + "(\"Id\",\"TenantId\",\"Kind\",\"IdempotencyKey\",\"Amount\",\"Currency\","
            + "\"IsShadow\",\"Reason\",\"CreatedAtUtc\") VALUES "
            + $"(gen_random_uuid(),'{tenantId}','{kind}','{key}',{Amount(amount)},"
            + $"'PKR',false,'pg test',TIMESTAMPTZ '{createdAt}');";

    private static string StatementSql(Guid id, Guid tenantId, Guid subscriptionId,
        string suffix = "")
        => "INSERT INTO subscription.\"SUB_CommissionStatements\" "
            + "(\"Id\",\"TenantId\",\"SubscriptionId\",\"Kind\",\"OperationKey\","
            + "\"PeriodStartUtc\",\"PeriodEndUtc\",\"Currency\",\"GrossCommission\","
            + "\"ReversalTotal\",\"ManualAdjustmentNet\",\"PreCreditNetAmount\","
            + "\"CommissionCreditApplied\",\"OverpaymentCreditApplied\",\"CreditEarned\","
            + "\"AmountDueAtIssue\",\"AccrualCount\",\"AdjustmentCount\","
            + "\"OpenExceptionCountAtIssue\",\"Status\",\"IssuanceState\",\"IssuedAtUtc\") "
            + $"VALUES ('{id}','{tenantId}','{subscriptionId}','Canonical',"
            + $"'pg-statement-{id:N}{suffix}',TIMESTAMPTZ '2026-12-20+00',"
            + "TIMESTAMPTZ '2026-12-31+00','PKR',0,0,0,0,0,0,0,0,0,0,0,"
            + "'Issued','NotRequired',TIMESTAMPTZ '2027-01-05+00');";

    private static string CreditSql(Guid id, Guid tenantId, Guid statementId)
        => "INSERT INTO subscription.\"SUB_CommissionCredits\" "
            + "(\"Id\",\"TenantId\",\"Currency\",\"Amount\",\"SourceKind\","
            + "\"SourceStatementId\",\"CreatedAtUtc\") VALUES "
            + $"('{id}','{tenantId}','PKR',10,'NegativeStatement','{statementId}',now());";

    private static string ApplicationSql(Guid tenantId, Guid creditId,
        Guid statementId, Guid invoiceId)
        => "INSERT INTO subscription.\"SUB_CommissionCreditApplications\" "
            + "(\"Id\",\"TenantId\",\"CreditId\",\"StatementId\",\"InvoiceId\","
            + "\"Amount\",\"CreatedAtUtc\") VALUES "
            + $"(gen_random_uuid(),'{tenantId}','{creditId}','{statementId}',"
            + $"'{invoiceId}',5,now());";

    private static string MoneyCorrectionSql(Guid tenantId, string? key)
        => "INSERT INTO subscription.\"SUB_MoneyCorrections\" "
            + "(\"Id\",\"TenantId\",\"Kind\",\"Amount\",\"Currency\",\"Days\",\"Reason\","
            + "\"Before\",\"After\",\"CreatedAtUtc\",\"IdempotencyKey\","
            + "\"IdempotencyFingerprint\") VALUES "
            + $"(gen_random_uuid(),'{tenantId}','CommissionCreditRefunded',10,'PKR',0,"
            + "'conversion','0','10',now(),"
            + (key is null ? "NULL,NULL" : $"'{key}','fp-{key}'") + ");";

    private static string Amount(decimal value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Mirrors the Integration facts/refund bridge mapping
    /// over the real Orders reader; a fresh Orders context per
    /// call so concurrent race legs never share a context.</summary>
    private sealed class FactsPort(ScratchDatabase db)
        : ICommissionOrderFactsPort, ICommissionRefundFactsPort
    {
        public async Task<CommissionOrderFacts?> GetAsync(
            Guid orderId, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var facts = await new OrderCommissionFactsReader(orders)
                .GetCommissionFactsAsync(orderId, ct);
            return facts is null ? null : Map(facts);
        }

        public async Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCompletedCommissionFactsAsync(
                    fromUtc, afterCompletedAtUtc, afterOrderId, take, ct);
            return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
                page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
        }

        public async Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCompletedCommissionFactsForTenantAsync(
                    tenantId, fromUtc, toUtcExclusive,
                    afterCompletedAtUtc, afterOrderId, take, ct);
            return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
                page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
        }

        public async Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var rows = await new OrderCommissionFactsReader(orders)
                .GetCommissionRefundsForOrderAsync(orderId, ct);
            return rows.Select(MapRefund).ToList();
        }

        public async Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCommissionRefundsAsync(
                    fromUtc, afterRefundedAtUtc, afterOrderPaymentId, take, ct);
            return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
                page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
        }

        public async Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCommissionRefundsForTenantAsync(
                    tenantId, fromUtc, afterRefundedAtUtc, afterOrderPaymentId,
                    take, ct);
            return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
                page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
        }

        private static CommissionOrderFacts Map(OrderCommissionFactsDto f) => new(
            f.OrderId, f.TenantId, f.StoreId, f.BranchId, f.OrderNumber,
            f.Channel, f.OrderType, f.Total, f.Currency, f.CompletedAtUtc);

        private static CommissionRefundFacts MapRefund(OrderCommissionRefundDto f) => new(
            f.OrderPaymentId, f.OrderId, f.TenantId, f.BranchId, f.RefundedAmount,
            f.CumulativeRefunded, f.RefundedAtUtc, f.OrderTotal, f.Currency,
            f.CompletedAtUtc);
    }

    private sealed class Flags : IFeatureFlagEvaluator
    {
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Development", 1,
                new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] = true,
                }));
    }

    private sealed class AllowAllPermissions : ISubscriptionPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission,
            CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasFreshPermissionAsync(string permission,
            CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasPlatformPermissionAsync(string permission,
            CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class AllowAllScope : ICommissionScopeDirectory
    {
        public Task<bool> TenantExistsAsync(Guid tenantId,
            CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

/// <summary>
/// BILL-06 migration Down discipline (BILL-02 §12.2): pre-live
/// rollback only. With a statement row present the Down refuses
/// and leaves the tables intact; on an empty database it
/// succeeds, and re-applying Up restores the five tables with
/// FORCE RLS and backfills refund-drive markers for existing
/// accruals (operational completeness repair, no financial
/// rows created). Own class = own scratch database, so the
/// destructive leg cannot touch other fixtures.
/// </summary>
public sealed class CommissionStatementsMigrationDownPgTests : PgSecurityTestBase
{
    private const string PreviousMigration =
        "20261225094116_AddCommissionAdjustments";

    private SubscriptionDbContext HistoryContext()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseNpgsql(Db!.OwnerConnectionString, npgsql => npgsql.MigrationsHistoryTable(
                SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema))
            .Options;
        return new SubscriptionDbContext(options);
    }

    [Fact]
    public async Task Down_WithStatementRow_RefusesAndLeavesTablesIntact()
    {
        RequireAvailable();
        await using (var connection = await Db!.OpenOwnerAsync())
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO subscription.\"SUB_CommissionStatements\" "
                + "(\"Id\",\"TenantId\",\"SubscriptionId\",\"Kind\",\"OperationKey\","
                + "\"PeriodStartUtc\",\"PeriodEndUtc\",\"Currency\",\"GrossCommission\","
                + "\"ReversalTotal\",\"ManualAdjustmentNet\",\"PreCreditNetAmount\","
                + "\"CommissionCreditApplied\",\"OverpaymentCreditApplied\",\"CreditEarned\","
                + "\"AmountDueAtIssue\",\"AccrualCount\",\"AdjustmentCount\","
                + "\"OpenExceptionCountAtIssue\",\"Status\",\"IssuanceState\",\"IssuedAtUtc\") "
                + $"VALUES (gen_random_uuid(),'{SeedData.TenantA}','{SeedData.SubscriptionA}',"
                + "'Canonical','pg-down-statement',TIMESTAMPTZ '2026-12-20+00',"
                + "TIMESTAMPTZ '2026-12-31+00','PKR',0,0,0,0,0,0,0,0,0,0,0,"
                + "'Issued','NotRequired',TIMESTAMPTZ '2027-01-05+00')", connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        var refusal = await Assert.ThrowsAnyAsync<Exception>(
            () => migrator.MigrateAsync(PreviousMigration));
        Assert.Contains("down refused", refusal.ToString(),
            StringComparison.OrdinalIgnoreCase);

        await using var check = await Db.OpenOwnerAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\"", check);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Down_Empty_Succeeds_UpRestoresForceRlsAndBackfillsMarkers()
    {
        RequireAvailable();
        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        // An accrual standing before BILL-06: its refund-drive
        // obligation must be backfilled by Up.
        var orderId = Guid.NewGuid();
        await using (var connection = await Db!.OpenOwnerAsync())
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO subscription.\"SUB_CommissionAccruals\" "
                + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
                + "\"OrderType\",\"OrderTotal\",\"Currency\",\"RatePercent\",\"RateSource\","
                + "\"CommissionAmount\",\"CompletedAtUtc\",\"AccruedAtUtc\",\"IsShadow\") "
                + $"VALUES (gen_random_uuid(),'{SeedData.TenantA}','{SeedData.BranchA}',"
                + $"'{orderId}','DK-pg-backfill','Staff','Takeaway',1000,'PKR',3,"
                + "'RecoveryOverride',30,TIMESTAMPTZ '2026-12-24+00',"
                + "TIMESTAMPTZ '2026-12-24+00',false)", connection);
            await command.ExecuteNonQueryAsync();
        }

        await migrator.MigrateAsync();

        await using var check = await Db.OpenOwnerAsync();
        await using (var forced = new NpgsqlCommand(
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n "
            + "ON n.oid = c.relnamespace WHERE n.nspname = 'subscription' "
            + "AND c.relname IN ('SUB_CommissionStatements',"
            + "'SUB_CommissionTenantStates','SUB_CommissionCredits',"
            + "'SUB_CommissionCreditApplications','SUB_CommissionRefundDrives') "
            + "AND c.relrowsecurity AND c.relforcerowsecurity", check))
        {
            Assert.Equal(5L, (long)(await forced.ExecuteScalarAsync())!);
        }
        await using (var marker = new NpgsqlCommand(
            "SELECT count(*) FROM subscription.\"SUB_CommissionRefundDrives\" "
            + $"WHERE \"OrderId\" = '{orderId}' AND \"TenantId\" = '{SeedData.TenantA}'",
            check))
        {
            Assert.Equal(1L, (long)(await marker.ExecuteScalarAsync())!);
        }
        // Backfill created no financial rows.
        await using (var statements = new NpgsqlCommand(
            "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\"", check))
        {
            Assert.Equal(0L, (long)(await statements.ExecuteScalarAsync())!);
        }
    }
}
