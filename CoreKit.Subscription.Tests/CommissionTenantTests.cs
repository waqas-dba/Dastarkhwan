using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// BILL-08 tenant commission backend (D-174, BILL-02 §9.2):
/// summary/effective-rate/statements/accruals for the resolved
/// tenant only. Pins: current-period definitions (slice start
/// vs Live From vs watermark), accrued-unbilled sign footing,
/// outstanding split by purpose, credit balances, shadow never
/// tenant-visible, flag-off paused (figures labelled, never
/// zeroed), cross-tenant statement/branch 404, no
/// subscription.view (branch-manager shape) 403 on all five,
/// tenant-safe adjustment labels (never internal Reason/actor),
/// and Purpose populated on payment submit/withdraw replays.
/// SQLite harness leg; the same facts run on PostgreSQL when
/// ConnectionStrings__Default is set (TestDb scratch database).
/// </summary>
public sealed class CommissionTenantTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly Guid _otherBranchId = Guid.NewGuid();
    private readonly FakeFlags _flags = new();
    private readonly FakeScopeDirectory _scope = new();

    public CommissionTenantTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _tenant.Id = _tenantId;
        _scope.Branches.Add((_tenantId, _branchId));
        _scope.Branches.Add((_otherTenantId, _otherBranchId));
        _flags.On.Add(_tenantId);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private CommissionTenantService TenantService(
        params string[] permissions)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: permissions),
            _scope, _flags);

    private CommissionTenantService Viewer()
        => TenantService(SubscriptionPermissionNames.View);

    // ------------------------------------------------------------------
    // Seeds
    // ------------------------------------------------------------------

    private Guid SeedEpisode(Guid tenantId, decimal? planRate = 2m,
        DateTime? startsAt = null,
        BillingCycle cycle = BillingCycle.Monthly,
        DateTime? currentPeriodStartsAt = null,
        DateTime? cancelledAt = null,
        SubscriptionStatus status = SubscriptionStatus.Active)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Premium v1", MonthlyPrice = 5000, AnnualPrice = 50000,
            Currency = "PKR", GracePeriodDays = 7,
            Status = PlanStatus.Published, CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
            CommissionRatePercent = planRate,
        };
        var start = startsAt ?? T0.AddDays(-40);
        var periodStart = currentPeriodStartsAt ?? start;
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status,
            BillingCycle = cycle, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, GracePeriodDays = 7,
            StartsAtUtc = start, CurrentPeriodStartsAtUtc = periodStart,
            CurrentPeriodEndsAtUtc = periodStart.AddDays(
                cycle == BillingCycle.Annual ? 365 : 30),
            CancelledAtUtc = cancelledAt,
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private void SeedRate(CommissionRateScope scope, Guid? tenantId,
        Guid? branchId, decimal percent, DateTime? from = null)
    {
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = scope, TenantId = tenantId,
            BranchId = branchId, RatePercent = percent,
            EffectiveFromUtc = from ?? T0.AddDays(-10),
            Reason = "internal operator note — never tenant-visible",
            CreatedBy = _actor, CreatedAtUtc = T0.AddDays(-10),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void SeedEnablement(Guid tenantId, string mode, DateTime from)
    {
        _db.CommissionEnablements.Add(new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Mode = mode,
            FromUtc = from, Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = from,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private Guid SeedAccrual(Guid tenantId, Guid branchId, string orderNumber,
        DateTime completedAt, decimal orderTotal, decimal commission,
        decimal rate = 3m, string source = "Tenant", bool shadow = false,
        Guid? statementId = null, string channel = "Storefront",
        string orderType = "Delivery")
    {
        var accrual = new CommissionAccrual
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
            OrderId = Guid.NewGuid(), OrderNumber = orderNumber,
            Channel = channel, OrderType = orderType,
            OrderTotal = orderTotal, Currency = "PKR", RatePercent = rate,
            RateSource = source,
            RateId = source is "PlanVersion" or "RecoveryOverride"
                ? null : SeedPlaceholderRate(tenantId),
            CommissionAmount = commission, CompletedAtUtc = completedAt,
            AccruedAtUtc = completedAt, IsShadow = shadow,
        };
        _db.CommissionAccruals.Add(accrual);
        _db.SaveChanges();
        if (statementId is not null)
        {
            // Save guard: the claim stamp is an update, never a
            // creation shape.
            accrual.StatementId = statementId;
            accrual.StatementedAtUtc = T0.AddDays(-9);
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
        return accrual.Id;
    }

    /// <summary>RateId is FK-backed; seed a future-dated tenant
    /// rate that can never win resolution at T0.</summary>
    private readonly Dictionary<Guid, Guid> _placeholderRates = new();

    private Guid SeedPlaceholderRate(Guid tenantId)
    {
        if (_placeholderRates.TryGetValue(tenantId, out var cached))
            return cached;
        var existing = _db.CommissionRates.IgnoreQueryFilters()
            .AsNoTracking().Where(x => x.TenantId == tenantId)
            .Select(x => (Guid?)x.Id).FirstOrDefault();
        if (existing is { } id)
            return _placeholderRates[tenantId] = id;
        var rate = new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Tenant,
            TenantId = tenantId, RatePercent = 3m,
            EffectiveFromUtc = T0.AddDays(365), Reason = "seed placeholder",
            CreatedBy = _actor, CreatedAtUtc = T0,
        };
        _db.CommissionRates.Add(rate);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return _placeholderRates[tenantId] = rate.Id;
    }

    private void SeedAdjustment(Guid tenantId, string kind, decimal amount,
        Guid? accrualId = null, Guid? branchId = null, Guid? orderId = null,
        Guid? statementId = null, bool shadow = false)
    {
        var adjustment = new CommissionAdjustment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Kind = kind,
            Amount = amount, Currency = "PKR", IsShadow = shadow,
            BranchId = branchId, AccrualId = accrualId, OrderId = orderId,
            OrderPaymentId = kind == CommissionAdjustmentKinds.RefundReversal
                ? Guid.NewGuid() : null,
            RefundedAmount = kind == CommissionAdjustmentKinds.RefundReversal
                ? 1000m : null,
            CumulativeRefundedAfter =
                kind == CommissionAdjustmentKinds.RefundReversal ? 1000m : null,
            CumulativeReversedAfter =
                kind == CommissionAdjustmentKinds.RefundReversal ? amount : null,
            Reason = kind == CommissionAdjustmentKinds.RefundReversal
                ? null : "internal correction reason — never tenant-visible",
            ActorId = _actor,
            IdempotencyKey = kind == CommissionAdjustmentKinds.RefundReversal
                ? null : $"seed-{Guid.NewGuid():N}",
            CreatedAtUtc = T0.AddDays(-2),
        };
        _db.CommissionAdjustments.Add(adjustment);
        _db.SaveChanges();
        if (statementId is not null)
        {
            adjustment.StatementId = statementId;
            adjustment.StatementedAtUtc = T0.AddDays(-9);
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
    }

    private Guid SeedInvoice(Guid tenantId, Guid subscriptionId, string purpose,
        decimal total, decimal paid, DateTime? dueAt = null)
    {
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = subscriptionId,
            Number = $"DK-20261225-{Guid.NewGuid():N}"[..24],
            OperationKey = $"seed:{Guid.NewGuid():N}", Purpose = purpose,
            IssuedAtUtc = T0.AddDays(-9), DueAtUtc = dueAt ?? T0.AddDays(5),
            PeriodStartUtc = T0.AddDays(-40), PeriodEndUtc = T0.AddDays(-10),
            Currency = "PKR", Subtotal = total, Total = total, Paid = paid,
            Status = InvoiceStatus.Issued,
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = "Seed bill", Quantity = 1, UnitPrice = total,
            Amount = total, LineKind = "Subscription",
        });
        _db.Invoices.Add(invoice);
        if (purpose is not (InvoicePurposes.Initial or InvoicePurposes.Renewal
                or InvoicePurposes.PlanChange or InvoicePurposes.Commission))
        {
            // Legacy row predating CK_SUB_Invoices_Purpose: bypass
            // the check for this insert only (P1-3 precedent).
            if (_testDb.IsPostgres)
                _db.Database.ExecuteSqlRaw(
                    "ALTER TABLE subscription.\"SUB_Invoices\" "
                    + "DROP CONSTRAINT \"CK_SUB_Invoices_Purpose\"");
            else
                _db.Database.ExecuteSqlRaw(
                    "PRAGMA ignore_check_constraints = ON");
            try { _db.SaveChanges(); }
            finally
            {
                if (!_testDb.IsPostgres)
                    _db.Database.ExecuteSqlRaw(
                        "PRAGMA ignore_check_constraints = OFF");
            }
        }
        else
        {
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
        return invoice.Id;
    }

    private void SeedState(DateTime? watermark, DateTime anchor,
        string cycle)
    {
        _db.CommissionTenantStates.Add(new CommissionTenantState
        {
            TenantId = _tenantId,
            LastStatementPeriodEndUtc = watermark,
            SlicePatternAnchorUtc = anchor, SlicePatternCycle = cycle,
            UpdatedAtUtc = T0.AddDays(-9),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    /// <summary>Bare statement row in a named issuance state
    /// (P2-3): PendingIssuance carries the pre-credit amount due
    /// and no invoice; NotRequired is zero-net, never invoiced.
    /// A negative amount is a credit statement in its real shape
    /// (gross 0, manual net negative, CreditEarned = -net,
    /// AmountDueAtIssue 0) — the statement check constraints
    /// refuse a negative gross/due row outright.</summary>
    private Guid SeedBareStatement(Guid subscriptionId,
        string issuanceState, DateTime periodStart, DateTime periodEnd,
        decimal amount)
    {
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = subscriptionId, Kind = "Canonical",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            PeriodStartUtc = periodStart, PeriodEndUtc = periodEnd,
            Currency = "PKR", GrossCommission = Math.Max(amount, 0m),
            ReversalTotal = 0m,
            ManualAdjustmentNet = Math.Min(amount, 0m),
            PreCreditNetAmount = amount, CommissionCreditApplied = 0m,
            OverpaymentCreditApplied = 0m,
            CreditEarned = Math.Max(-amount, 0m),
            AmountDueAtIssue = Math.Max(amount, 0m),
            AccrualCount = amount > 0 ? 1 : 0,
            AdjustmentCount = 0, OpenExceptionCountAtIssue = 0,
            Status = "Issued", IssuanceState = issuanceState,
            InvoiceId = null,
            DueAtUtc = issuanceState == "NotRequired"
                ? null : T0.AddDays(5),
            IssuedAtUtc = T0.AddDays(-9), CreatedBy = _actor,
        };
        _db.CommissionStatements.Add(statement);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return statement.Id;
    }

    /// <summary>Canonical statement [T0-40, T0-10): gross 420,
    /// reversal 30, manual net -30, pre-credit 360, commission
    /// credit applied 60, due at issue 300 on a 300 invoice with
    /// 100 paid. Claimed: two accruals (Plan 2% + Tenant 3%) and
    /// reversal/manual-credit/manual-debit lines.</summary>
    private Guid SeedStatement(Guid tenantId, Guid subscriptionId,
        Guid branchId)
    {
        var invoiceId = SeedInvoice(tenantId, subscriptionId,
            InvoicePurposes.Commission, total: 300m, paid: 100m);
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = subscriptionId, Kind = "Canonical",
            OperationKey = $"seed:{Guid.NewGuid():N}",
            PeriodStartUtc = T0.AddDays(-40), PeriodEndUtc = T0.AddDays(-10),
            Currency = "PKR", GrossCommission = 420m, ReversalTotal = 30m,
            ManualAdjustmentNet = -30m, PreCreditNetAmount = 360m,
            CommissionCreditApplied = 60m, OverpaymentCreditApplied = 0m,
            CreditEarned = 0m, AmountDueAtIssue = 300m,
            AccrualCount = 2, AdjustmentCount = 3,
            OpenExceptionCountAtIssue = 0, Status = "Issued",
            IssuanceState = "Issued", InvoiceId = invoiceId,
            DueAtUtc = T0.AddDays(5), IssuedAtUtc = T0.AddDays(-9),
            CreatedBy = _actor,
        };
        _db.CommissionStatements.Add(statement);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var first = SeedAccrual(tenantId, branchId, "DK-1", T0.AddDays(-20),
            10000m, 200m, rate: 2m, source: "PlanVersion",
            statementId: statement.Id);
        SeedAccrual(tenantId, branchId, "DK-2", T0.AddDays(-15),
            7333m, 220m, statementId: statement.Id);
        var orderId = awaitOrderId(first);
        SeedAdjustment(tenantId, CommissionAdjustmentKinds.RefundReversal,
            30m, accrualId: first, branchId: branchId, orderId: orderId,
            statementId: statement.Id);
        SeedAdjustment(tenantId, CommissionAdjustmentKinds.ManualCredit,
            40m, statementId: statement.Id);
        SeedAdjustment(tenantId, CommissionAdjustmentKinds.ManualDebit,
            10m, statementId: statement.Id);
        return statement.Id;
    }

    private Guid awaitOrderId(Guid accrualId)
        => _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .Single(x => x.Id == accrualId).OrderId;

    /// <summary>The full own-tenant scene the summary test foots.</summary>
    private Guid SeedLiveScene()
    {
        var episode = SeedEpisode(_tenantId);
        SeedRate(CommissionRateScope.Platform, null, null, 1m);
        SeedRate(CommissionRateScope.Tenant, _tenantId, null, 3m);
        SeedRate(CommissionRateScope.Branch, _tenantId, _branchId, 5m);
        SeedRate(CommissionRateScope.Tenant, _otherTenantId, null, 9m);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-35));
        _db.CommissionTenantStates.Add(new CommissionTenantState
        {
            TenantId = _tenantId,
            LastStatementPeriodEndUtc = T0.AddDays(-10),
            SlicePatternAnchorUtc = T0.AddDays(-40),
            SlicePatternCycle = "Monthly", UpdatedAtUtc = T0.AddDays(-9),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var statementId = SeedStatement(_tenantId, episode, _branchId);
        // Current period [T0-10, T0+20): two live accruals.
        var current = SeedAccrual(_tenantId, _branchId, "DK-3",
            T0.AddDays(-5), 10000m, 300m);
        SeedAccrual(_tenantId, _branchId, "DK-4", T0.AddDays(-1),
            2000m, 100m, rate: 5m, source: "Branch");
        // Late row before the period: accrued-unbilled only.
        SeedAccrual(_tenantId, _branchId, "DK-5", T0.AddDays(-15),
            4000m, 120m);
        // Shadow: never in any figure or list.
        SeedAccrual(_tenantId, _branchId, "DK-S", T0.AddDays(-2),
            99999m, 999m, shadow: true);
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.RefundReversal,
            30m, accrualId: current, branchId: _branchId,
            orderId: awaitOrderId(current));
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.ManualCredit, 50m);
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.ManualDebit, 20m);

        // Outstanding split: commission 595-95, plan 5000-1000
        // (the statement invoice adds 300-100 commission).
        SeedInvoice(_tenantId, episode, InvoicePurposes.Commission, 595m, 95m);
        SeedInvoice(_tenantId, episode, InvoicePurposes.Renewal, 5000m, 1000m);

        // Open exceptions: one live, one shadow.
        foreach (var shadow in new[] { false, true })
        {
            _db.CommissionExceptions.Add(new CommissionException
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                BranchId = _branchId, OrderId = Guid.NewGuid(),
                OrderNumber = shadow ? "DK-ES" : "DK-E1",
                CompletedAtUtc = T0.AddDays(-3), IsShadow = shadow,
                Reason = "NoRateConfigured", Status = "Open",
                FirstSeenAtUtc = T0.AddDays(-3),
                LastSeenAtUtc = T0.AddDays(-3), AttemptCount = 1,
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        // Commission credit: earned 210, applied 60 -> 150.
        var credit = new CommissionCredit
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Currency = "PKR",
            Amount = 210m, SourceKind = "NegativeStatement",
            SourceStatementId = statementId, CreatedAtUtc = T0.AddDays(-20),
        };
        _db.CommissionCredits.Add(credit);
        _db.SaveChanges();
        var statementInvoice = _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().Single(x => x.Id == statementId).InvoiceId!.Value;
        _db.CommissionCreditApplications.Add(new CommissionCreditApplication
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, CreditId = credit.Id,
            StatementId = statementId, InvoiceId = statementInvoice,
            Amount = 60m, CreatedAtUtc = T0.AddDays(-9),
        });
        // Overpayment credit: 1000 earned, 400 applied -> 600.
        var paymentId = Guid.NewGuid();
        foreach (var (kind, amount) in new[]
        {
            (MoneyCorrectionKind.OverpaymentCredit, 1000m),
            (MoneyCorrectionKind.CreditApplied, 400m),
        })
        {
            _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                SubscriptionId = episode, PaymentId = paymentId,
                Kind = kind, Amount = amount, Currency = "PKR",
                Reason = "seed", Before = "b", After = "a",
                ActorId = _actor, CreatedAtUtc = T0.AddDays(-8),
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return statementId;
    }

    // ------------------------------------------------------------------
    // Summary
    // ------------------------------------------------------------------

    [Fact]
    public async Task Summary_LiveScene_FootsEveryFigure()
    {
        SeedLiveScene();
        var result = await Viewer().GetSummaryAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        var s = result.Value!;
        Assert.Equal("PKR", s.Currency);
        Assert.Equal("Live", s.EnablementMode);
        Assert.False(s.Paused);
        // Tenant-level resolution: the branch 5% never surfaces here,
        // the other tenant's 9% never leaks.
        Assert.Equal(3m, s.EffectiveRatePercent);
        Assert.Equal("Tenant", s.EffectiveRateSource);
        // Slice [T0-10, T0+20); watermark and slice start agree.
        Assert.NotNull(s.CurrentPeriod);
        Assert.Equal(T0.AddDays(-10), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(20), s.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(T0.AddDays(20), s.NextStatementAtUtc);
        Assert.Equal(12000m, s.CurrentPeriod.EligibleOrderTotal);
        Assert.Equal(2, s.CurrentPeriod.OrderCount);
        Assert.Equal(400m, s.CurrentPeriod.AccruedCommission);
        // 300+100+120 accruals -30 reversal +20 debit -50 credit;
        // shadow 999 excluded.
        Assert.Equal(460m, s.AccruedUnbilled);
        Assert.Equal(700m, s.OutstandingCommission);   // 500 + 200
        Assert.Equal(4000m, s.OutstandingSubscription);
        Assert.Equal(150m, s.CommissionCreditBalance);
        Assert.Equal(600m, s.OverpaymentCreditBalance);
        Assert.Equal(1, s.OpenExceptionCount);
    }

    [Fact]
    public async Task Summary_NegativeAccruedUnbilled_Unclamped_OverpaymentClampsPerSource()
    {
        // BILL-11 aggregate conversion pins exact money
        // definitions on both providers (server GroupBy/Sum on
        // PG, projection fallback on SQLite): accrued unbilled
        // is never clamped (manual credit can take it
        // negative), overpayment credit clamps per source
        // payment (an over-spent source contributes zero, it
        // does not eat another source's balance).
        var episode = SeedEpisode(_tenantId);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-35));
        var accrual = SeedAccrual(_tenantId, _branchId, "DK-N1",
            T0.AddDays(-2), 1000m, 30m);
        var orderId = _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().Single(x => x.Id == accrual).OrderId;
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.RefundReversal,
            5m, accrualId: accrual, branchId: _branchId, orderId: orderId);
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.ManualCredit, 100m);
        SeedAdjustment(_tenantId, CommissionAdjustmentKinds.ManualDebit, 10m);
        foreach (var (paymentId, kind, amount) in new[]
        {
            (Guid.NewGuid(), MoneyCorrectionKind.OverpaymentCredit, 100m),
        })
        {
            _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                SubscriptionId = episode, PaymentId = paymentId,
                Kind = kind, Amount = amount, Currency = "PKR",
                Reason = "seed", Before = "b", After = "a",
                ActorId = _actor, CreatedAtUtc = T0.AddDays(-8),
            });
            _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                SubscriptionId = episode, PaymentId = paymentId,
                Kind = MoneyCorrectionKind.CreditApplied, Amount = 150m,
                Currency = "PKR", Reason = "seed", Before = "b",
                After = "a", ActorId = _actor,
                CreatedAtUtc = T0.AddDays(-8),
            });
        }
        var source2 = Guid.NewGuid();
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episode, PaymentId = source2,
            Kind = MoneyCorrectionKind.OverpaymentCredit, Amount = 200m,
            Currency = "PKR", Reason = "seed", Before = "b", After = "a",
            ActorId = _actor, CreatedAtUtc = T0.AddDays(-8),
        });
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            SubscriptionId = episode, PaymentId = source2,
            Kind = MoneyCorrectionKind.CreditApplied, Amount = 50m,
            Currency = "PKR", Reason = "seed", Before = "b", After = "a",
            ActorId = _actor, CreatedAtUtc = T0.AddDays(-8),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var result = await Viewer().GetSummaryAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        // 30 - 5 - 100 + 10 = -65, unclamped.
        Assert.Equal(-65m, result.Value!.AccruedUnbilled);
        // max(0, 100-150) + max(0, 200-50) = 150, not 100.
        Assert.Equal(150m, result.Value.OverpaymentCreditBalance);
    }

    [Fact]
    public async Task Summary_FlagOff_PausedFiguresNeverZeroed()
    {
        SeedLiveScene();
        _flags.On.Remove(_tenantId);
        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal("Live", s.EnablementMode);
        Assert.True(s.Paused);
        Assert.Equal(460m, s.AccruedUnbilled);
        Assert.Equal(700m, s.OutstandingCommission);
        Assert.NotNull(s.CurrentPeriod);
    }

    [Fact]
    public async Task Summary_ShadowInterval_HiddenAsNotLive()
    {
        var episode = SeedEpisode(_tenantId);
        SeedEnablement(_tenantId, CommissionEnablementModes.Shadow,
            T0.AddDays(-5));
        SeedAccrual(_tenantId, _branchId, "DK-S", T0.AddDays(-2),
            50000m, 1500m, shadow: true);
        SeedInvoice(_tenantId, episode, InvoicePurposes.Renewal, 5000m, 0m);
        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal("ShadowHidden", s.EnablementMode);
        Assert.Null(s.CurrentPeriod);
        Assert.Null(s.NextStatementAtUtc);
        Assert.False(s.Paused);
        Assert.Equal(0m, s.AccruedUnbilled);
        Assert.Equal(0m, s.OutstandingCommission);
        Assert.Equal(5000m, s.OutstandingSubscription);
        var accruals = await Viewer().ListAccrualsAsync(null, null, 1, 20);
        Assert.Equal(0, accruals.Value!.TotalCount);
    }

    [Fact]
    public async Task Summary_NoEnablement_NoneModePlanRate()
    {
        SeedEpisode(_tenantId, planRate: 2m);
        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal("None", s.EnablementMode);
        Assert.Null(s.CurrentPeriod);
        Assert.Equal(2m, s.EffectiveRatePercent);
        Assert.Equal("Plan", s.EffectiveRateSource);
    }

    // ------------------------------------------------------------------
    // BILL-08 review P2-1: current period = generator derivation
    // ------------------------------------------------------------------

    [Fact]
    public async Task CurrentPeriod_AnnualStubSlice()
    {
        // Annual pattern anchored at the episode start: slices
        // 12×30d then the 5-day stub [anchor+360, anchor+365).
        // Now sits in the stub; the previous slice's accrual is
        // accrued-unbilled only, never current-period.
        var anchor = T0.AddDays(-362);
        SeedEpisode(_tenantId, startsAt: anchor,
            cycle: BillingCycle.Annual);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live, anchor);
        SeedAccrual(_tenantId, _branchId, "DK-STUB", T0.AddDays(-1),
            1000m, 30m);
        SeedAccrual(_tenantId, _branchId, "DK-PREV", T0.AddDays(-10),
            2000m, 60m);

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.NotNull(s.CurrentPeriod);
        Assert.Equal(T0.AddDays(-2), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(3), s.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(T0.AddDays(3), s.NextStatementAtUtc);
        Assert.Equal(1, s.CurrentPeriod.OrderCount);
        Assert.Equal(1000m, s.CurrentPeriod.EligibleOrderTotal);
        Assert.Equal(30m, s.CurrentPeriod.AccruedCommission);
        Assert.Equal(90m, s.AccruedUnbilled);
    }

    [Fact]
    public async Task CurrentPeriod_FutureSuccessorEpisodeTruncatesSlice()
    {
        // Slice in progress [T0-10, T0+20) is truncated at the
        // successor episode's start — nextStatementAtUtc is the
        // truncation instant generation will claim to, not the
        // pattern boundary beyond it.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40),
            cancelledAt: T0.AddDays(5),
            status: SubscriptionStatus.Cancelled);
        SeedEpisode(_tenantId, planRate: 5m, startsAt: T0.AddDays(5),
            cycle: BillingCycle.Annual,
            status: SubscriptionStatus.Pending);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-40));

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(T0.AddDays(-10), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(5), s.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(T0.AddDays(5), s.NextStatementAtUtc);
    }

    [Fact]
    public async Task CurrentPeriod_PastSuccessorEpisodeReanchors()
    {
        // Successor (annual) took over at T0-5 mid-slice: the old
        // slice truncated there and the current slice is the
        // successor pattern's [T0-5, T0+25), even though no
        // generation has stored the re-anchor yet. Generating
        // episode is evaluated at each slice start.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40),
            cancelledAt: T0.AddDays(-5),
            status: SubscriptionStatus.Cancelled);
        SeedEpisode(_tenantId, planRate: 5m, startsAt: T0.AddDays(-5),
            cycle: BillingCycle.Annual);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-40));

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(T0.AddDays(-5), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(25), s.CurrentPeriod.PeriodEndUtc);
    }

    [Fact]
    public async Task CurrentPeriod_BillingCycleSwitchReanchors()
    {
        // Stored pattern is monthly; the generating episode
        // switched to annual at T0-5 (CurrentPeriodStartsAtUtc).
        // The slice in progress truncated at the switch and the
        // current slice runs on the annual pattern from there.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40),
            cycle: BillingCycle.Annual,
            currentPeriodStartsAt: T0.AddDays(-5));
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-40));
        SeedState(watermark: null, anchor: T0.AddDays(-40),
            cycle: "Monthly");

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(T0.AddDays(-5), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(25), s.CurrentPeriod.PeriodEndUtc);
    }

    [Fact]
    public async Task CurrentPeriod_FutureBillingCycleSwitchTruncates()
    {
        // Switch event still ahead: the monthly slice in progress
        // ends at the switch instant, not its pattern boundary.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40),
            cycle: BillingCycle.Annual,
            currentPeriodStartsAt: T0.AddDays(5));
        SeedEnablement(_tenantId, CommissionEnablementModes.Live,
            T0.AddDays(-40));
        SeedState(watermark: null, anchor: T0.AddDays(-40),
            cycle: "Monthly");

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(T0.AddDays(-10), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(5), s.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(T0.AddDays(5), s.NextStatementAtUtc);
    }

    /// <summary>Generator's next canonical slice bounds via the
    /// non-claiming platform preview (same NextCanonicalSlice
    /// derivation generate-due claims from).</summary>
    private async Task<CommissionPreviewDto> GeneratorPreviewAsync()
    {
        var statements = new CommissionStatementService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
            }), _scope, _flags);
        var preview = await statements.PreviewAsync(_tenantId, "Live");
        Assert.True(preview.IsSuccess, preview.Failure?.Message);
        return preview.Value!;
    }

    [Fact]
    public async Task Summary_LiveBeforeEpisodeStart_NoFabricatedPeriod_ThenDisplayEqualsGenerator()
    {
        // BILL-10 P1-2: Live opened at T0, first episode starts
        // T0+10. Before the episode starts there is no current
        // period and no next statement date to promise — both
        // null (existing DTO nullability), while money already
        // accrued inside the interval stays visible unbilled.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(10),
            status: SubscriptionStatus.Pending);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live, T0);
        SeedAccrual(_tenantId, _branchId, "DK-PRE", T0, 1000m, 30m);

        var before = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal("Live", before.EnablementMode);
        Assert.Null(before.CurrentPeriod);
        Assert.Null(before.NextStatementAtUtc);
        Assert.Equal(30m, before.AccruedUnbilled);

        // After the episode starts, the displayed period is the
        // generator's next canonical slice exactly: first slice
        // [episode start, +30d), next statement at its end.
        _time.Now = new DateTimeOffset(T0.AddDays(15), TimeSpan.Zero);
        var after = (await Viewer().GetSummaryAsync()).Value!;
        var preview = await GeneratorPreviewAsync();
        Assert.NotNull(after.CurrentPeriod);
        Assert.Equal(T0.AddDays(10), after.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(40), after.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(after.CurrentPeriod.PeriodStartUtc,
            preview.PeriodStartUtc);
        Assert.Equal(after.CurrentPeriod.PeriodEndUtc,
            preview.PeriodEndUtc);
        Assert.Equal(preview.PeriodEndUtc, after.NextStatementAtUtc);
    }

    [Fact]
    public async Task CurrentPeriod_AnnualStub_DisplayEqualsGenerator()
    {
        // Generator caught up to the stub (watermark = stub
        // start): tenant display and generator next slice agree
        // on the 5-day stub bounds.
        var anchor = T0.AddDays(-362);
        SeedEpisode(_tenantId, startsAt: anchor,
            cycle: BillingCycle.Annual);
        SeedEnablement(_tenantId, CommissionEnablementModes.Live, anchor);
        SeedState(watermark: T0.AddDays(-2), anchor: anchor,
            cycle: "Annual");

        var s = (await Viewer().GetSummaryAsync()).Value!;
        var preview = await GeneratorPreviewAsync();
        Assert.NotNull(s.CurrentPeriod);
        Assert.Equal(T0.AddDays(-2), s.CurrentPeriod!.PeriodStartUtc);
        Assert.Equal(T0.AddDays(3), s.CurrentPeriod.PeriodEndUtc);
        Assert.Equal(s.CurrentPeriod.PeriodStartUtc,
            preview.PeriodStartUtc);
        Assert.Equal(s.CurrentPeriod.PeriodEndUtc, preview.PeriodEndUtc);
        Assert.Equal(preview.PeriodEndUtc, s.NextStatementAtUtc);
    }

    [Fact]
    public async Task Summary_OutstandingCommission_UnknownPurposeIsCommissionSide()
    {
        // P2-4 complement rule: an unknown/legacy purpose counts
        // commission-side (as in attention/overview), never
        // vanishes from both totals and never reads as plan money.
        var episode = SeedEpisode(_tenantId);
        SeedInvoice(_tenantId, episode, InvoicePurposes.Commission,
            595m, 95m);
        SeedInvoice(_tenantId, episode, "LegacyKind", 700m, 200m);
        SeedInvoice(_tenantId, episode, InvoicePurposes.Renewal,
            5000m, 1000m);

        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(1000m, s.OutstandingCommission);   // 500 + 500
        Assert.Equal(4000m, s.OutstandingSubscription);
    }

    // ------------------------------------------------------------------
    // Effective rate
    // ------------------------------------------------------------------

    [Fact]
    public async Task EffectiveRate_BranchTenantPlanPlatformMissing()
    {
        SeedLiveScene();
        var branch = (await Viewer().GetEffectiveRateAsync(_branchId)).Value!;
        Assert.Equal(5m, branch.RatePercent);
        Assert.Equal("Branch", branch.Source);
        Assert.Equal("Rate set for this branch", branch.SourceLabel);
        Assert.Equal(1000m, branch.ExampleOrderTotal);
        Assert.Equal(50m, branch.ExampleCommission);
        Assert.Equal(T0.AddDays(-10), branch.EffectiveFromUtc);

        var tenant = (await Viewer().GetEffectiveRateAsync(null)).Value!;
        Assert.Equal(3m, tenant.RatePercent);
        Assert.Equal("Tenant", tenant.Source);
        Assert.Equal(30m, tenant.ExampleCommission);

        // Foreign branch: identical 404 to unknown.
        var foreign = await Viewer().GetEffectiveRateAsync(_otherBranchId);
        Assert.Equal(404, foreign.Failure!.HttpStatus);
        Assert.Equal("subscription.branch_not_found", foreign.Failure.Code);
        var unknown = await Viewer().GetEffectiveRateAsync(Guid.NewGuid());
        Assert.Equal(404, unknown.Failure!.HttpStatus);
    }

    [Fact]
    public async Task EffectiveRate_MissingIsNullNeverFakeZero()
    {
        SeedEpisode(_tenantId, planRate: null);
        var rate = (await Viewer().GetEffectiveRateAsync(null)).Value!;
        Assert.Null(rate.RatePercent);
        Assert.Equal("Missing", rate.Source);
        Assert.Equal("No commission rate is set yet", rate.SourceLabel);
        Assert.Null(rate.ExampleCommission);
        Assert.Null(rate.EffectiveFromUtc);

        // Explicit 0% platform rate is a real rate, not missing.
        SeedRate(CommissionRateScope.Platform, null, null, 0m);
        var zero = (await Viewer().GetEffectiveRateAsync(null)).Value!;
        Assert.Equal(0m, zero.RatePercent);
        Assert.Equal("Platform", zero.Source);
        Assert.Equal(0m, zero.ExampleCommission);
    }

    [Fact]
    public async Task EffectiveRate_PlanLeg_CoveringElseLatestOverall()
    {
        // P2-2: no covering episode (cancelled yesterday,
        // successor starts in 10 days) — display follows the
        // platform preview rule (covering ?? latest overall),
        // so the tenant sees the successor's pinned plan rate,
        // not the cancelled episode's. Accrual stays
        // covering-only (§5.2); this is display only.
        SeedEpisode(_tenantId, planRate: 2m, startsAt: T0.AddDays(-40),
            cancelledAt: T0.AddDays(-1),
            status: SubscriptionStatus.Cancelled);
        SeedEpisode(_tenantId, planRate: 5m, startsAt: T0.AddDays(10),
            status: SubscriptionStatus.Pending);

        var rate = (await Viewer().GetEffectiveRateAsync(null)).Value!;
        Assert.Equal(5m, rate.RatePercent);
        Assert.Equal("Plan", rate.Source);
        var summary = (await Viewer().GetSummaryAsync()).Value!;
        Assert.Equal(5m, summary.EffectiveRatePercent);
        Assert.Equal("Plan", summary.EffectiveRateSource);
    }

    [Fact]
    public async Task EffectiveRate_PlanLeg_CoveringWinsOverFutureLatest()
    {
        // Covering is the §5.2 date rule (Starts/CancelledAt);
        // status only keeps the one-live-episode unique happy.
        SeedEpisode(_tenantId, planRate: 2m, startsAt: T0.AddDays(-40),
            status: SubscriptionStatus.Expired);
        SeedEpisode(_tenantId, planRate: 5m, startsAt: T0.AddDays(10),
            status: SubscriptionStatus.Pending);

        var rate = (await Viewer().GetEffectiveRateAsync(null)).Value!;
        Assert.Equal(2m, rate.RatePercent);
        Assert.Equal("Plan", rate.Source);
    }

    // ------------------------------------------------------------------
    // Statements + accruals isolation and labels
    // ------------------------------------------------------------------

    [Fact]
    public async Task StatementDetail_BandsAndTenantSafeLabels()
    {
        var statementId = SeedLiveScene();
        var detail = (await Viewer().GetStatementAsync(statementId)).Value!;
        var st = detail.Statement;
        Assert.Equal("Canonical", st.Kind);
        Assert.Equal(420m, st.GrossCommission);
        Assert.Equal(30m, st.ReversalTotal);
        Assert.Equal(-30m, st.ManualAdjustmentNet);
        Assert.Equal(360m, st.PreCreditNet);
        Assert.Equal(60m, st.CommissionCreditApplied);
        Assert.Equal(300m, st.AmountDueAtIssue);
        Assert.Equal(200m, st.Outstanding);
        Assert.Equal("Issued", st.IssuanceState);
        Assert.NotNull(st.InvoiceNumber);

        Assert.Equal(2, detail.BranchBands.Count);
        var planBand = detail.BranchBands.Single(x => x.RatePercent == 2m);
        Assert.Equal("Plan", planBand.Source); // never PlanVersion
        Assert.Equal(10000m, planBand.EligibleOrderTotal);
        Assert.Equal(200m, planBand.CommissionAmount);
        Assert.Null(planBand.BranchName); // Integration composes it

        Assert.Equal(3, detail.Adjustments.Count);
        var reversal = detail.Adjustments.Single(
            x => x.Kind == CommissionAdjustmentKinds.RefundReversal);
        Assert.Equal("Refund given back on order DK-1", reversal.Label);
        Assert.Equal(-30m, reversal.SignedAmount);
        Assert.Equal("DK-1", reversal.OrderNumber);
        var credit = detail.Adjustments.Single(
            x => x.Kind == CommissionAdjustmentKinds.ManualCredit);
        Assert.Equal(
            "Correction from Dastarkhwan — reduces your commission",
            credit.Label);
        Assert.Equal(-40m, credit.SignedAmount);
        var debit = detail.Adjustments.Single(
            x => x.Kind == CommissionAdjustmentKinds.ManualDebit);
        Assert.Equal(
            "Correction from Dastarkhwan — adds to your commission",
            debit.Label);
        Assert.Equal(10m, debit.SignedAmount);
        // Internal reasons/actors never serialize into the DTO graph.
        var json = System.Text.Json.JsonSerializer.Serialize(detail);
        Assert.DoesNotContain("internal", json);
        Assert.DoesNotContain(_actor.ToString(), json);
    }

    [Fact]
    public async Task Statement_IssuanceState_PendingIssuanceIsDistinct()
    {
        // P2-3: a PendingIssuance statement has no invoice yet —
        // Outstanding reads zero only because the bill is being
        // prepared. IssuanceState lets FE render that distinctly
        // from NotRequired (zero-net, never invoiced) and Issued.
        var episode = SeedEpisode(_tenantId);
        var pendingId = SeedBareStatement(episode, "PendingIssuance",
            T0.AddDays(-40), T0.AddDays(-10), 420m);
        SeedBareStatement(episode, "NotRequired",
            T0.AddDays(-70), T0.AddDays(-40), 0m);

        var list = (await Viewer().ListStatementsAsync(1, 20)).Value!;
        Assert.Equal(2, list.TotalCount);
        var pending = list.Items.Single(x => x.Id == pendingId);
        Assert.Equal("PendingIssuance", pending.IssuanceState);
        Assert.Null(pending.InvoiceId);
        Assert.Null(pending.InvoiceNumber);
        Assert.Equal(0m, pending.Outstanding);
        Assert.Equal(420m, pending.AmountDueAtIssue);
        var notRequired = list.Items.Single(x => x.Id != pendingId);
        Assert.Equal("NotRequired", notRequired.IssuanceState);
        Assert.Equal(0m, notRequired.AmountDueAtIssue);

        var detail = (await Viewer().GetStatementAsync(pendingId)).Value!;
        Assert.Equal("PendingIssuance", detail.Statement.IssuanceState);
    }

    [Fact]
    public async Task CrossTenant_StatementAndAccrualsAre404AndInvisible()
    {
        SeedLiveScene();
        var otherEpisode = SeedEpisode(_otherTenantId);
        var otherStatement = SeedStatement(
            _otherTenantId, otherEpisode, _otherBranchId);

        var detail = await Viewer().GetStatementAsync(otherStatement);
        Assert.Equal(404, detail.Failure!.HttpStatus);
        Assert.Equal("subscription.commission_statement_not_found",
            detail.Failure.Code);
        var missing = await Viewer().GetStatementAsync(Guid.NewGuid());
        Assert.Equal(detail.Failure.Code, missing.Failure!.Code);

        var byStatement = await Viewer().ListAccrualsAsync(
            otherStatement, null, 1, 20);
        Assert.Equal(404, byStatement.Failure!.HttpStatus);
        var byBranch = await Viewer().ListAccrualsAsync(
            null, _otherBranchId, 1, 20);
        Assert.Equal(404, byBranch.Failure!.HttpStatus);

        var statements = await Viewer().ListStatementsAsync(1, 20);
        Assert.Equal(1, statements.Value!.TotalCount);
        var accruals = await Viewer().ListAccrualsAsync(null, null, 1, 50);
        // Own live only: DK-1..DK-5, never shadow DK-S, never other.
        Assert.Equal(5, accruals.Value!.TotalCount);
        Assert.DoesNotContain(accruals.Value.Items,
            x => x.OrderNumber == "DK-S");
        Assert.All(accruals.Value.Items,
            x => Assert.Equal(_branchId, x.BranchId));
        // Statement drill-down returns its claimed rows.
        var own = statements.Value.Items[0].Id;
        var claimed = await Viewer().ListAccrualsAsync(own, null, 1, 20);
        Assert.Equal(2, claimed.Value!.TotalCount);
        Assert.All(claimed.Value.Items, x => Assert.Equal(own, x.StatementId));
    }

    [Fact]
    public async Task NoSubscriptionView_BranchManagerShape_403OnAllFive()
    {
        var statementId = SeedLiveScene();
        // Branch-manager-shaped set: operations permissions and
        // payment submission, never subscription.view.
        var manager = TenantService(
            SubscriptionPermissionNames.SubmitPayment, "orders.view",
            "orders.manage");
        foreach (var status in new[]
        {
            (await manager.GetSummaryAsync()).Failure!.HttpStatus,
            (await manager.GetEffectiveRateAsync(null)).Failure!.HttpStatus,
            (await manager.ListStatementsAsync(1, 20)).Failure!.HttpStatus,
            (await manager.GetStatementAsync(statementId)).Failure!.HttpStatus,
            (await manager.ListAccrualsAsync(null, null, 1, 20))
                .Failure!.HttpStatus,
        })
            Assert.Equal(403, status);
    }

    // ------------------------------------------------------------------
    // Settlement history: Purpose on replay paths (BILL-08)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PaymentPurpose_SurvivesSubmitAndWithdrawReplays()
    {
        var episode = SeedEpisode(_tenantId);
        var invoiceId = SeedInvoice(_tenantId, episode,
            InvoicePurposes.Commission, total: 595m, paid: 0m);
        var service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.SubmitPayment,
                SubscriptionPermissionNames.View,
            }));
        var request = new SubmitManualPaymentRequest(invoiceId,
            "BankTransfer", "REF-BILL08-1", T0, 595m, null,
            "bill08-submit-1", SenderName: "Test Sender", SenderMobile: "03001234567");
        var submitted = await service.SubmitPaymentAsync(request);
        Assert.True(submitted.IsSuccess, submitted.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, submitted.Value!.Purpose);

        var replay = await service.SubmitPaymentAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(submitted.Value.Id, replay.Value!.Id);
        Assert.Equal(InvoicePurposes.Commission, replay.Value.Purpose);

        var withdrawn = await service.WithdrawPaymentAsync(
            submitted.Value.Id);
        Assert.True(withdrawn.IsSuccess, withdrawn.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission, withdrawn.Value!.Purpose);

        var withdrawReplay = await service.WithdrawPaymentAsync(
            submitted.Value.Id);
        Assert.True(withdrawReplay.IsSuccess,
            withdrawReplay.Failure?.Message);
        Assert.Equal(InvoicePurposes.Commission,
            withdrawReplay.Value!.Purpose);
    }

    [Fact]
    public async Task Overview_CollectedSplitsByPurpose()
    {
        // BILL-08 (§8.4): plan collections and commission
        // collections are separate aggregates, never combined.
        var episode = SeedEpisode(_tenantId);
        var planInvoice = SeedInvoice(_tenantId, episode,
            InvoicePurposes.Renewal, total: 5000m, paid: 5000m);
        var commissionInvoice = SeedInvoice(_tenantId, episode,
            InvoicePurposes.Commission, total: 595m, paid: 595m);
        foreach (var (invoiceId, amount) in new[]
        {
            (planInvoice, 5000m), (commissionInvoice, 595m),
        })
        {
            _db.Payments.Add(new ManualPayment
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                InvoiceId = invoiceId,
                IdempotencyKey = $"seed-{Guid.NewGuid():N}",
                Amount = amount, Currency = "PKR", Method = "BankTransfer",
                Reference = $"REF-{Guid.NewGuid():N}"[..20],
                PaidAtUtc = T0, Status = ManualPaymentStatus.Approved,
                Source = PaymentSource.TenantSubmitted,
                SubmittedAtUtc = T0, SubmittedBy = _actor,
                VerifiedAtUtc = T0, VerifiedBy = _actor,
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformManage,
            }));
        var overview = await service.GetPlatformOverviewAsync(30);
        Assert.True(overview.IsSuccess, overview.Failure?.Message);
        Assert.Equal(5000m, overview.Value!.CollectedByCurrency
            .Single(x => x.Currency == "PKR").Amount);
        Assert.Equal(595m, overview.Value.CommissionCollectedByCurrency!
            .Single(x => x.Currency == "PKR").Amount);
    }

    [Fact]
    public async Task AttentionOverview_SubsOnly_QueueCountsEitherKeyRead()
    {
        // BILL-11 P1-1 least-privilege shaping (D7 role split):
        // attention/overview are platform.subscriptions.manage
        // only — commission-only is 403 on both and never reads
        // subscription aggregates. BILL-11 P2-1: their
        // commission-derived count fields carry TRUE values for
        // subscriptions-only too (either-key commission reads
        // sanction them — settling overdue commission dues is
        // this role; the earlier zeroing was a false zero). The
        // queue counts themselves (open exceptions §5.1
        // shadow-included, pending finals §2.2 derivation) read
        // with EITHER money key from
        // GetCommissionQueueCountsAsync, identical predicates, so
        // every surface agrees on the same seed; neither key is
        // 403 everywhere.
        var episode = SeedEpisode(_tenantId);
        // Subscription aggregates for the subscriptions-only leg,
        // plus an overdue commission due for the attention split.
        SeedInvoice(_tenantId, episode, InvoicePurposes.Renewal, 5000m, 0m);
        SeedInvoice(_tenantId, episode, InvoicePurposes.Commission,
            595m, 0m, dueAt: T0.AddDays(-1));
        var closed = new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            Mode = CommissionEnablementModes.Live,
            FromUtc = T0.AddDays(-35),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-35),
        };
        _db.CommissionEnablements.Add(closed);
        _db.SaveChanges();
        // Intervals are created open; closing fields land via
        // the close transition only (append-only guard).
        closed.ToUtc = T0.AddDays(-1);
        closed.ClosedBy = _actor;
        closed.ClosedAtUtc = T0.AddDays(-1);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        // Unstatemented live accrual inside the closed interval:
        // a final is pending by derivation.
        SeedAccrual(_tenantId, _branchId, "DK-FINAL", T0.AddDays(-5),
            10000m, 300m);
        foreach (var shadow in new[] { false, true })
        {
            _db.CommissionExceptions.Add(new CommissionException
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                BranchId = _branchId, OrderId = Guid.NewGuid(),
                OrderNumber = shadow ? "DK-ES" : "DK-E1",
                CompletedAtUtc = T0.AddDays(-3), IsShadow = shadow,
                Reason = "NoRateConfigured", Status = "Open",
                FirstSeenAtUtc = T0.AddDays(-3),
                LastSeenAtUtc = T0.AddDays(-3), AttemptCount = 1,
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        SubscriptionService Platform(params string[] permissions)
            => new(_db, _tenant, new TestHttpContextAccessor(_actor),
                _time, permissions: new FakeSubscriptionPermissionChecker(
                    allowed: permissions));

        var commissionOnly = Platform(
            SubscriptionPermissionNames.PlatformCommissionManage);
        Assert.Equal(403,
            (await commissionOnly.GetPlatformAttentionAsync())
                .Failure!.HttpStatus);
        Assert.Equal(403,
            (await commissionOnly.GetPlatformOverviewAsync(30))
                .Failure!.HttpStatus);

        var subsOnly = Platform(SubscriptionPermissionNames.PlatformManage);
        var subsAttention = await subsOnly.GetPlatformAttentionAsync();
        Assert.True(subsAttention.IsSuccess, subsAttention.Failure?.Message);
        Assert.Equal(2, subsAttention.Value!.OpenCommissionExceptions);
        Assert.Equal(1,
            subsAttention.Value.PendingCommissionFinalStatements);
        Assert.Equal(1, subsAttention.Value.OverdueCommissionDues);
        var subsOverview = await subsOnly.GetPlatformOverviewAsync(30);
        Assert.True(subsOverview.IsSuccess, subsOverview.Failure?.Message);
        Assert.Equal(2, subsOverview.Value!.OpenCommissionExceptions);
        Assert.Equal(1,
            subsOverview.Value.PendingCommissionFinalStatements);
        // Subscription aggregates are present for the
        // subscriptions key: the renewal bill invoiced and
        // outstanding in the window.
        Assert.Equal(5000m, subsOverview.Value.InvoicedByCurrency
            .Single(x => x.Currency == "PKR").Amount);
        Assert.Equal(5000m, subsOverview.Value.OutstandingByCurrency
            .Single(x => x.Currency == "PKR").Amount);

        var both = Platform(
            SubscriptionPermissionNames.PlatformManage,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var attention = await both.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(2, attention.Value!.OpenCommissionExceptions);
        Assert.Equal(1, attention.Value.PendingCommissionFinalStatements);
        Assert.Equal(1, attention.Value.OverdueCommissionDues);
        var overview = await both.GetPlatformOverviewAsync(30);
        Assert.True(overview.IsSuccess, overview.Failure?.Message);
        Assert.Equal(attention.Value.OpenCommissionExceptions,
            overview.Value!.OpenCommissionExceptions);
        Assert.Equal(attention.Value.PendingCommissionFinalStatements,
            overview.Value.PendingCommissionFinalStatements);

        // Both-keys equals subscriptions-only on every commission
        // count (P2-1: no shaping difference left to observe).
        Assert.Equal(subsAttention.Value.OpenCommissionExceptions,
            attention.Value.OpenCommissionExceptions);
        Assert.Equal(subsAttention.Value.OverdueCommissionDues,
            attention.Value.OverdueCommissionDues);
        // Queue-counts: correct under each key alone, and equal
        // to the overview values on the same seed.
        foreach (var service in new[] { commissionOnly, subsOnly, both })
        {
            var counts = await service.GetCommissionQueueCountsAsync();
            Assert.True(counts.IsSuccess, counts.Failure?.Message);
            Assert.Equal(2, counts.Value!.OpenExceptions);
            Assert.Equal(1, counts.Value.PendingFinalStatements);
            Assert.Equal(overview.Value.OpenCommissionExceptions,
                counts.Value.OpenExceptions);
            Assert.Equal(overview.Value.PendingCommissionFinalStatements,
                counts.Value.PendingFinalStatements);
        }

        var neither = Platform(SubscriptionPermissionNames.View);
        Assert.Equal(403,
            (await neither.GetPlatformAttentionAsync()).Failure!.HttpStatus);
        Assert.Equal(403,
            (await neither.GetPlatformOverviewAsync(30)).Failure!.HttpStatus);
        Assert.Equal(403,
            (await neither.GetCommissionQueueCountsAsync())
                .Failure!.HttpStatus);
    }


    // ------------------------------------------------------------------
    // Commission billing tab: server pagination/filters/subtotals
    // ------------------------------------------------------------------

    [Fact]
    public async Task AccrualsPage_FiltersSortSubtotalsAndFacets()
    {
        var branch2 = Guid.NewGuid();
        _scope.Branches.Add((_tenantId, branch2));
        SeedAccrual(_tenantId, _branchId, "DK-101", T0.AddDays(-1),
            1000m, 30m);
        SeedAccrual(_tenantId, _branchId, "DK-102", T0.AddDays(-2),
            2000m, 60m, orderType: "Pickup");
        SeedAccrual(_tenantId, branch2, "DK-103", T0.AddDays(-3),
            3000m, 45m, rate: 1.5m, channel: "WhatsApp");
        SeedAccrual(_tenantId, branch2, "DK-104", T0.AddDays(-20),
            4000m, 120m, orderType: "DineIn");
        // Shadow + other tenant never counted.
        SeedAccrual(_tenantId, _branchId, "DK-S", T0.AddDays(-1),
            9999m, 999m, shadow: true);
        SeedAccrual(_otherTenantId, _otherBranchId, "DK-999",
            T0.AddDays(-1), 9999m, 999m);

        var all = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(Page: 1, PageSize: 2))).Value!;
        Assert.Equal(4, all.TotalCount);
        Assert.Equal(2, all.Items.Count);
        Assert.Equal(10000m, all.FilteredOrderTotal);
        Assert.Equal(255m, all.FilteredCommission);
        Assert.Equal("DK-101", all.Items[0].OrderNumber);
        Assert.Equal(1, all.OrderTypeCounts.Single(x => x.Key == "Delivery").Count);
        Assert.Equal(1, all.OrderTypeCounts.Single(x => x.Key == "WhatsApp").Count);
        Assert.Equal(2, all.BranchCounts.Single(x => x.BranchId == branch2).Count);

        var page2 = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(Page: 2, PageSize: 2))).Value!;
        Assert.Equal(new[] { "DK-103", "DK-104" },
            page2.Items.Select(x => x.OrderNumber).ToArray());

        // Type filter: WhatsApp bucket wins over fulfilment type;
        // facet counts ignore the type filter itself.
        var whatsApp = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(OrderType: "WhatsApp"))).Value!;
        Assert.Equal(1, whatsApp.TotalCount);
        Assert.Equal(3000m, whatsApp.FilteredOrderTotal);
        Assert.Equal(1, whatsApp.OrderTypeCounts
            .Single(x => x.Key == "Delivery").Count);

        // Branch + time + search + sort compose server-side.
        var branchPage = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(BranchId: branch2,
                FromUtc: T0.AddDays(-7), Sort: "commission-desc"))).Value!;
        Assert.Equal(1, branchPage.TotalCount);
        Assert.Equal("DK-103", branchPage.Items[0].OrderNumber);
        var searched = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(Search: "#dk-102"))).Value!;
        Assert.Equal(1, searched.TotalCount);
        var sorted = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(Sort: "total-desc"))).Value!;
        Assert.Equal("DK-104", sorted.Items[0].OrderNumber);
        // Unknown type matches nothing, never widens.
        var unknown = (await Viewer().ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(OrderType: "CarrierPigeon"))).Value!;
        Assert.Equal(0, unknown.TotalCount);
        // No subscription.view: 403, no amounts.
        var manager = TenantService("orders.view");
        Assert.Equal(403, (await manager.ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery())).Failure!.HttpStatus);
    }

    [Fact]
    public async Task StatementsPage_SearchStatusYearSubtotalAndFacets()
    {
        var episode = SeedEpisode(_tenantId);
        // Pending issuance (Dec 2026 period), nothing-to-pay credit
        // (Nov), to-pay + settled via SeedStatement invoice leg is
        // covered elsewhere; here bare states + year/search.
        SeedBareStatement(episode, "PendingIssuance",
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), 420m);
        SeedBareStatement(episode, "NotRequired",
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), -50m);
        SeedBareStatement(episode, "NotRequired",
            new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc), 0m);

        var all = (await Viewer().ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Page: 1, PageSize: 2))).Value!;
        Assert.Equal(3, all.TotalCount);
        Assert.Equal(2, all.Items.Count);
        Assert.Equal(370m, all.FilteredNetCommission);
        Assert.Equal(1, all.StatusCounts
            .Single(x => x.Key == "pending-issuance").Count);
        Assert.Equal(2, all.YearCounts.Single(x => x.Key == "2026").Count);
        Assert.Equal(1, all.YearCounts.Single(x => x.Key == "2025").Count);

        var byMonth = (await Viewer().ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Search: "Dec 2026"))).Value!;
        Assert.Equal(1, byMonth.TotalCount);
        Assert.Equal(420m, byMonth.FilteredNetCommission);

        var credit = (await Viewer().ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Status: "credit"))).Value!;
        Assert.Equal(1, credit.TotalCount);
        Assert.Equal(-50m, credit.FilteredNetCommission);
        // Status facet ignores the status filter itself.
        Assert.Equal(1, credit.StatusCounts
            .Single(x => x.Key == "pending-issuance").Count);

        var year = (await Viewer().ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Year: 2025))).Value!;
        Assert.Equal(1, year.TotalCount);
        var unknown = (await Viewer().ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Status: "bogus"))).Value!;
        Assert.Equal(0, unknown.TotalCount);
        var manager = TenantService("orders.view");
        Assert.Equal(403, (await manager.ListStatementsPageAsync(
            new TenantCommissionStatementQuery())).Failure!.HttpStatus);
    }

    [Fact]
    public async Task Summary_BreakdownsFootToCurrentPeriod_ShadowHasNone()
    {
        SeedLiveScene();
        var s = (await Viewer().GetSummaryAsync()).Value!;
        Assert.NotNull(s.CurrentPeriod);
        // Current period DK-3 (10000/300) + DK-4 (2000/100), one
        // branch at two rates -> rate null, never blended.
        var branch = Assert.Single(s.BranchBreakdown!);
        Assert.Equal(_branchId, branch.BranchId);
        Assert.Null(branch.RatePercent);
        Assert.Equal(2, branch.OrderCount);
        Assert.Equal(s.CurrentPeriod!.EligibleOrderTotal,
            branch.EligibleOrderTotal);
        Assert.Equal(s.CurrentPeriod.AccruedCommission,
            branch.CommissionAmount);
        var type = Assert.Single(s.OrderTypeBreakdown!);
        Assert.Equal("Delivery", type.OrderType);
        Assert.Equal(s.CurrentPeriod.OrderCount, type.OrderCount);
    }

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public HashSet<Guid> On { get; } = new();
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission
                && On.Contains(tenantId));
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Test", 0, new Dictionary<string, bool>()));
    }

    private sealed class FakeScopeDirectory : ICommissionScopeDirectory
    {
        public HashSet<(Guid Tenant, Guid Branch)> Branches { get; } = new();
        public Task<bool> TenantExistsAsync(Guid tenantId,
            CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(Branches.Contains((tenantId, branchId)));
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id;
            Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(TestTenant tenant, Guid? previous)
            : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
