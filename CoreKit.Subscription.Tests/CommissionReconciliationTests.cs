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
/// BILL-11 reconciliation scan (BILL-02 §15): injected-gap
/// detection is a test, not a hope — each gap type is seeded
/// directly (tamper shapes bypass the services that prevent
/// them) and the scan must flag it; a clean seed asserts zero
/// issues. Also: health fields on queue-counts/attention from
/// the scan snapshot with the either-key/neither-key permission
/// matrix, read-only scan (no audit/alert rows created), and
/// facts-port failure leaving the snapshot unpublished (the
/// worker catch is the isolation boundary). Queries are
/// provider-portable EF by construction (no raw SQL, no
/// server-side decimal sums, C#-computed cutoffs), so this
/// SQLite leg exercises the predicates PostgreSQL runs; the PG
/// leg runs wherever ConnectionStrings__Default is configured
/// (TestDb, COREKIT_REQUIRE_POSTGRES=1) against a throwaway
/// scratch database — aggregates then run server-side, which
/// is the production shape. BILL-11 fix cycle: tenant-scoped
/// paging budgets/truncation, cursor-aware missing-vs-deferred,
/// aged deferred, enable-before-episode stale generation,
/// quiet-platform cursor lag, scheduled-replacement rate
/// events, cross-tenant credit applications, snapshot clamp
/// and failure-keeps-snapshot. BILL-11 alarm-accuracy cycle
/// (P2-1..P2-4): disjoint slice budgets with leftover
/// roll-back, daily visit-window rotation with no two-day
/// starvation, examinable-age recheck grace, (timestamp,id)
/// cursor boundaries, broken null-timestamp cursors, and
/// episode-anchored stale generation.
/// </summary>
public sealed class CommissionReconciliationTests : IDisposable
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
    private readonly Guid _thirdTenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly FakeFlags _flags = new();
    private readonly FakeFactsPort _facts = new();
    private readonly CommissionReconciliationSnapshot _snapshot = new();

    public CommissionReconciliationTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private CommissionReconciliationScan Scan(
        ICommissionOrderFactsPort? facts = null, bool withFacts = true)
        => new(_db, _time, withFacts ? facts ?? _facts : null,
            _flags, _snapshot);

    // ------------------------------------------------------------------
    // Seeds
    // ------------------------------------------------------------------

    private Guid SeedEpisode(Guid tenantId, DateTime? startsAt = null,
        DateTime? cancelledAt = null)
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
            Name = "v1", MonthlyPrice = 5000, AnnualPrice = 50000,
            Currency = "PKR", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
        };
        var start = startsAt ?? T0.AddDays(-40);
        var episode = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id,
            Status = cancelledAt is null
                ? SubscriptionStatus.Active : SubscriptionStatus.Cancelled,
            CancelledAtUtc = cancelledAt,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, StartsAtUtc = start,
            CurrentPeriodStartsAtUtc = start,
            CurrentPeriodEndsAtUtc = start.AddDays(30),
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(episode);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return episode.Id;
    }

    private void SeedInterval(Guid tenantId, string mode, DateTime fromUtc,
        DateTime? closeAtUtc = null)
    {
        var interval = new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Mode = mode,
            FromUtc = fromUtc, Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = fromUtc,
        };
        _db.CommissionEnablements.Add(interval);
        _db.SaveChanges();
        if (closeAtUtc is { } closeAt)
        {
            interval.ToUtc = closeAt;
            interval.ClosedBy = _actor;
            interval.ClosedAtUtc = closeAt;
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
    }

    private Guid SeedAccrual(Guid tenantId, Guid orderId, DateTime completedAt,
        decimal commission = 30m, Guid? statementId = null, bool shadow = false)
    {
        var accrual = new CommissionAccrual
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = _branchId,
            OrderId = orderId, OrderNumber = "DK-" + orderId.ToString("N")[..6],
            Channel = "Storefront", OrderType = "Delivery",
            OrderTotal = 1000m, Currency = "PKR", RatePercent = 3m,
            RateSource = "PlanVersion", RateId = null,
            CommissionAmount = commission, CompletedAtUtc = completedAt,
            AccruedAtUtc = completedAt, IsShadow = shadow,
        };
        _db.CommissionAccruals.Add(accrual);
        _db.SaveChanges();
        if (statementId is not null)
        {
            accrual.StatementId = statementId;
            accrual.StatementedAtUtc = T0.AddDays(-1);
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
        return accrual.Id;
    }

    private void SeedException(Guid tenantId, Guid orderId, string status,
        DateTime firstSeenAt, bool shadow = false)
    {
        var exception = new CommissionException
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = _branchId,
            OrderId = orderId, OrderNumber = "DK-X",
            CompletedAtUtc = firstSeenAt, IsShadow = shadow,
            Reason = "NoRateConfigured", Status = "Open",
            FirstSeenAtUtc = firstSeenAt, LastSeenAtUtc = firstSeenAt,
            AttemptCount = 1,
        };
        _db.CommissionExceptions.Add(exception);
        _db.SaveChanges();
        if (status != "Open")
        {
            // Save guard: resolution lands via the closing
            // transition only.
            exception.Status = status;
            exception.ResolutionKind = status;
            exception.ResolvedBy = _actor;
            exception.ResolvedAtUtc = firstSeenAt.AddHours(1);
            _db.SaveChanges();
        }
        _db.ChangeTracker.Clear();
    }

    private Guid SeedStatement(Guid tenantId, Guid episodeId,
        decimal gross = 30m, int accrualCount = 1, decimal reversal = 0m)
    {
        var preCredit = gross - reversal;
        var statement = new CommissionStatement
        {
            Id = Guid.NewGuid(), TenantId = tenantId,
            SubscriptionId = episodeId, Kind = "Canonical",
            OperationKey = "commission:" + Guid.NewGuid().ToString("N"),
            PeriodStartUtc = T0.AddDays(-35), PeriodEndUtc = T0.AddDays(-5),
            Currency = "PKR", GrossCommission = gross,
            ReversalTotal = reversal,
            ManualAdjustmentNet = 0m, PreCreditNetAmount = preCredit,
            CreditEarned = preCredit < 0 ? -preCredit : 0m,
            AmountDueAtIssue = preCredit > 0 ? preCredit : 0m,
            AccrualCount = accrualCount, AdjustmentCount = 0,
            Status = "Issued",
            IssuanceState = preCredit > 0 ? "PendingIssuance" : "NotRequired",
            IssuedAtUtc = T0.AddDays(-5),
        };
        _db.CommissionStatements.Add(statement);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return statement.Id;
    }

    private void SeedFacts(Guid tenantId, Guid orderId, DateTime completedAt)
        => _facts.ByOrder[orderId] = new CommissionOrderFacts(
            orderId, tenantId, Guid.NewGuid(), _branchId, "DK-F",
            "Storefront", "Delivery", 1000m, "PKR", completedAt);

    /// <summary>Sweep cursors: hold = "completed-orders" (retry
    /// position before the first deferred row), ahead =
    /// "completed-orders-ahead" (furthest history examined).
    /// Upserts so a test can advance the sweep between scans.</summary>
    private void SeedCursor(DateTime holdAt, DateTime? aheadAt = null,
        Guid? holdId = null, Guid? aheadId = null)
    {
        foreach (var (stream, at, id) in new[]
                 {
                     ("completed-orders", holdAt, holdId),
                     ("completed-orders-ahead", aheadAt ?? holdAt,
                         aheadId ?? holdId),
                 })
        {
            var row = _db.CommissionSyncStates
                .IgnoreQueryFilters().FirstOrDefault(x => x.Stream == stream);
            if (row is null)
                _db.CommissionSyncStates.Add(new CommissionSyncState
                {
                    Stream = stream, LastTimestampUtc = at, LastId = id,
                    UpdatedAtUtc = at, LastBatchCount = 0,
                });
            else
            {
                row.LastTimestampUtc = at;
                row.LastId = id;
                row.UpdatedAtUtc = at;
            }
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    /// <summary>One raw cursor row, null timestamp included —
    /// the broken-cursor shape (P2-1).</summary>
    private void SeedCursorRow(string stream, DateTime? at, Guid? id = null)
    {
        var row = _db.CommissionSyncStates
            .IgnoreQueryFilters().FirstOrDefault(x => x.Stream == stream);
        if (row is null)
            _db.CommissionSyncStates.Add(new CommissionSyncState
            {
                Stream = stream, LastTimestampUtc = at, LastId = id,
                UpdatedAtUtc = T0, LastBatchCount = 0,
            });
        else
        {
            row.LastTimestampUtc = at;
            row.LastId = id;
            row.UpdatedAtUtc = T0;
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    /// <summary>Tamper-shape seeding: raw update with FK
    /// enforcement off in the scratch database (SQLite PRAGMA /
    /// PostgreSQL session_replication_role on the context's own
    /// open connection), always restored. The shapes seeded
    /// this way are exactly the out-of-band writes the scan
    /// defends against; composite FKs prevent them through EF.</summary>
    private async Task RawUpdateFkOffAsync(
        FormattableString sqlite, FormattableString postgres)
    {
        await _db.Database.OpenConnectionAsync();
        try
        {
            if (_db.Database.ProviderName
                == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                await _db.Database.ExecuteSqlRawAsync(
                    "SET session_replication_role = replica");
                try
                {
                    await _db.Database.ExecuteSqlInterpolatedAsync(postgres);
                }
                finally
                {
                    await _db.Database.ExecuteSqlRawAsync(
                        "SET session_replication_role = origin");
                }
            }
            else
            {
                await _db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF");
                try
                {
                    await _db.Database.ExecuteSqlInterpolatedAsync(sqlite);
                }
                finally
                {
                    await _db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON");
                }
            }
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------
    // Clean seed
    // ------------------------------------------------------------------

    [Fact]
    public async Task CleanSeed_ZeroIssues_ReadOnly()
    {
        _flags.On.Add(_tenantId);
        var episode = SeedEpisode(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        // Accrued order + recent open exception + clean statement.
        var accruedOrder = Guid.NewGuid();
        SeedFacts(_tenantId, accruedOrder, T0.AddDays(-2));
        SeedAccrual(_tenantId, accruedOrder, T0.AddDays(-2));
        var exceptionOrder = Guid.NewGuid();
        SeedFacts(_tenantId, exceptionOrder, T0.AddHours(-2));
        SeedException(_tenantId, exceptionOrder, "Open", T0.AddHours(-1));
        var statementId = SeedStatement(_tenantId, episode);
        var claimedOrder = Guid.NewGuid();
        SeedFacts(_tenantId, claimedOrder, T0.AddDays(-6));
        SeedAccrual(_tenantId, claimedOrder, T0.AddDays(-6),
            statementId: statementId);
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = 3m, EffectiveFromUtc = T0.AddDays(-100),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-100),
        });
        _db.CommissionSyncStates.Add(new CommissionSyncState
        {
            Stream = "completed-orders",
            LastTimestampUtc = T0.AddMinutes(-5),
            UpdatedAtUtc = T0.AddMinutes(-5), LastBatchCount = 3,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var auditsBefore = await _db.AuditLogs.IgnoreQueryFilters().CountAsync();
        var alertsBefore = await _db.TenantAlerts.IgnoreQueryFilters().CountAsync();
        var result = await Scan().ScanAsync();

        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(0, result.CoexistenceOrders);
        Assert.Equal(0, result.FootingIssues);
        Assert.Equal(1, result.StatementsChecked);
        Assert.Equal(0, result.NegativeCreditTenants);
        Assert.Equal(0, result.RateOverlapIssues);
        Assert.Equal(0, result.ReconciliationIssues);
        Assert.Equal(1, result.OpenExceptions);
        Assert.Equal(0, result.OpenExceptionsOver24h);
        Assert.Equal(48, result.OldestUnstatementedAccrualAgeHours);
        Assert.Equal(0, result.StatementGenerationStaleTenants);
        Assert.Equal(0, result.SweepFailures);
        Assert.Equal(0, result.WaitingRefunds);
        Assert.Equal(0, result.PoisonCount);
        Assert.Equal(0, result.Waives24h);
        Assert.Same(result, _snapshot.Last);
        // Read-only: no audit rows, no tenant alerts created.
        Assert.Equal(auditsBefore,
            await _db.AuditLogs.IgnoreQueryFilters().CountAsync());
        Assert.Equal(alertsBefore,
            await _db.TenantAlerts.IgnoreQueryFilters().CountAsync());
    }

    // ------------------------------------------------------------------
    // (a) missing / deferred / shadow / outside-interval
    // ------------------------------------------------------------------

    [Fact]
    public async Task MissingOrders_LiveAndShadow_FlagOffDeferred_OutsideExcluded()
    {
        _flags.On.Add(_tenantId);
        _flags.On.Add(_thirdTenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-10)); // flag off
        SeedInterval(_thirdTenantId, "Shadow", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));       // missing
        SeedFacts(_otherTenantId, Guid.NewGuid(), T0.AddDays(-2));  // deferred
        SeedFacts(_thirdTenantId, Guid.NewGuid(), T0.AddDays(-2));  // missing (shadow)
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-20));      // outside interval
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddMinutes(-10));   // sweep grace
        SeedCursor(T0); // sweep has examined past every completion

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Equal(0, result.AgedDeferredOrders);
        Assert.False(result.MissingScanTruncated);
        Assert.False(result.MissingOrdersUnknown);
        Assert.Equal(2, result.ReconciliationIssues);
    }

    [Fact]
    public async Task MissingOrders_NoFactsPort_UnknownNotZero()
    {
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        var result = await Scan(withFacts: false).ScanAsync();
        Assert.Null(result.MissingOrders);
        Assert.True(result.MissingOrdersUnknown);
        Assert.False(result.MissingScanTruncated);
        Assert.Equal(0, result.ReconciliationIssues);
    }

    // ------------------------------------------------------------------
    // (b)+(f) coexistence and ageing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Coexistence_OpenAndWaived_AgeingCounts()
    {
        var openOrder = Guid.NewGuid();
        SeedAccrual(_tenantId, openOrder, T0.AddDays(-3));
        SeedException(_tenantId, openOrder, "Open", T0.AddDays(-3));
        var waivedOrder = Guid.NewGuid();
        SeedAccrual(_tenantId, waivedOrder, T0.AddDays(-2));
        SeedException(_tenantId, waivedOrder, "Waived", T0.AddDays(-2));
        SeedException(_tenantId, Guid.NewGuid(), "Open", T0.AddHours(-2));

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.CoexistenceOrders);
        Assert.Equal(2, result.OpenExceptions);
        Assert.Equal(1, result.OpenExceptionsOver24h);
        Assert.Equal(72, result.OldestOpenExceptionAgeHours);
    }

    // ------------------------------------------------------------------
    // (c) footing tamper + orphan claim
    // ------------------------------------------------------------------

    [Fact]
    public async Task Footing_TamperedStatementTotals_AndOrphanClaim()
    {
        var episode = SeedEpisode(_tenantId);
        // Stored gross 999 vs claimed accrual sum 30 (direct insert
        // bypassing the claim path — the tamper shape).
        var statementId = SeedStatement(_tenantId, episode, gross: 999m);
        SeedAccrual(_tenantId, Guid.NewGuid(), T0.AddDays(-6),
            statementId: statementId);
        // Orphan claim: StatementId naming no statement. The
        // composite claim FK prevents this shape through EF, so
        // seed it as the tamper it is — FK checks off, raw update
        // (SQLite leg; the scan leg is defence against exactly
        // this class of out-of-band write).
        var orphanAccrualId = SeedAccrual(_tenantId, Guid.NewGuid(),
            T0.AddDays(-6));
        var orphanStatementId = Guid.NewGuid();
        await RawUpdateFkOffAsync(
            $"UPDATE SUB_CommissionAccruals SET StatementId = {orphanStatementId} WHERE Id = {orphanAccrualId}",
            $"UPDATE subscription.\"SUB_CommissionAccruals\" SET \"StatementId\" = {orphanStatementId} WHERE \"Id\" = {orphanAccrualId}");
        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.StatementsChecked);
        Assert.Equal(2, result.FootingIssues);
    }

    // ------------------------------------------------------------------
    // (d) negative credit balances
    // ------------------------------------------------------------------

    [Fact]
    public async Task NegativeCredit_CommissionOverApplied_AndOverpayment()
    {
        var episode = SeedEpisode(_tenantId);
        var statementId = SeedStatement(_tenantId, episode, gross: 0m,
            accrualCount: 0, reversal: 100m);
        var credit = new CommissionCredit
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Currency = "PKR",
            Amount = 100m, SourceKind = "NegativeStatement",
            SourceStatementId = statementId, CreatedAtUtc = T0.AddDays(-5),
        };
        _db.CommissionCredits.Add(credit);
        var correction = new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            Kind = MoneyCorrectionKind.CommissionCreditRefunded,
            Amount = 150m, Currency = "PKR", Reason = "seed",
            Before = "100", After = "-50", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-4),
        };
        _db.MoneyCorrections.Add(correction);
        _db.SaveChanges();
        _db.CommissionCreditApplications.Add(new CommissionCreditApplication
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, CreditId = credit.Id,
            MoneyCorrectionId = correction.Id, Amount = 150m,
            CreatedAtUtc = T0.AddDays(-4),
        });
        // Overpayment ledger spent past what was earned (other tenant).
        _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _otherTenantId,
            Kind = MoneyCorrectionKind.CreditApplied,
            Amount = 500m, Currency = "PKR", Reason = "seed",
            Before = "0", After = "-500", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-4),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.NegativeCreditTenants);
    }

    // ------------------------------------------------------------------
    // (e) rate overlap / multiple open
    // ------------------------------------------------------------------

    [Fact]
    public async Task RateOverlap_DirectInsert_MultipleOpenScope()
    {
        // Open platform row plus a closed row inside its interval
        // (direct insert bypassing the rate service). Two OPEN
        // rows per scope are prevented by the partial unique
        // index itself, so MultipleOpenRateScopes is the scan's
        // defence if that constraint is ever absent — it reads 0
        // here while the overlap still alarms.
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = 3m, EffectiveFromUtc = T0.AddDays(-100),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-100),
        });
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Platform,
            RatePercent = 9m, EffectiveFromUtc = T0.AddDays(-50),
            EffectiveToUtc = T0.AddDays(-20),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-50),
        });
        // Clean tenant scope: contiguous, one open.
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Tenant,
            TenantId = _tenantId, RatePercent = 4m,
            EffectiveFromUtc = T0.AddDays(-50),
            EffectiveToUtc = T0.AddDays(-10),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-50),
        });
        _db.CommissionRates.Add(new CommissionRate
        {
            Id = Guid.NewGuid(), Scope = CommissionRateScope.Tenant,
            TenantId = _tenantId, RatePercent = 5m,
            EffectiveFromUtc = T0.AddDays(-10),
            Reason = "seed", CreatedBy = _actor,
            CreatedAtUtc = T0.AddDays(-10),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.RateOverlapIssues);
        Assert.Equal(0, result.MultipleOpenRateScopes);
    }

    // ------------------------------------------------------------------
    // (g) stale generation
    // ------------------------------------------------------------------

    [Fact]
    public async Task StaleGeneration_PendingFinalOld_AndOpenLiveNoWatermark()
    {
        // Closed Live 3 days ago with an unstatemented accrual:
        // pending final stale.
        SeedInterval(_tenantId, "Live", T0.AddDays(-20),
            closeAtUtc: T0.AddDays(-3));
        SeedAccrual(_tenantId, Guid.NewGuid(), T0.AddDays(-10));
        // Open Live for 40 days, episode covering, no watermark:
        // a canonical slice fell due over 24h ago.
        SeedEpisode(_otherTenantId, startsAt: T0.AddDays(-50));
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-40));
        // Fresh open Live: not stale.
        SeedEpisode(_thirdTenantId, startsAt: T0.AddDays(-50));
        SeedInterval(_thirdTenantId, "Live", T0.AddDays(-5));

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.StatementGenerationStaleTenants);
    }

    // ------------------------------------------------------------------
    // (h)+(i) sweep health, waiting, poison, events
    // ------------------------------------------------------------------

    [Fact]
    public async Task SweepHealth_WaitingPoison_AndEventCounts()
    {
        _db.CommissionSyncStates.Add(new CommissionSyncState
        {
            Stream = "completed-orders",
            LastTimestampUtc = T0.AddHours(-3),
            UpdatedAtUtc = T0.AddDays(-2), LastBatchCount = 0,
            LastError = "InvalidOperationException order=seed",
        });
        _db.CommissionSyncStates.Add(new CommissionSyncState
        {
            Stream = "refunds", LastTimestampUtc = T0.AddHours(-1),
            UpdatedAtUtc = T0.AddHours(-1), LastBatchCount = 0,
        });
        _db.CommissionRefundDrives.Add(new CommissionRefundDrive
        {
            OrderId = Guid.NewGuid(), TenantId = _tenantId,
            CreatedAtUtc = T0.AddDays(-2), UpdatedAtUtc = T0.AddDays(-2),
            AttemptCount = 6, LastError = "seed poison",
        });
        _db.CommissionRefundDrives.Add(new CommissionRefundDrive
        {
            OrderId = Guid.NewGuid(), TenantId = _tenantId,
            CreatedAtUtc = T0.AddHours(-5), UpdatedAtUtc = T0.AddHours(-5),
            AttemptCount = 1,
        });
        void Audit(string operation, string reason, DateTime at)
            => _db.AuditLogs.Add(new SubscriptionAuditLog
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                Operation = operation, EntityType = "seed",
                EntityId = "seed", ActorId = _actor, Reason = reason,
                OccurredAtUtc = at,
            });
        Audit("commission.exception_waived", "waived", T0.AddHours(-3));
        Audit("commission.exception_waived", "waived", T0.AddHours(-2));
        Audit("commission.exception_waived", "waived", T0.AddDays(-2));
        Audit("commission.platform_rate_set",
            "before 5%, after 3% from seed. Reason: seed", T0.AddHours(-4));
        Audit("commission.tenant_rate_set",
            "before 3%, after 5% from seed. Reason: seed", T0.AddHours(-4));
        Audit("commission.branch_rate_cleared",
            "cleared current 4%. Reason: seed", T0.AddHours(-4));
        // Scheduled-replacement semantics (P2-5): "before" is the
        // currently-effective rate. Replace scheduled 8 -> 6
        // while 5 effective: NOT a decrease. Replace scheduled
        // 3 -> 4 while 5 effective: decrease.
        Audit("commission.tenant_rate_set",
            "before 5%, after 6% from seed, replaced scheduled 8% from seed. Reason: seed",
            T0.AddHours(-4));
        Audit("commission.branch_rate_set",
            "before 5%, after 4% from seed, replaced scheduled 3% from seed. Reason: seed",
            T0.AddHours(-4));
        // Malformed audit text must not crash the scan or count.
        Audit("commission.platform_rate_set",
            "before 999999999999999999999999999999%, after 1% from seed",
            T0.AddHours(-4));
        Audit("commission.platform_rate_set", "garbage", T0.AddHours(-4));
        // Plan-version decreases are excluded by decision: no
        // commission.*_rate_set audit exists for the plan leg,
        // and an unknown operation never counts.
        Audit("commission.plan_rate_set",
            "before 5%, after 1% from seed", T0.AddHours(-4));
        void Manual(decimal amount, DateTime at)
            => _db.CommissionAdjustments.Add(new CommissionAdjustment
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                Kind = CommissionAdjustmentKinds.ManualDebit,
                Amount = amount, Currency = "PKR", Reason = "seed",
                ActorId = _actor, CreatedAtUtc = at,
                IdempotencyKey = "seed-" + Guid.NewGuid().ToString("N"),
            });
        Manual(15_000m, T0.AddHours(-6));
        Manual(5_000m, T0.AddHours(-6));
        Manual(20_000m, T0.AddDays(-2));
        // Unprocessed completion after the cursor proves lag.
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddHours(-2));
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.SweepFailures);
        Assert.Equal(48, result.OldestSweepErrorAgeHours);
        Assert.Equal(3, result.SweepCursorLagHours);
        Assert.Equal(2, result.WaitingRefunds);
        Assert.Equal(48, result.OldestWaitingRefundAgeHours);
        // Poison drive (attempts ≥5) + stale-error stream.
        Assert.Equal(2, result.PoisonCount);
        Assert.Equal(2, result.Waives24h);
        Assert.Equal(2, result.RateDecreases24h);
        Assert.Equal(1, result.RateClears24h);
        Assert.Equal(1, result.LargeManualAdjustments24h);

        var (waiting, oldestAge) = await Scan().WaitingRefundSummaryAsync();
        Assert.Equal(2, waiting);
        Assert.Equal(48, oldestAge);
    }

    // ------------------------------------------------------------------
    // Surface: queue-counts/attention health + permissions
    // ------------------------------------------------------------------

    [Fact]
    public async Task QueueCountsHealth_FromSnapshot_PermissionMatrix()
    {
        SeedException(_tenantId, Guid.NewGuid(), "Open", T0.AddDays(-3));
        _db.CommissionRefundDrives.Add(new CommissionRefundDrive
        {
            OrderId = Guid.NewGuid(), TenantId = _tenantId,
            CreatedAtUtc = T0.AddDays(-2), UpdatedAtUtc = T0.AddDays(-2),
            AttemptCount = 1,
        });
        _db.CommissionSyncStates.Add(new CommissionSyncState
        {
            Stream = "completed-orders", LastTimestampUtc = T0.AddHours(-3),
            UpdatedAtUtc = T0.AddHours(-3), LastError = "seed",
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        SubscriptionService Platform(
            CommissionReconciliationSnapshot? snapshot, params string[] permissions)
            => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
                permissions: new FakeSubscriptionPermissionChecker(
                    allowed: permissions),
                reconciliation: snapshot);

        // Before any scan: scanned-at null distinguishes unknown
        // from proven zero.
        var unscanned = await Platform(null,
                SubscriptionPermissionNames.PlatformManage)
            .GetCommissionQueueCountsAsync();
        Assert.True(unscanned.IsSuccess, unscanned.Failure?.Message);
        Assert.Null(unscanned.Value!.ReconciliationScannedAtUtc);
        Assert.Equal(0, unscanned.Value.WaitingRefunds);
        // Scanned-at-null defaults: unknown true, truncated
        // false, deferred zero (FE gates on the null stamp).
        Assert.True(unscanned.Value.MissingOrdersUnknown);
        Assert.False(unscanned.Value.ReconciliationScanTruncated);
        Assert.Equal(0, unscanned.Value.MissingOrdersDeferred);

        await Scan().ScanAsync();

        var subsOnly = Platform(_snapshot,
            SubscriptionPermissionNames.PlatformManage);
        var counts = await subsOnly.GetCommissionQueueCountsAsync();
        Assert.True(counts.IsSuccess, counts.Failure?.Message);
        Assert.Equal(1, counts.Value!.OpenExceptions);
        Assert.Equal(1, counts.Value.OpenExceptionsOver24h);
        Assert.Equal(72, counts.Value.OldestOpenExceptionAgeHours);
        Assert.Equal(1, counts.Value.WaitingRefunds);
        Assert.Equal(48, counts.Value.OldestWaitingRefundAgeHours);
        Assert.Equal(1, counts.Value.SweepFailures);
        Assert.Equal(T0, counts.Value.ReconciliationScannedAtUtc);

        var attention = await subsOnly.GetPlatformAttentionAsync();
        Assert.True(attention.IsSuccess, attention.Failure?.Message);
        Assert.Equal(counts.Value.OpenExceptionsOver24h,
            attention.Value!.OpenExceptionsOver24h);
        Assert.Equal(counts.Value.WaitingRefunds,
            attention.Value.WaitingRefunds);
        Assert.Equal(counts.Value.ReconciliationIssues,
            attention.Value.ReconciliationIssues);
        Assert.Equal(counts.Value.SweepFailures,
            attention.Value.SweepFailures);
        Assert.Equal(T0, attention.Value.ReconciliationScannedAtUtc);

        // Commission-only: queue-counts either-key with health,
        // attention still 403. Neither key: 403.
        var commissionOnly = Platform(_snapshot,
            SubscriptionPermissionNames.PlatformCommissionManage);
        var commissionCounts = await commissionOnly
            .GetCommissionQueueCountsAsync();
        Assert.True(commissionCounts.IsSuccess,
            commissionCounts.Failure?.Message);
        Assert.Equal(1, commissionCounts.Value!.WaitingRefunds);
        Assert.Equal(403,
            (await commissionOnly.GetPlatformAttentionAsync())
                .Failure!.HttpStatus);
        var neither = Platform(_snapshot, SubscriptionPermissionNames.View);
        Assert.Equal(403,
            (await neither.GetCommissionQueueCountsAsync())
                .Failure!.HttpStatus);

        // Live-vs-snapshot clamp (P2-7): resolve the exception
        // after the scan; the snapshot aged leg (1) must not
        // exceed the live open count (0), and the oldest-age
        // leg nulls.
        var exception = await _db.CommissionExceptions
            .IgnoreQueryFilters().FirstAsync(x => x.Status == "Open");
        exception.Status = "Waived";
        exception.ResolutionKind = "Waived";
        exception.ResolvedBy = _actor;
        exception.ResolvedAtUtc = T0;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var clamped = await subsOnly.GetCommissionQueueCountsAsync();
        Assert.True(clamped.IsSuccess, clamped.Failure?.Message);
        Assert.Equal(0, clamped.Value!.OpenExceptions);
        Assert.Equal(0, clamped.Value.OpenExceptionsOver24h);
        Assert.Null(clamped.Value.OldestOpenExceptionAgeHours);
        var clampedAttention = await subsOnly.GetPlatformAttentionAsync();
        Assert.Equal(0, clampedAttention.Value!.OpenExceptionsOver24h);
    }

    [Fact]
    public async Task ScanFailure_FactsPortThrows_SnapshotUnpublished()
    {
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Scan(new ThrowingFactsPort()).ScanAsync());
        Assert.Null(_snapshot.Last);

        // A later failure keeps the previous good snapshot —
        // stale-but-labelled beats blanked.
        var good = await Scan().ScanAsync();
        Assert.Same(good, _snapshot.Last);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Scan(new ThrowingFactsPort()).ScanAsync());
        Assert.Same(good, _snapshot.Last);
    }

    // ------------------------------------------------------------------
    // BILL-11 fix cycle: paging budget, cursor semantics, ageing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Truncation_RecentMissingDetectedDespiteOldVolume_WaivedCovered()
    {
        // 300 tenants with intervals: per-tenant budget floors
        // at 200 (100 recent + ~100 window). Tenant 0 has 250
        // old waived completions — the window slice truncates —
        // but the recent slice still examines the last 3 days,
        // so a recent missing order is detected and a recent
        // waived order is covered (not missing).
        _flags.On.Add(_tenantId);
        var tenants = new List<Guid> { _tenantId };
        for (var i = 0; i < 299; i++) tenants.Add(Guid.NewGuid());
        foreach (var tenantId in tenants)
            _db.CommissionEnablements.Add(new CommissionEnablement
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Mode = "Live",
                FromUtc = T0.AddDays(-35), Reason = "seed",
                CreatedBy = _actor, CreatedAtUtc = T0.AddDays(-35),
            });
        _db.SaveChanges();
        var waived = new List<CommissionException>();
        for (var i = 0; i < 250; i++)
        {
            var orderId = Guid.NewGuid();
            SeedFacts(_tenantId, orderId, T0.AddDays(-20).AddMinutes(i));
            waived.Add(new CommissionException
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                BranchId = _branchId, OrderId = orderId,
                OrderNumber = "DK-W", CompletedAtUtc = T0.AddDays(-20),
                Reason = "NoRateConfigured", Status = "Open",
                FirstSeenAtUtc = T0.AddDays(-20),
                LastSeenAtUtc = T0.AddDays(-20), AttemptCount = 1,
            });
        }
        var recentWaivedOrder = Guid.NewGuid();
        SeedFacts(_tenantId, recentWaivedOrder, T0.AddHours(-3));
        waived.Add(new CommissionException
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            BranchId = _branchId, OrderId = recentWaivedOrder,
            OrderNumber = "DK-W", CompletedAtUtc = T0.AddHours(-3),
            Reason = "NoRateConfigured", Status = "Open",
            FirstSeenAtUtc = T0.AddHours(-3),
            LastSeenAtUtc = T0.AddHours(-3), AttemptCount = 1,
        });
        _db.CommissionExceptions.AddRange(waived);
        _db.SaveChanges();
        foreach (var exception in waived)
        {
            exception.Status = "Waived";
            exception.ResolutionKind = "Waived";
            exception.ResolvedBy = _actor;
            exception.ResolvedAtUtc = T0.AddDays(-19);
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddHours(-2)); // recent missing
        SeedCursor(T0);

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.MissingOrders);
        Assert.Equal(0, result.MissingOrdersDeferred);
        Assert.True(result.MissingScanTruncated);
        Assert.False(result.MissingOrdersUnknown);
    }

    [Fact]
    public async Task DeferredUntilSweepPasses_ThenMissing()
    {
        // Sweep outage: completion after the processed-through
        // cursor is deferred, never missing, until catch-up
        // passes it.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursor(T0.AddDays(-3));

        var during = await Scan().ScanAsync();
        Assert.Equal(0, during.MissingOrders);
        Assert.Equal(1, during.MissingOrdersDeferred);
        Assert.Equal(72, during.SweepCursorLagHours);

        SeedCursor(T0);
        var after = await Scan().ScanAsync();
        Assert.Equal(1, after.MissingOrders);
        Assert.Equal(0, after.MissingOrdersDeferred);
        Assert.Null(after.SweepCursorLagHours);
    }

    [Fact]
    public async Task RecheckZone_DeferredWithin24h_MissingAfter()
    {
        // Flag re-enable catch-up (P2-1 examinable-age grace):
        // completions inside the deferred-recheck zone
        // (hold < completion <= ahead) defer until 24h after
        // max(completion, flag first observed on), then alarm
        // missing — genuine loss behind a deferred head cannot
        // mask forever, and a backlog older than 24h no longer
        // alarms the instant the flag comes back (the old
        // completion-age rule read the -2d completion missing
        // on this first scan).
        _flags.On.Add(_tenantId);
        _flags.On.Add(_otherTenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddHours(-12));
        SeedFacts(_otherTenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursor(T0.AddDays(-3), aheadAt: T0);

        var first = await Scan().ScanAsync();
        Assert.Equal(0, first.MissingOrders);
        Assert.Equal(2, first.MissingOrdersDeferred);

        _time.Now = _time.Now.AddHours(25);
        var after = await Scan().ScanAsync();
        Assert.Equal(2, after.MissingOrders);
        Assert.Equal(0, after.MissingOrdersDeferred);
    }

    [Fact]
    public async Task AgedDeferred_ExtendedWindow_CountsAsIssue()
    {
        // Flag off for 40 days: the completion is outside the
        // 35-day window, but the hold cursor extends the scan
        // window back to it and the aged deferral surfaces as
        // an issue instead of ageing out unseen.
        SeedInterval(_tenantId, "Live", T0.AddDays(-60));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-40));
        SeedCursor(T0.AddDays(-41), aheadAt: T0);

        var result = await Scan().ScanAsync();
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Equal(1, result.AgedDeferredOrders);
        Assert.Equal(1, result.ReconciliationIssues);
        Assert.False(result.MissingScanTruncated);
    }

    [Fact]
    public async Task StaleGeneration_EnableBeforeEpisode()
    {
        // Enabled 80d ago, first episode started 40d ago, no
        // statement: the first slice fell due 10d ago — stale.
        SeedInterval(_tenantId, "Live", T0.AddDays(-80));
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40));
        // Enabled before a still-future episode: honest
        // pending_episode, not stale.
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-80));
        SeedEpisode(_otherTenantId, startsAt: T0.AddDays(10));
        // Episode started 10d ago: first slice not due yet.
        SeedInterval(_thirdTenantId, "Live", T0.AddDays(-20));
        SeedEpisode(_thirdTenantId, startsAt: T0.AddDays(-10));

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.StatementGenerationStaleTenants);
    }

    [Fact]
    public async Task CursorLag_QuietPlatform_NoAlarm()
    {
        // Cursor 3 days old but no unprocessed completions
        // exist: healthy quiet sweep, no lag alarm. A missing
        // cursor with intervals is a sweep failure instead.
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedCursor(T0.AddDays(-3));
        var quiet = await Scan().ScanAsync();
        Assert.Null(quiet.SweepCursorLagHours);
        Assert.Equal(0, quiet.SweepFailures);

        _db.CommissionSyncStates.RemoveRange(
            _db.CommissionSyncStates.IgnoreQueryFilters().ToList());
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        var neverRan = await Scan().ScanAsync();
        Assert.Null(neverRan.SweepCursorLagHours);
        Assert.Equal(1, neverRan.SweepFailures);
    }

    [Fact]
    public async Task CrossTenantCreditApplication_Flagged()
    {
        // Tenant B spends tenant A's earn while B has its own
        // earn covering the amount: per-tenant and per-earn
        // sums foot, only the cross-tenant leg flags it.
        var episodeA = SeedEpisode(_tenantId);
        var statementA = SeedStatement(_tenantId, episodeA, gross: 0m,
            accrualCount: 0, reversal: 100m);
        var episodeB = SeedEpisode(_otherTenantId);
        var statementB = SeedStatement(_otherTenantId, episodeB, gross: 0m,
            accrualCount: 0, reversal: 100m);
        var earnA = new CommissionCredit
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Currency = "PKR",
            Amount = 100m, SourceKind = "NegativeStatement",
            SourceStatementId = statementA, CreatedAtUtc = T0.AddDays(-5),
        };
        var earnB = new CommissionCredit
        {
            Id = Guid.NewGuid(), TenantId = _otherTenantId, Currency = "PKR",
            Amount = 100m, SourceKind = "NegativeStatement",
            SourceStatementId = statementB, CreatedAtUtc = T0.AddDays(-5),
        };
        _db.CommissionCredits.AddRange(earnA, earnB);
        var correction = new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = _otherTenantId,
            Kind = MoneyCorrectionKind.CommissionCreditRefunded,
            Amount = 50m, Currency = "PKR", Reason = "seed",
            Before = "100", After = "50", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-4),
        };
        _db.MoneyCorrections.Add(correction);
        _db.SaveChanges();
        var application = new CommissionCreditApplication
        {
            Id = Guid.NewGuid(), TenantId = _otherTenantId,
            CreditId = earnB.Id, MoneyCorrectionId = correction.Id,
            Amount = 50m, CreatedAtUtc = T0.AddDays(-4),
        };
        _db.CommissionCreditApplications.Add(application);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        // The composite (TenantId, CreditId) FK prevents the
        // cross-tenant shape through EF; seed it as the tamper
        // it is.
        await RawUpdateFkOffAsync(
            $"UPDATE SUB_CommissionCreditApplications SET CreditId = {earnA.Id} WHERE Id = {application.Id}",
            $"UPDATE subscription.\"SUB_CommissionCreditApplications\" SET \"CreditId\" = {earnA.Id} WHERE \"Id\" = {application.Id}");

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.NegativeCreditTenants);
    }

    // ------------------------------------------------------------------
    // BILL-11 alarm-accuracy P2-1..P2-4
    // ------------------------------------------------------------------

    [Fact]
    public async Task SliceBudget_RecentOrdersAllExamined_NoDuplicateWaste()
    {
        // P2-2: 100 tenants => 500 budget/tenant. 300 orders in
        // the last 3 days: recent slice 250, disjoint window
        // slice empty, leftover 250 rolls back into the recent
        // extension — all 300 examined, not truncated. The old
        // full-window re-page spent the second 250 on
        // duplicates and never examined the newest 50.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-35));
        for (var i = 0; i < 99; i++)
            SeedInterval(Guid.NewGuid(), "Live", T0.AddDays(-35));
        for (var i = 0; i < 300; i++)
            SeedFacts(_tenantId, Guid.NewGuid(),
                T0.AddDays(-2).AddMinutes(i));
        SeedCursor(T0);

        var result = await Scan().ScanAsync();
        Assert.Equal(300, result.MissingOrders);
        Assert.Equal(0, result.MissingOrdersDeferred);
        Assert.False(result.MissingScanTruncated);
        Assert.False(result.MissingOrdersUnknown);
    }

    [Fact]
    public async Task SliceBudget_GenuineOverBudget_TruncatesRecentFirst()
    {
        // P2-2 over-budget: 600 recent missing + 100 old waived
        // on a 500 budget. Recent 250 first, window slice
        // examines the 100 old (waived, covered), leftover 150
        // extends recent: 400 recent missing counted, truncated
        // honestly — recent orders win the first half and the
        // leftover, old history never re-pages recent rows.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-35));
        for (var i = 0; i < 99; i++)
            SeedInterval(Guid.NewGuid(), "Live", T0.AddDays(-35));
        for (var i = 0; i < 600; i++)
            SeedFacts(_tenantId, Guid.NewGuid(),
                T0.AddDays(-2).AddMinutes(i));
        var waived = new List<CommissionException>();
        for (var i = 0; i < 100; i++)
        {
            var orderId = Guid.NewGuid();
            SeedFacts(_tenantId, orderId, T0.AddDays(-20).AddMinutes(i));
            waived.Add(new CommissionException
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                BranchId = _branchId, OrderId = orderId,
                OrderNumber = "DK-W", CompletedAtUtc = T0.AddDays(-20),
                Reason = "NoRateConfigured", Status = "Open",
                FirstSeenAtUtc = T0.AddDays(-20),
                LastSeenAtUtc = T0.AddDays(-20), AttemptCount = 1,
            });
        }
        _db.CommissionExceptions.AddRange(waived);
        _db.SaveChanges();
        foreach (var exception in waived)
        {
            exception.Status = "Waived";
            exception.ResolutionKind = "Waived";
            exception.ResolvedBy = _actor;
            exception.ResolvedAtUtc = T0.AddDays(-19);
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        SeedCursor(T0);

        var result = await Scan().ScanAsync();
        Assert.Equal(400, result.MissingOrders);
        Assert.Equal(0, result.MissingOrdersDeferred);
        Assert.True(result.MissingScanTruncated);
        Assert.False(result.MissingOrdersUnknown);
    }

    [Fact]
    public async Task Rotation_OverSubscribedBudget_DifferentSubsetNoTwoDayStarvation()
    {
        // P2-3: 260 tenants each consuming the 200 floor =
        // 52,000 > 50,000 total budget, so 250 are visited and
        // 10 are not: truncated + unknown. Next day the visit
        // window advances 250 places, so the unscanned set is
        // disjoint — no tenant starved two consecutive days —
        // and the scanned subset differs.
        var tenants = Enumerable.Range(1, 260)
            .Select(i => new Guid(i, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))
            .ToList();
        foreach (var tenantId in tenants)
        {
            _db.CommissionEnablements.Add(new CommissionEnablement
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Mode = "Live",
                FromUtc = T0.AddDays(-35), Reason = "seed",
                CreatedBy = _actor, CreatedAtUtc = T0.AddDays(-35),
            });
            for (var i = 0; i < 200; i++)
                SeedFacts(tenantId, Guid.NewGuid(),
                    T0.AddDays(-2).AddMinutes(i));
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        SeedCursor(T0);

        var day1 = await Scan().ScanAsync();
        var visited1 = _facts.TenantsQueried.ToHashSet();
        Assert.True(day1.MissingScanTruncated);
        Assert.True(day1.MissingOrdersUnknown);
        Assert.Equal(250, visited1.Count);
        var unscanned1 = tenants.Where(t => !visited1.Contains(t)).ToHashSet();
        Assert.Equal(10, unscanned1.Count);

        _facts.TenantsQueried.Clear();
        _time.Now = _time.Now.AddDays(1);
        var day2 = await Scan().ScanAsync();
        var visited2 = _facts.TenantsQueried.ToHashSet();
        Assert.True(day2.MissingScanTruncated);
        Assert.True(day2.MissingOrdersUnknown);
        Assert.Equal(250, visited2.Count);
        Assert.NotEqual(visited1, visited2);
        var unscanned2 = tenants.Where(t => !visited2.Contains(t)).ToHashSet();
        Assert.Equal(10, unscanned2.Count);
        Assert.Empty(unscanned1.Intersect(unscanned2));
    }

    [Fact]
    public async Task RecheckGrace_ReEnableBacklog_DeferredThenMissingAfterGrace()
    {
        // P2-1: flag off 10d, backlog completion 9d old in the
        // recheck zone (hold before it, ahead past it).
        // Re-enable must not read it missing before the sweep
        // recheck has had its grace: deferred on the first
        // flag-on scan, missing 24h after flag-on was first
        // observed.
        SeedInterval(_tenantId, "Live", T0.AddDays(-20));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-9));
        SeedCursor(T0.AddDays(-10), aheadAt: T0);

        var flagOff = await Scan().ScanAsync();
        Assert.Equal(0, flagOff.MissingOrders);
        Assert.Equal(1, flagOff.MissingOrdersDeferred);

        _flags.On.Add(_tenantId);
        var reEnabled = await Scan().ScanAsync();
        Assert.Equal(0, reEnabled.MissingOrders);
        Assert.Equal(1, reEnabled.MissingOrdersDeferred);

        _time.Now = _time.Now.AddHours(25);
        var afterGrace = await Scan().ScanAsync();
        Assert.Equal(1, afterGrace.MissingOrders);
        Assert.Equal(0, afterGrace.MissingOrdersDeferred);
    }

    [Fact]
    public async Task RecheckGrace_CursorPassAlarmsBeforeGraceExpires()
    {
        // P2-1: the hold cursor passing the candidate is proof
        // the sweep examined and decided it — missing at once,
        // no waiting out the examinable grace.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-20));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-9));
        SeedCursor(T0.AddDays(-10), aheadAt: T0);

        var recheck = await Scan().ScanAsync();
        Assert.Equal(0, recheck.MissingOrders);
        Assert.Equal(1, recheck.MissingOrdersDeferred);

        SeedCursor(T0);
        var passed = await Scan().ScanAsync();
        Assert.Equal(1, passed.MissingOrders);
        Assert.Equal(0, passed.MissingOrdersDeferred);
    }

    [Fact]
    public async Task CursorBoundary_SameTimestampIdDecides()
    {
        // P2-1 timestamp-tie: hold = ahead = (T0-2d, 8000…).
        // Same-timestamp candidates: id before the cursor and
        // the cursor row itself are decided (missing); id
        // after the cursor is unexamined (deferred) — the old
        // timestamp-only comparison read all three missing.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        var cursorId = Guid.Parse("80000000-0000-0000-0000-000000000000");
        SeedFacts(_tenantId,
            Guid.Parse("10000000-0000-0000-0000-000000000000"),
            T0.AddDays(-2));
        SeedFacts(_tenantId, cursorId, T0.AddDays(-2));
        SeedFacts(_tenantId,
            Guid.Parse("f0000000-0000-0000-0000-000000000000"),
            T0.AddDays(-2));
        SeedCursor(T0.AddDays(-2), holdId: cursorId);

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
    }

    [Fact]
    public async Task CursorBoundary_LegacyIdLessCursor_DefersExactTimestamp()
    {
        // P2-1 + BILL-11 O2: legacy cursor rows with no
        // LastId. A candidate strictly inside the recheck zone
        // alarms after the grace; a candidate exactly at the
        // id-less ahead timestamp cannot be proven examined,
        // so it stays deferred however old the flag-on
        // observation — never missing on timestamp alone —
        // until the cursor is rewritten with LastId.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2).AddHours(-1));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursor(T0.AddDays(-3), aheadAt: T0.AddDays(-2));

        var first = await Scan().ScanAsync();
        Assert.Equal(0, first.MissingOrders);
        Assert.Equal(2, first.MissingOrdersDeferred);

        _time.Now = _time.Now.AddHours(25);
        var after = await Scan().ScanAsync();
        Assert.Equal(1, after.MissingOrders);
        Assert.Equal(1, after.MissingOrdersDeferred);
        Assert.Equal(0, after.AgedDeferredOrders);

        // Sweep rewrites the ahead cursor with a LastId past
        // the boundary candidate: now examination is proven
        // (recheck zone, grace long expired) and it alarms.
        SeedCursor(T0.AddDays(-3), aheadAt: T0.AddDays(-2),
            aheadId: Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        var rewritten = await Scan().ScanAsync();
        Assert.Equal(2, rewritten.MissingOrders);
        Assert.Equal(0, rewritten.MissingOrdersDeferred);
    }

    [Fact]
    public async Task CursorBoundary_LegacyIdLessAged_CountsAgedDeferredNotMissing()
    {
        // BILL-11 O2 bound: the id-less boundary deferral is
        // not permanent silence. A boundary candidate older
        // than the 35-day window counts aged-deferred (an
        // issue) even while the cursor stays id-less — it
        // alarms through that leg, never as missing on the
        // unproven timestamp.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-40));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-36));
        SeedCursor(T0.AddDays(-37), aheadAt: T0.AddDays(-36));

        var result = await Scan().ScanAsync();
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Equal(1, result.AgedDeferredOrders);
        Assert.True(result.ReconciliationIssues >= 1);
    }

    [Fact]
    public async Task FlagStampMap_EvictsTenantsNotObservedForOver370Days()
    {
        // BILL-11 O3: a tenant not observed flag-on for over
        // 370d is evicted from the stamp map — its next
        // observation re-stamps, so a recheck-zone candidate
        // defers for a fresh grace (bounded false-negative)
        // instead of alarming against the ancient stamp, and
        // churned tenants cannot grow the map without limit.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedCursor(T0);
        var first = await Scan().ScanAsync();
        Assert.Equal(0, first.MissingOrders);

        var later = T0.AddDays(671);
        _time.Now = new DateTimeOffset(later, TimeSpan.Zero);
        SeedFacts(_tenantId, Guid.NewGuid(), later.AddDays(-2));
        SeedCursor(later.AddDays(-3), aheadAt: later);

        var result = await Scan().ScanAsync();
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
    }

    [Fact]
    public async Task BrokenCursor_NullHoldTimestamp_SweepFailure()
    {
        // P2-1: hold row exists with a null timestamp = broken
        // cursor. The usable ahead position still classifies
        // (recheck zone, grace defers), lag stays unknown, and
        // the failure count carries the alarm.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursorRow("completed-orders", null);
        SeedCursorRow("completed-orders-ahead", T0);

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.SweepFailures);
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Null(result.SweepCursorLagHours);
    }

    [Fact]
    public async Task BrokenCursor_NullAheadTimestamp_FailureAndLagFromHold()
    {
        // P2-1: ahead row null-timestamped = broken cursor;
        // classification and lag fall back to the usable hold
        // position instead of going blind.
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursorRow("completed-orders", T0.AddDays(-3));
        SeedCursorRow("completed-orders-ahead", null);

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.SweepFailures);
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Equal(72, result.SweepCursorLagHours);
    }

    [Fact]
    public async Task BrokenCursor_BothNull_TwoFailuresDeferred()
    {
        _flags.On.Add(_tenantId);
        SeedInterval(_tenantId, "Live", T0.AddDays(-10));
        SeedFacts(_tenantId, Guid.NewGuid(), T0.AddDays(-2));
        SeedCursorRow("completed-orders", null);
        SeedCursorRow("completed-orders-ahead", null);

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.SweepFailures);
        Assert.Equal(0, result.MissingOrders);
        Assert.Equal(1, result.MissingOrdersDeferred);
        Assert.Null(result.SweepCursorLagHours);
    }

    [Fact]
    public async Task StaleGeneration_EnableMidEpisode_AnchorsAtEpisodeStart()
    {
        // P2-4: enabling 20d into an episode anchors the first
        // slice at the episode start (generator derivation), so
        // it falls due at From+10d, not From+30d.
        SeedEpisode(_tenantId, startsAt: T0.AddDays(-40));
        SeedInterval(_tenantId, "Live", T0.AddDays(-20)); // due T0-10: stale
        SeedEpisode(_otherTenantId, startsAt: T0.AddDays(-29));
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-9)); // due T0+1: not yet
        // Successor truncation: slice [T0-15, successor T0-2)
        // fell due at the successor start, well before
        // anchor+30d (T0+10).
        SeedEpisode(_thirdTenantId, startsAt: T0.AddDays(-20),
            cancelledAt: T0.AddDays(-3));
        SeedEpisode(_thirdTenantId, startsAt: T0.AddDays(-2));
        SeedInterval(_thirdTenantId, "Live", T0.AddDays(-15));

        var result = await Scan().ScanAsync();
        Assert.Equal(2, result.StatementGenerationStaleTenants);
    }

    [Fact]
    public async Task StaleGeneration_OpenLiveNoEpisode_StaleAfter30Days()
    {
        // P2-4 no-episode rule: open Live with no episode ever
        // (precondition should prevent it) flags stale 30d
        // after From instead of reading healthy forever; a
        // recent enablement is not stale yet.
        SeedInterval(_tenantId, "Live", T0.AddDays(-40));
        SeedInterval(_otherTenantId, "Live", T0.AddDays(-10));
        SeedInterval(_thirdTenantId, "Live", T0.AddDays(-30));

        var result = await Scan().ScanAsync();
        Assert.Equal(1, result.StatementGenerationStaleTenants);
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

    private sealed class FakeFactsPort : ICommissionOrderFactsPort
    {
        public Dictionary<Guid, CommissionOrderFacts> ByOrder { get; } = new();

        /// <summary>Tenants the per-tenant leg was queried for
        /// since the last clear — the rotation test's visited
        /// set (P2-3).</summary>
        public HashSet<Guid> TenantsQueried { get; } = new();

        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult(ByOrder.GetValueOrDefault(orderId));

        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
        {
            var history = ByOrder.Values
                .Where(x => x.CompletedAtUtc is { } c && c >= fromUtc)
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(x.OrderId.ToString("N"),
                            afterOrderId.Value.ToString("N")) > 0))
                .Take(take).ToList();
            return Task.FromResult(new CommissionOrderFactsPage(
                history,
                history.Count == 0 ? null : history[^1].CompletedAtUtc,
                history.Count == 0 ? null : history[^1].OrderId,
                history.Count));
        }

        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            TenantsQueried.Add(tenantId);
            var history = ByOrder.Values
                .Where(x => x.TenantId == tenantId
                    && x.CompletedAtUtc is { } c
                    && c >= fromUtc && c < toUtcExclusive)
                .OrderBy(x => x.CompletedAtUtc)
                .ThenBy(x => x.OrderId.ToString("N"), StringComparer.Ordinal)
                .Where(x => afterCompletedAtUtc is null || afterOrderId is null
                    || x.CompletedAtUtc > afterCompletedAtUtc.Value
                    || (x.CompletedAtUtc == afterCompletedAtUtc.Value
                        && string.CompareOrdinal(x.OrderId.ToString("N"),
                            afterOrderId.Value.ToString("N")) > 0))
                .Take(take).ToList();
            return Task.FromResult(new CommissionOrderFactsPage(
                history,
                history.Count == 0 ? null : history[^1].CompletedAtUtc,
                history.Count == 0 ? null : history[^1].OrderId,
                history.Count));
        }
    }

    private sealed class ThrowingFactsPort : ICommissionOrderFactsPort
    {
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => throw new InvalidOperationException("facts down");
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
            => throw new InvalidOperationException("facts down");
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => throw new InvalidOperationException("facts down");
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
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
