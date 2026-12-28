using System.Data.Common;
using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// BILL-07 PostgreSQL proofs (D-174, BILL-02 §7.2/§8/§12, gates
/// T63-T76) that SQLite cannot arbitrate: concurrent generate-due
/// issuing exactly one commission invoice with credit FIFO applied
/// exactly once under the enablement + per-tenant money advisory
/// locks; the pre-BILL-07 PendingIssuance backlog draining exactly
/// once under concurrency; one overpayment-credit balance never
/// spent twice across commission issuance vs subscription renewal
/// invoice creation (the §8.5.3 money lock on both paths);
/// stranded-credit conversion races (same key exactly once,
/// different keys never overdraw); the settlement purpose gate on
/// PostgreSQL (commission cash settlement leaves the subscription
/// row untouched); and app-role generation under platform/system
/// RLS scope (the #15 RequirePlatformScopePermission shape,
/// including the system-only refund-drive marker table) vs
/// tenant-scope refusal. Seed episode anchor 2026-12-01 monthly,
/// enablement from 2026-12-20, generation at 2027-01-05 — the
/// CommissionStatementPgTests fixture shape. Env-gated like the
/// rest of this suite (NOT EXECUTED without a server).
/// </summary>
public sealed class CommissionIssuancePgTests : PgSecurityTestBase
{
    private static readonly DateTimeOffset GenerationNow =
        new(2027, 1, 5, 10, 0, 0, TimeSpan.Zero);
    private readonly Flags _flags = new();

    [Fact]
    public async Task ConcurrentGenerateDue_IssuesOnce_CreditFifoExactlyOnce()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        for (var i = 0; i < 4; i++)
            await OwnerSqlAsync(AccrualSql(Guid.NewGuid(), SeedData.TenantA,
                "2026-12-24 10:00:00+00", amount: 25m));
        // Net 100; commission credit 60, overpayment credit 30.
        await SeedCommissionCreditAsync(SeedData.TenantA,
            SeedData.SubscriptionA, 60m);
        await SeedOverpaymentCreditAsync(SeedData.TenantA,
            SeedData.SubscriptionA, SeedData.InvoiceA, 30m);

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().GenerateDueAsync(SeedData.TenantA,
                new CommissionGenerateDueRequest(IdempotencyKey: "pg-gen-1"));
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Failure?.Message));
        Assert.Equal(1, results.Sum(x => x.Value!.Generated.Count));
        Assert.Equal(1, results.Count(x => x.Value!.Changed));

        await using var sub = SubContext();
        var statement = Assert.Single(await sub.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PreCreditNetAmount == 100m).ToListAsync());
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.Equal(60m, statement.CommissionCreditApplied);
        Assert.Equal(30m, statement.OverpaymentCreditApplied);
        Assert.Equal(10m, statement.AmountDueAtIssue);
        var invoice = Assert.Single(await sub.Invoices.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.Purpose == "Commission").ToListAsync());
        Assert.Equal(statement.InvoiceId, invoice.Id);
        Assert.Equal(100m, invoice.Total);
        Assert.Equal(90m, invoice.Paid);
        var applications = await sub.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking().ToListAsync();
        Assert.Equal(60m, applications.Sum(x => x.Amount));
        var applied = await sub.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Kind == MoneyCorrectionKind.CreditApplied)
            .ToListAsync();
        Assert.Equal(30m, applied.Sum(x => x.Amount));
        Assert.All(applied, x => Assert.Equal(invoice.Id, x.InvoiceId));
    }

    [Fact]
    public async Task ConcurrentPendingIssuanceDrain_ExactlyOnce()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        var statementId = Guid.NewGuid();
        await OwnerSqlAsync(PendingStatementSql(statementId, SeedData.TenantA,
            SeedData.SubscriptionA, 120m));
        await SeedCommissionCreditAsync(SeedData.TenantA,
            SeedData.SubscriptionA, 50m);

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().GenerateDueAsync(SeedData.TenantA,
                new CommissionGenerateDueRequest());
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.IsSuccess, r.Failure?.Message));

        await using var sub = SubContext();
        var statement = await sub.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == statementId);
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.Equal(50m, statement.CommissionCreditApplied);
        Assert.Equal(70m, statement.AmountDueAtIssue);
        var invoice = Assert.Single(await sub.Invoices.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.Purpose == "Commission").ToListAsync());
        Assert.Equal(statement.InvoiceId, invoice.Id);
        Assert.Equal(50m, invoice.Paid);
        Assert.Equal(50m, (await sub.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Sum(x => x.Amount));
        Assert.Single(await sub.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "commission.invoice_issued")
            .ToListAsync());
    }

    [Fact]
    public async Task CreditDoubleSpend_CommissionIssuanceVsRenewal_OneSpend()
    {
        RequireAvailable();
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        // Renewal prerequisites on the seed fixture: plan version
        // effective, seed invoice settled (no open bill), period
        // end set so renewal prices the next cycle.
        await OwnerSqlAsync(
            "UPDATE subscription.\"SUB_Plans\" SET \"Status\" = 'Published';"
            + "UPDATE subscription.\"SUB_PlanVersions\" SET "
            + "\"EffectiveAtUtc\" = TIMESTAMPTZ '2026-12-01+00', "
            + "\"PublishedAtUtc\" = TIMESTAMPTZ '2026-12-01+00';"
            + "UPDATE subscription.\"SUB_Invoices\" SET \"Status\" = 'Paid', "
            + $"\"Paid\" = \"Total\" WHERE \"Id\" = '{SeedData.InvoiceA}';"
            + "UPDATE subscription.\"SUB_Subscriptions\" SET "
            + "\"CurrentPeriodEndsAtUtc\" = TIMESTAMPTZ '2026-12-31+00' "
            + $"WHERE \"Id\" = '{SeedData.SubscriptionA}';");
        // One overpayment balance of 100; commission bill 80 and a
        // renewal bill of 1000 race to spend it.
        await SeedOverpaymentCreditAsync(SeedData.TenantA,
            SeedData.SubscriptionA, SeedData.InvoiceA, 100m);
        var statementId = Guid.NewGuid();
        await OwnerSqlAsync(PendingStatementSql(statementId, SeedData.TenantA,
            SeedData.SubscriptionA, 80m));

        using var gate = new ManualResetEventSlim(false);
        var generate = Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().GenerateDueAsync(SeedData.TenantA,
                new CommissionGenerateDueRequest());
        });
        var renew = Task.Run(async () =>
        {
            gate.Wait();
            return await Subscriptions().RenewAsync();
        });
        gate.Set();
        var generated = await generate;
        var renewed = await renew;
        Assert.True(generated.IsSuccess, generated.Failure?.Message);
        Assert.True(renewed.IsSuccess, renewed.Failure?.Message);

        await using var sub = SubContext();
        var applied = await sub.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Kind == MoneyCorrectionKind.CreditApplied)
            .ToListAsync();
        // The balance is spent exactly once in total, whichever
        // path won the money lock first.
        Assert.Equal(100m, applied.Sum(x => x.Amount));
        var commission = Assert.Single(await sub.Invoices
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Purpose == "Commission").ToListAsync());
        var renewal = await sub.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == renewed.Value!.Id);
        Assert.Equal(100m, commission.Paid + renewal.Paid);
        var statement = await sub.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == statementId);
        Assert.Equal(80m - commission.Paid, statement.AmountDueAtIssue);
        Assert.Equal(commission.Paid, statement.OverpaymentCreditApplied);
    }

    [Fact]
    public async Task ConversionRace_SameKeyOnce_DifferentKeysNoOverdraw()
    {
        RequireAvailable();
        // No Live interval seeded: credit is stranded.
        await SeedCommissionCreditAsync(SeedData.TenantA,
            SeedData.SubscriptionA, 100m);
        var request = new CommissionCreditConversionRequest(
            60m, "shop closed", "pg-conv-1");

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Statements().ConvertCommissionCreditAsync(
                SeedData.TenantA, request);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.IsSuccess, r.Failure?.Message));
        Assert.Equal(1, results.Count(x => x.Value!.Changed));
        Assert.Single(results.Select(x => x.Value!.Correction.Id).Distinct());

        // Remaining 40; two different keys race for 30 each.
        using var gate2 = new ManualResetEventSlim(false);
        var race = new[] { "pg-conv-2", "pg-conv-3" }.Select(key =>
            Task.Run(async () =>
            {
                gate2.Wait();
                return await Statements().ConvertCommissionCreditAsync(
                    SeedData.TenantA,
                    new CommissionCreditConversionRequest(30m, "rest", key));
            })).ToArray();
        gate2.Set();
        var outcomes = await Task.WhenAll(race);
        Assert.Equal(1, outcomes.Count(x => x.IsSuccess));
        Assert.Equal("subscription.commission_credit_insufficient",
            outcomes.Single(x => !x.IsSuccess).Failure!.Code);

        await using var sub = SubContext();
        Assert.Equal(90m, (await sub.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Sum(x => x.Amount));
        Assert.Equal(2, await sub.MoneyCorrections.IgnoreQueryFilters()
            .CountAsync(x => x.Kind
                == MoneyCorrectionKind.CommissionCreditRefunded));
        Assert.Empty(await sub.MoneyCorrections.IgnoreQueryFilters()
            .Where(x => x.Kind == MoneyCorrectionKind.CreditRefunded)
            .ToListAsync());
    }

    [Fact]
    public async Task PurposeGate_CommissionCashSettlement_SubscriptionUntouched()
    {
        RequireAvailable();
        var statementId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        // FK order: statement pending -> invoice + line -> stamp
        // Issued (the production issuance transition shape).
        await OwnerSqlAsync(
            PendingStatementSql(statementId, SeedData.TenantA,
                SeedData.SubscriptionA, 595m)
            + CommissionInvoiceSql(invoiceId, SeedData.TenantA,
                SeedData.SubscriptionA, statementId, 595m)
            + "UPDATE subscription.\"SUB_CommissionStatements\" SET "
            + "\"IssuanceState\" = 'Issued', "
            + $"\"InvoiceId\" = '{invoiceId}', "
            + "\"DueAtUtc\" = TIMESTAMPTZ '2027-01-07+00' "
            + $"WHERE \"Id\" = '{statementId}';");

        await using var before = SubContext();
        var snapshot = await before.Subscriptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == SeedData.SubscriptionA);

        var recorded = await Subscriptions().RecordCashPaymentAsync(
            SeedData.TenantA, new RecordCashPaymentRequest(invoiceId, 595m,
                "cash at counter"));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, recorded.Value!.Purpose);

        await using var sub = SubContext();
        var invoice = await sub.Invoices.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == invoiceId);
        Assert.Equal(InvoiceStatus.Paid,
            invoice.Status);
        var after = await sub.Subscriptions.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync(x => x.Id == SeedData.SubscriptionA);
        Assert.Equal(snapshot.Status, after.Status);
        Assert.Equal(snapshot.CurrentPeriodStartsAtUtc,
            after.CurrentPeriodStartsAtUtc);
        Assert.Equal(snapshot.CurrentPeriodEndsAtUtc,
            after.CurrentPeriodEndsAtUtc);
        Assert.Equal(snapshot.AgreedPrice, after.AgreedPrice);
        Assert.Equal(snapshot.PlanVersionId, after.PlanVersionId);
        Assert.Equal(snapshot.GracePeriodDays, after.GracePeriodDays);
        Assert.Equal(snapshot.GraceExtensionDays, after.GraceExtensionDays);
        Assert.Equal(snapshot.TrialEndsAtUtc, after.TrialEndsAtUtc);
        Assert.Equal(snapshot.CancelAtUtc, after.CancelAtUtc);
    }

    [Fact]
    public async Task AppRole_PlatformScopeGeneration_Succeeds_TenantScopeRefused()
    {
        RequireAvailable();
        // Tenant A: due slice + a refund-drive marker on the
        // accrual's order (system-only table leg of the drain).
        await SeedEnablementAsync(SeedData.TenantA, closed: false);
        var orderA = Guid.NewGuid();
        await OwnerSqlAsync(AccrualSql(orderA, SeedData.TenantA,
            "2026-12-24 10:00:00+00", amount: 30m)
            + MarkerSql(orderA, SeedData.TenantA));
        // Tenant B: same shape for the tenant-scope refusal leg.
        await SeedEnablementAsync(SeedData.TenantB, closed: false);
        await OwnerSqlAsync(AccrualSql(Guid.NewGuid(), SeedData.TenantB,
            "2026-12-24 10:00:00+00", amount: 30m, branch: SeedData.BranchB));

        // Platform/system scope as dastarkhwan_app (the #15 filter
        // shape): generation + issuance + marker drive succeed.
        var generated = await Statements(appRole: true, platformScope: true)
            .GenerateDueAsync(SeedData.TenantA,
                new CommissionGenerateDueRequest());
        Assert.True(generated.IsSuccess, generated.Failure?.Message);
        var statement = Assert.Single(generated.Value!.Generated);
        Assert.Equal("Issued", statement.IssuanceState);
        Assert.NotNull(statement.InvoiceId);

        await using var check = SubContext();
        Assert.Equal(0, await check.CommissionRefundDrives
            .IgnoreQueryFilters().CountAsync(x => x.OrderId == orderA));

        // Tenant scope only: statement insert is policy-refused;
        // nothing is created for tenant B.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            Statements(appRole: true, platformScope: false,
                    tenantScope: SeedData.TenantB)
                .GenerateDueAsync(SeedData.TenantB,
                    new CommissionGenerateDueRequest()));
        Assert.Empty(await check.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == SeedData.TenantB)
            .ToListAsync());
        Assert.Empty(await check.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == SeedData.TenantB
                && x.Purpose == "Commission").ToListAsync());
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private SubscriptionDbContext SubContext()
        => Db!.CreateContext<SubscriptionDbContext>(
            Db.OwnerConnectionString, o => new SubscriptionDbContext(o));

    private static HttpContextAccessor Http() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", SeedData.PlatformUser.ToString()) },
                "test")),
        },
    };

    private CommissionStatementService Statements(bool appRole = false,
        bool platformScope = false, Guid? tenantScope = null)
    {
        SubscriptionDbContext context;
        if (!appRole)
        {
            context = SubContext();
        }
        else
        {
            var connectionString = new NpgsqlConnectionStringBuilder(
                Db!.AppConnectionString) { Pooling = false }.ConnectionString;
            context = Db.CreateContext<SubscriptionDbContext>(
                connectionString, o => new SubscriptionDbContext(o),
                new RlsGucInterceptor(platformScope, tenantScope));
        }
        var port = new EmptyPort();
        return new CommissionStatementService(context, Http(),
            new FixedTime(GenerationNow), new AllowAllPermissions(),
            new AllowAllScope(), _flags, port, port);
    }

    private SubscriptionService Subscriptions()
    {
        var tenant = new FixedTenant(SeedData.TenantA);
        var context = Db!.CreateContext<SubscriptionDbContext>(
            Db.OwnerConnectionString,
            o => new SubscriptionDbContext(o, tenant,
                new FixedTime(GenerationNow)));
        return new SubscriptionService(context, tenant, Http(),
            new FixedTime(GenerationNow),
            permissions: new AllowAllPermissions());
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

    private async Task SeedCommissionCreditAsync(Guid tenantId,
        Guid subscriptionId, decimal amount)
    {
        var statementId = Guid.NewGuid();
        await OwnerSqlAsync(
            NegativeStatementSql(statementId, tenantId, subscriptionId, amount)
            + "INSERT INTO subscription.\"SUB_CommissionCredits\" "
            + "(\"Id\",\"TenantId\",\"Currency\",\"Amount\",\"SourceKind\","
            + "\"SourceStatementId\",\"CreatedAtUtc\") VALUES "
            + $"(gen_random_uuid(),'{tenantId}','PKR',{Amount(amount)},"
            + $"'NegativeStatement','{statementId}',"
            + "TIMESTAMPTZ '2026-12-22 00:00:00+00');");
    }

    private async Task SeedOverpaymentCreditAsync(Guid tenantId,
        Guid subscriptionId, Guid invoiceId, decimal amount)
    {
        var paymentId = Guid.NewGuid();
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_ManualPayments\" "
            + "(\"Id\",\"TenantId\",\"InvoiceId\",\"IdempotencyKey\",\"Amount\","
            + "\"Currency\",\"Method\",\"Reference\",\"PaidAtUtc\",\"Status\","
            + "\"Source\",\"ConcurrencyStamp\",\"SubmittedAtUtc\",\"SubmittedBy\","
            + "\"VerifiedAtUtc\",\"VerifiedBy\") VALUES "
            + $"('{paymentId}','{tenantId}','{invoiceId}',"
            + $"'pg-overpay-{paymentId:N}',{Amount(1000m + amount)},'PKR',"
            + $"'Cash','PG-{paymentId.ToString("N")[..12]}',"
            + "TIMESTAMPTZ '2026-12-22 00:00:00+00','Approved',"
            + "'PlatformRecorded',gen_random_uuid(),"
            + "TIMESTAMPTZ '2026-12-22 00:00:00+00',"
            + $"'{SeedData.PlatformUser}',"
            + "TIMESTAMPTZ '2026-12-22 00:00:00+00',"
            + $"'{SeedData.PlatformUser}');"
            + "INSERT INTO subscription.\"SUB_MoneyCorrections\" "
            + "(\"Id\",\"TenantId\",\"SubscriptionId\",\"InvoiceId\",\"PaymentId\","
            + "\"Kind\",\"Amount\",\"Currency\",\"Days\",\"Reason\",\"Before\","
            + "\"After\",\"ActorId\",\"CreatedAtUtc\") VALUES "
            + $"(gen_random_uuid(),'{tenantId}','{subscriptionId}',"
            + $"'{invoiceId}','{paymentId}','OverpaymentCredit',"
            + $"{Amount(amount)},'PKR',0,'overpayment held','seed','seed',"
            + $"'{SeedData.PlatformUser}',"
            + "TIMESTAMPTZ '2026-12-22 00:00:00+00');");
    }

    private static string AccrualSql(Guid orderId, Guid tenantId,
        string completedAt, decimal amount, Guid? branch = null)
        => "INSERT INTO subscription.\"SUB_CommissionAccruals\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
            + "\"OrderType\",\"OrderTotal\",\"Currency\",\"RatePercent\",\"RateSource\","
            + "\"CommissionAmount\",\"CompletedAtUtc\",\"AccruedAtUtc\",\"IsShadow\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','{branch ?? SeedData.BranchA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',3,"
            + $"'RecoveryOverride',{Amount(amount)},TIMESTAMPTZ '{completedAt}',"
            + $"TIMESTAMPTZ '{completedAt}',false);";

    private static string MarkerSql(Guid orderId, Guid tenantId)
        => "INSERT INTO subscription.\"SUB_CommissionRefundDrives\" "
            + "(\"OrderId\",\"TenantId\",\"CreatedAtUtc\",\"UpdatedAtUtc\",\"AttemptCount\") "
            + $"VALUES ('{orderId}','{tenantId}',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',0);";

    private static string StatementColumns =>
        "(\"Id\",\"TenantId\",\"SubscriptionId\",\"Kind\",\"OperationKey\","
        + "\"PeriodStartUtc\",\"PeriodEndUtc\",\"Currency\",\"GrossCommission\","
        + "\"ReversalTotal\",\"ManualAdjustmentNet\",\"PreCreditNetAmount\","
        + "\"CommissionCreditApplied\",\"OverpaymentCreditApplied\",\"CreditEarned\","
        + "\"AmountDueAtIssue\",\"AccrualCount\",\"AdjustmentCount\","
        + "\"OpenExceptionCountAtIssue\",\"Status\",\"IssuanceState\","
        + "\"InvoiceId\",\"DueAtUtc\",\"IssuedAtUtc\","
        + "\"TrialGrossCommission\",\"NonTrialGrossCommission\")";

    private static string PendingStatementSql(Guid id, Guid tenantId,
        Guid subscriptionId, decimal amount)
        => "INSERT INTO subscription.\"SUB_CommissionStatements\" "
            + StatementColumns
            + $" VALUES ('{id}','{tenantId}','{subscriptionId}','Canonical',"
            + $"'pg-pending-{id:N}',TIMESTAMPTZ '2026-11-20+00',"
            + "TIMESTAMPTZ '2026-12-20+00','PKR',"
            + $"{Amount(amount)},0,0,{Amount(amount)},0,0,0,{Amount(amount)},"
            // CT-02 (D-176): raw seed bypasses DeriveStatementTrialSplit,
            // so stamp the split explicitly — seeded gross is non-trial,
            // matching the migration backfill; TrialSplit check foots.
            + "4,0,0,'Issued','PendingIssuance',NULL,NULL,"
            + $"TIMESTAMPTZ '2026-12-20+00',0,{Amount(amount)});";

    private static string NegativeStatementSql(Guid id, Guid tenantId,
        Guid subscriptionId, decimal amount)
        => "INSERT INTO subscription.\"SUB_CommissionStatements\" "
            + StatementColumns
            + $" VALUES ('{id}','{tenantId}','{subscriptionId}','Canonical',"
            + $"'pg-negative-{id:N}',TIMESTAMPTZ '2026-11-01+00',"
            + "TIMESTAMPTZ '2026-12-01+00','PKR',"
            + $"0,{Amount(amount)},0,{Amount(-amount)},0,0,{Amount(amount)},0,"
            + "0,1,0,'Issued','NotRequired',NULL,NULL,"
            + "TIMESTAMPTZ '2026-12-22+00',0,0);";

    private static string CommissionInvoiceSql(Guid id, Guid tenantId,
        Guid subscriptionId, Guid statementId, decimal amount)
        => "INSERT INTO subscription.\"SUB_Invoices\" "
            + "(\"Id\",\"TenantId\",\"SubscriptionId\",\"Number\",\"OperationKey\","
            + "\"Purpose\",\"Status\",\"Currency\",\"Subtotal\",\"Total\",\"Paid\","
            + "\"PeriodStartUtc\",\"PeriodEndUtc\",\"IssuedAtUtc\",\"DueAtUtc\","
            + "\"ConcurrencyStamp\") VALUES "
            + $"('{id}','{tenantId}','{subscriptionId}',"
            + $"'DK-20270105-{id:N}','commission-invoice:{statementId:N}',"
            + "'Commission','Issued','PKR',"
            + $"{Amount(amount)},{Amount(amount)},0,"
            + "TIMESTAMPTZ '2026-12-20+00',TIMESTAMPTZ '2026-12-31+00',"
            + "TIMESTAMPTZ '2027-01-05+00',TIMESTAMPTZ '2027-01-07+00',"
            + "gen_random_uuid());"
            + "INSERT INTO subscription.\"SUB_InvoiceLines\" "
            + "(\"Id\",\"InvoiceId\",\"Description\",\"Quantity\",\"UnitPrice\","
            + "\"Amount\",\"LineKind\",\"CommissionStatementId\") VALUES "
            + $"(gen_random_uuid(),'{id}','Commission 2026-12-20 to 2026-12-31 "
            + $"(20 orders)',1,{Amount(amount)},{Amount(amount)},'Commission',"
            + $"'{statementId}');";

    private static string Amount(decimal value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Session GUCs exactly as the platform-scope filter +
    /// RLS session sync present them (platform admin + system), or
    /// tenant-only for the refusal leg. Pooling is off on the app
    /// connection string so GUCs cannot leak between legs.</summary>
    private sealed class RlsGucInterceptor(bool platformScope, Guid? tenantScope)
        : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection,
            ConnectionEndEventData eventData, CancellationToken cancellationToken)
        {
            var sql = platformScope
                ? "SELECT set_config('app.is_platform_admin','true',false),"
                    + " set_config('app.is_system','true',false),"
                    + $" set_config('app.current_user_id','{SeedData.PlatformUser}',false)"
                : $"SELECT set_config('app.current_tenant_id','{tenantScope}',false),"
                    + $" set_config('app.current_user_id','{SeedData.UserA}',false)";
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await base.ConnectionOpenedAsync(connection, eventData,
                cancellationToken);
        }
    }

    private sealed class EmptyPort
        : ICommissionOrderFactsPort, ICommissionRefundFactsPort
    {
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult<CommissionOrderFacts?>(null);
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Array.Empty<CommissionRefundFacts>());
        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
    }

    private sealed class Flags : IFeatureFlagEvaluator
    {
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Development", 1, new Dictionary<string, bool>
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

    private sealed class FixedTenant(Guid id) : ICurrentTenant
    {
        public Guid? Id { get; } = id;
        public bool IsResolved => true;
        public Guid RequiredId => id;
        public IDisposable Change(Guid? tenantId) => new Noop();
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

/// <summary>
/// BILL-07 tightening migration discipline (BILL-02 §12.2):
/// SourceStatementId NOT NULL + AmountDueAtIssue formula check.
/// Up preflight refuses (never repairs) a null-source credit row;
/// Down refuses once financial rows exist; empty Down/Up round
/// trips and restores NOT NULL + the check. Own class = own
/// scratch database.
/// </summary>
public sealed class CommissionIssuanceMigrationPgTests : PgSecurityTestBase
{
    private const string PreviousMigration =
        "20261225102310_AddCommissionStatementsAndCredits";

    private SubscriptionDbContext HistoryContext()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseNpgsql(Db!.OwnerConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable(
                    SubscriptionDbContext.MigrationsHistoryTable,
                    SubscriptionDbContext.Schema))
            .Options;
        return new SubscriptionDbContext(options);
    }

    private async Task OwnerSqlAsync(string sql)
    {
        await using var connection = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Up_NullSourceCredit_Refuses_ThenCleanUpApplies()
    {
        RequireAvailable();
        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        // Pre-tightening shape: a credit row with no source.
        var creditId = Guid.NewGuid();
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionCredits\" "
            + "(\"Id\",\"TenantId\",\"Currency\",\"Amount\",\"SourceKind\","
            + "\"SourceStatementId\",\"CreatedAtUtc\") VALUES "
            + $"('{creditId}','{SeedData.TenantA}','PKR',10,"
            + "'NegativeStatement',NULL,now());");

        var refusal = await Assert.ThrowsAnyAsync<Exception>(
            () => migrator.MigrateAsync());
        Assert.Contains("up refused", refusal.ToString(),
            StringComparison.OrdinalIgnoreCase);

        // Operator resolves the row; Up then applies cleanly.
        await OwnerSqlAsync(
            $"DELETE FROM subscription.\"SUB_CommissionCredits\" "
            + $"WHERE \"Id\" = '{creditId}';");
        await migrator.MigrateAsync();
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM information_schema.columns "
            + "WHERE table_schema = 'subscription' "
            + "AND table_name = 'SUB_CommissionCredits' "
            + "AND column_name = 'SourceStatementId' "
            + "AND is_nullable = 'NO'"));
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM pg_constraint "
            + "WHERE conname = 'CK_SUB_CommissionStatements_AmountDueAtIssue'"));
    }

    [Fact]
    public async Task Down_WithFinancialRows_Refuses_EmptyDownUpRoundTrips()
    {
        RequireAvailable();
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionStatements\" "
            + "(\"Id\",\"TenantId\",\"SubscriptionId\",\"Kind\",\"OperationKey\","
            + "\"PeriodStartUtc\",\"PeriodEndUtc\",\"Currency\",\"GrossCommission\","
            + "\"ReversalTotal\",\"ManualAdjustmentNet\",\"PreCreditNetAmount\","
            + "\"CommissionCreditApplied\",\"OverpaymentCreditApplied\","
            + "\"CreditEarned\",\"AmountDueAtIssue\",\"AccrualCount\","
            + "\"AdjustmentCount\",\"OpenExceptionCountAtIssue\",\"Status\","
            + "\"IssuanceState\",\"IssuedAtUtc\") VALUES "
            + $"(gen_random_uuid(),'{SeedData.TenantA}',"
            + $"'{SeedData.SubscriptionA}','Canonical','pg-tighten-down',"
            + "TIMESTAMPTZ '2026-12-20+00',TIMESTAMPTZ '2026-12-31+00','PKR',"
            + "0,0,0,0,0,0,0,0,0,0,0,'Issued','NotRequired',"
            + "TIMESTAMPTZ '2027-01-05+00');");

        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        var refusal = await Assert.ThrowsAnyAsync<Exception>(
            () => migrator.MigrateAsync(PreviousMigration));
        Assert.Contains("down refused", refusal.ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM subscription.\"SUB_CommissionStatements\""));

        await OwnerSqlAsync(
            "DELETE FROM subscription.\"SUB_CommissionStatements\" "
            + "WHERE \"OperationKey\" = 'pg-tighten-down';");
        await migrator.MigrateAsync(PreviousMigration);
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM information_schema.columns "
            + "WHERE table_schema = 'subscription' "
            + "AND table_name = 'SUB_CommissionCredits' "
            + "AND column_name = 'SourceStatementId' "
            + "AND is_nullable = 'YES'"));
        await migrator.MigrateAsync();
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM information_schema.columns "
            + "WHERE table_schema = 'subscription' "
            + "AND table_name = 'SUB_CommissionCredits' "
            + "AND column_name = 'SourceStatementId' "
            + "AND is_nullable = 'NO'"));
    }
}
