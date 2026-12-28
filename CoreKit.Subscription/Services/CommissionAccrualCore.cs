using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// A concurrent claim took part of this claim's selected set
/// between selection and stamp (SQLite fallback claim,
/// BILL-11 alarm-accuracy P2-5). Retryable by construction:
/// IsRetryableRace recognises it, the claim transaction rolls
/// back whole, and the caller re-derives to the winner's
/// outcome — never a second statement/invoice double-counting
/// the winner's rows.
/// </summary>
internal sealed class CommissionClaimRaceException(string message)
    : Exception(message);

/// <summary>
/// Shared commission money core (BILL-04, D-174): the exactly-once
/// accrual/exception protocol every entry point funnels through —
/// completion hook, reconciliation sweep, exception retry and
/// operator recovery. Dedicated Commission* classes only, never
/// SubscriptionService partials (programme shape).
///
/// Exactly-once closure (BILL-02 §5.4): every order transaction
/// first takes the per-order advisory lock
/// commission:order:{orderId:N} on PostgreSQL, re-checks BOTH the
/// accrual and exception tables inside the lock, and relies on
/// UNIQUE(OrderId) on both as final arbiters — a unique-violation
/// loser re-reads the winner and returns its outcome, never a 500.
/// SQLite tests are sequential; the unique constraints still
/// arbitrate and the same retry path runs.
///
/// Eligibility is interval-structural (§2.2/§2.3): completion inside
/// a [FromUtc, ToUtc) enablement interval decides, the
/// subscription.commission flag is only a processing gate — flag
/// off defers (no row), release catch-up accrues; outside every
/// interval is a terminal skip forever. Episode capture (§5.2)
/// happens at first attempt and is never re-captured, so delayed
/// processing and recovery price the plan leg from the captured
/// PlanVersionId at completion-time legs, never current rates.
///
/// Audit: operator acts (enable/disable/recover/waive) write exactly
/// one audit row in the same transaction. System accrual/exception
/// lifecycle writes no audit row — the accrual/exception row itself
/// is the financial record, and a per-order audit row would flood
/// the tenant audit projection the spec keeps plain-words.
/// </summary>
internal sealed class CommissionAccrualCore
{
    internal const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    internal const string CompletedOrdersStream = "completed-orders";

    private readonly SubscriptionDbContext _db;
    private readonly TimeProvider _time;
    private readonly IFeatureFlagEvaluator? _flags;
    private readonly ICommissionOrderFactsPort? _facts;
    private readonly ICommissionRefundFactsPort? _refundFacts;
    private readonly CommissionRateResolver _resolver;

    public CommissionAccrualCore(SubscriptionDbContext db, TimeProvider time,
        IFeatureFlagEvaluator? flags = null, ICommissionOrderFactsPort? facts = null,
        CommissionRateResolver? resolver = null,
        ICommissionRefundFactsPort? refundFacts = null)
    {
        _db = db;
        _time = time;
        _flags = flags;
        _facts = facts;
        _refundFacts = refundFacts;
        _resolver = resolver ?? new CommissionRateResolver(db);
    }

    internal SubscriptionDbContext Db => _db;
    internal ICommissionOrderFactsPort? FactsPort => _facts;
    internal ICommissionRefundFactsPort? RefundFactsPort => _refundFacts;
    internal DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    internal static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    internal static decimal CommissionFor(decimal orderTotal, decimal ratePercent)
        => Math.Round(orderTotal * ratePercent / 100m, 2, MidpointRounding.AwayFromZero);

    /// <summary>Refund reversal cumulative target (BILL-02 §6.1):
    /// min(C, Round(C × R / T, 2, AwayFromZero)) for accrual
    /// commission C on order total T with cumulative refunds R
    /// read from Orders at processing time. Zero-total orders
    /// target 0 by guard. The caller subtracts prior reversals,
    /// so partial/multiple refunds foot exactly (residual lands
    /// in the last adjustment) and a full refund reverses
    /// exactly C — never more, never negative. Worked pin:
    /// T=999, C=24.98, refunds 333×3 → 8.33 / 8.32 / 8.33.</summary>
    internal static decimal ReversalTarget(decimal commission, decimal orderTotal,
        decimal cumulativeRefunded)
    {
        if (orderTotal <= 0m || commission <= 0m || cumulativeRefunded <= 0m)
            return 0m;
        var proportional = Math.Round(
            commission * cumulativeRefunded / orderTotal, 2,
            MidpointRounding.AwayFromZero);
        return Math.Min(commission, proportional);
    }

    /// <summary>Flag gate, fail closed: no evaluator registered, an
    /// evaluator failure, or a dark/killed/blocked flag all mean
    /// off. Accrual creation pauses; eligibility is unchanged.</summary>
    internal async Task<bool> FlagOnAsync(Guid tenantId, CancellationToken ct)
    {
        if (_flags is null || tenantId == Guid.Empty) return false;
        try
        {
            return await _flags.IsEnabledAsync(
                KnownFeatureFlags.SubscriptionCommission, tenantId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Episode capture + interval lookup
    // ------------------------------------------------------------------

    /// <summary>The episode covering the instant (§5.2): latest
    /// StartsAtUtc at or before it with no cancellation at or before
    /// it, ties broken by episode Id ordinal. Null when no episode
    /// covers it — the plan leg is then absent and resolution falls
    /// to platform; there is no NoSubscription exception. Accrual
    /// and recovery use this covering-only rule (money truth);
    /// display previews add the latest-overall fallback below —
    /// that difference is deliberate (P2-2).</summary>
    internal async Task<TenantSubscription?> CoveringEpisodeAsync(
        Guid tenantId, DateTime atUtc, CancellationToken ct)
    {
        var episodes = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .ToListAsync(ct);
        return CommissionStatementCore.CoveringEpisode(episodes, atUtc);
    }

    /// <summary>Latest episode overall, future-dated included.
    /// Display-preview fallback only (platform effective-rate
    /// preview §9.1 #10, enable/shadow warnings): never an
    /// accrual input.</summary>
    internal async Task<TenantSubscription?> LatestEpisodeAsync(Guid tenantId, CancellationToken ct)
    {
        var episodes = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .ToListAsync(ct);
        return CommissionStatementCore.LatestEpisode(episodes);
    }

    internal async Task<bool> AnyEpisodeAsync(Guid tenantId, CancellationToken ct)
        => await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId, ct);

    /// <summary>The interval containing the instant, half-open
    /// [FromUtc, ToUtc). Tracked=false for eligibility reads; the
    /// enablement service loads its own tracked rows under its lock.</summary>
    internal async Task<CommissionEnablement?> IntervalAtAsync(
        Guid tenantId, DateTime atUtc, CancellationToken ct)
        => await _db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && x.FromUtc <= atUtc
                && (x.ToUtc == null || x.ToUtc > atUtc))
            .OrderByDescending(x => x.FromUtc)
            .FirstOrDefaultAsync(ct);

    internal async Task<CommissionEnablement?> OpenIntervalAsync(Guid tenantId, CancellationToken ct)
        => await _db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ToUtc == null, ct);

    // ------------------------------------------------------------------
    // The exactly-once order protocol
    // ------------------------------------------------------------------

    internal sealed record WorkResult<T>(T Value, bool Commit);

    /// <summary>Runs work in one transaction under the per-order
    /// advisory lock (PostgreSQL; REPEATABLE READ by default so
    /// rate legs and episode capture read one snapshot). One retry
    /// on a unique violation or serialization failure: the retry
    /// re-reads both tables inside the lock and returns the
    /// winner's outcome. Callers whose correctness depends on
    /// seeing a lock predecessor's committed rows for DISTINCT
    /// keys (refund reversals: one row per payment, no unique
    /// conflict to force a retry) must pass READ COMMITTED: an RR
    /// snapshot is taken at the lock statement, before blocking,
    /// so a waiter would read a stale prior-reversal sum and
    /// over-reverse (BILL-05 PG race proof).</summary>
    internal async Task<T> ExecuteOrderLockedAsync<T>(Guid orderId,
        Func<CancellationToken, Task<WorkResult<T>>> work, CancellationToken ct,
        IsolationLevel isolation = IsolationLevel.RepeatableRead)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var strategy = _db.Database.CreateExecutionStrategy();
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = _db.Database.ProviderName == NpgsqlProviderName
                        ? await _db.Database.BeginTransactionAsync(isolation, ct)
                        : await _db.Database.BeginTransactionAsync(ct);
                    try
                    {
                        if (_db.Database.ProviderName == NpgsqlProviderName)
                        {
                            var key = $"commission:order:{orderId:N}";
                            await _db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
                        }
                        var result = await work(ct);
                        if (!result.Commit)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            return result.Value;
                        }
                        await _db.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        return result.Value;
                    }
                    catch
                    {
                        try { await tx.RollbackAsync(ct); }
                        finally { _db.ChangeTracker.Clear(); }
                        throw;
                    }
                });
            }
            catch (Exception ex) when (attempt == 0 && IsRetryableRace(ex))
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    internal static bool IsRetryableRace(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is CommissionClaimRaceException)
                return true;
            if (current is Npgsql.PostgresException { SqlState: "23505" or "40001" })
                return true;
            // SQLite races (no advisory locks there): extended
            // code 2067 = SQLITE_CONSTRAINT_UNIQUE (a concurrent
            // winner took the unique), and busy/locked — error
            // 5/6, extended 261/262/517 (BUSY_RECOVERY /
            // LOCKED_SHAREDCACHE / BUSY_SNAPSHOT) — where the
            // single-writer lock, not a defect, refused this
            // attempt. Both roll back and re-derive to the
            // winner's outcome under the callers' existing
            // attempt caps; neither may surface as a second
            // claim or a 500 for losing a race (BILL-11
            // alarm-accuracy P2-5).
            if (current.GetType().Name == "SqliteException")
            {
                var extended = current.GetType()
                    .GetProperty("SqliteExtendedErrorCode")?.GetValue(current);
                var error = current.GetType()
                    .GetProperty("SqliteErrorCode")?.GetValue(current);
                if (extended is 2067 or 261 or 262 or 517
                    || error is 5 or 6)
                    return true;
            }
        }
        return false;
    }

    /// <summary>SQLite busy/locked subset of IsRetryableRace
    /// (BILL-11 observation O1/O4): the single-writer lock
    /// refused this attempt and NO concurrent winner is proven
    /// by the error itself — unlike a unique violation (2067 /
    /// 23505), where a winner row exists by construction.
    /// Callers that swallow a race on the assumption a winner
    /// stands must re-prove the winner or rethrow this, and
    /// claim-retry exhaustion driven by it is a busy block,
    /// not a flag/race outcome. PostgreSQL has no busy leg
    /// here (advisory locks queue instead of refusing).</summary>
    internal static bool IsBusyRace(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().Name != "SqliteException") continue;
            var extended = current.GetType()
                .GetProperty("SqliteExtendedErrorCode")?.GetValue(current);
            var error = current.GetType()
                .GetProperty("SqliteErrorCode")?.GetValue(current);
            if (extended is 261 or 262 or 517 || error is 5 or 6)
                return true;
        }
        return false;
    }

    /// <summary>Process one completed order's facts. Identity
    /// (tenant, order, completion instant) must be attributable or
    /// no row is created. Caller supplies fresh authoritative facts
    /// (hook/sweep/retry re-read); snapshot-only facts are never
    /// priced.</summary>
    internal async Task<CommissionProcessingResult> ProcessFactsAsync(
        CommissionOrderFacts facts, CancellationToken ct)
    {
        if (facts.TenantId == Guid.Empty || facts.OrderId == Guid.Empty)
            return new CommissionProcessingResult("FactsUnattributable", null, null);
        if (facts.CompletedAtUtc is null)
            return new CommissionProcessingResult("NotCompleted", null, null);
        var completedAt = NormalizeUtc(facts.CompletedAtUtc.Value);
        facts = facts with { CompletedAtUtc = completedAt };

        return await ExecuteOrderLockedAsync(facts.OrderId, async token =>
        {
            var now = UtcNow;
            var accrual = await LoadAccrualAsync(facts.OrderId, token);
            var exception = await LoadExceptionAsync(facts.OrderId, token);

            if (accrual is not null)
            {
                if (exception is { Status: "Open" })
                {
                    // BILL-06 (BILL-05 P1 residual): heal-close
                    // defers while the flag is off. Closing the
                    // exception now would remove the order from
                    // the retry rotation while its refund drive
                    // also defers on the flag — the waiting
                    // reversal could fall out of every stream.
                    // Leaving it Open keeps the retry presenting
                    // it; on release the heal + drive complete.
                    if (!await FlagOnAsync(accrual.TenantId, token))
                        return new WorkResult<CommissionProcessingResult>(
                            new CommissionProcessingResult(
                                "FlagOffDeferred", accrual.Id, exception.Id), true);
                    // Accrual stands (financial fact); the open
                    // exception auto-closes in the same transaction,
                    // with the durable refund-drive marker staged
                    // beside it. Distinct outcome: healing the
                    // anomaly is new work for sweep cadence, a
                    // plain re-presentation of an accrued order
                    // is not.
                    CloseException(exception, "Resolved", "ResolvedByAccrual",
                        accrual.Id, actorId: null, note: null, now);
                    await StageRefundDriveMarkerAsync(
                        accrual.TenantId, accrual.OrderId, now, token);
                    return new WorkResult<CommissionProcessingResult>(
                        new CommissionProcessingResult("ExceptionAutoClosed", accrual.Id, exception.Id), true);
                }
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult("AlreadyAccrued", accrual.Id, exception?.Id), true);
            }
            if (exception is { Status: "Waived" })
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult("AlreadyWaived", null, exception.Id), true);
            if (exception is { Status: "Resolved" })
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult("AlreadyAccrued",
                        exception.ResolvedAccrualId, exception.Id), true);

            // Eligibility: interval membership at completion. An
            // existing open exception proves an interval covered
            // completion at first attempt; its IsShadow is frozen
            // even if enablement has since changed.
            bool isShadow;
            Guid? subscriptionId;
            Guid? planVersionId;
            // CT-02 (D-176): trial/status snapshot captured with the
            // episode at first attempt, never re-derived later.
            CommissionTrialSnapshot.Snapshot snapshot;
            if (exception is not null)
            {
                isShadow = exception.IsShadow;
                subscriptionId = exception.SubscriptionId;
                planVersionId = exception.PlanVersionId;
                snapshot = new CommissionTrialSnapshot.Snapshot(
                    exception.SubscriptionStatusAtCompletion,
                    exception.IsTrialAtCompletion);
            }
            else
            {
                var interval = await IntervalAtAsync(facts.TenantId, completedAt, token);
                if (interval is null)
                    return new WorkResult<CommissionProcessingResult>(
                        new CommissionProcessingResult("OutsideInterval", null, null), true);
                isShadow = interval.Mode == CommissionEnablementModes.Shadow;
                var episode = await CoveringEpisodeAsync(facts.TenantId, completedAt, token);
                subscriptionId = episode?.Id;
                planVersionId = episode?.PlanVersionId;
                snapshot = CommissionTrialSnapshot.Derive(episode, completedAt);
            }

            // Flag is a processing gate, never eligibility: off
            // defers with no row created or attempt counted, and
            // sweep catch-up on release prices the same facts.
            if (!await FlagOnAsync(facts.TenantId, token))
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult("FlagOffDeferred", null, exception?.Id), true);

            var verdict = ClassifyFacts(facts);
            if (verdict != FactsVerdict.Ok)
            {
                var reason = verdict == FactsVerdict.CurrencyMismatch
                    ? "CurrencyMismatch" : "OrderFactsMissing";
                var opened = exception is null;
                var material = UpsertException(ref exception, facts, isShadow,
                    subscriptionId, planVersionId, reason, now, snapshot);
                if (opened && !isShadow)
                    await StageFirstOpenAlertAsync(facts.TenantId, exception!, subscriptionId, now, token);
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult(
                        opened ? "ExceptionOpened"
                        : material ? "ExceptionUpdated" : "ExceptionUnchanged",
                        null, exception!.Id), true);
            }

            var resolution = await _resolver.ResolveAsync(
                facts.TenantId, facts.BranchId, planVersionId, completedAt, token);
            if (resolution is null)
            {
                var opened = exception is null;
                var material = UpsertException(ref exception, facts, isShadow,
                    subscriptionId, planVersionId, "NoRateConfigured", now, snapshot);
                if (opened && !isShadow)
                    await StageFirstOpenAlertAsync(facts.TenantId, exception!, subscriptionId, now, token);
                return new WorkResult<CommissionProcessingResult>(
                    new CommissionProcessingResult(
                        opened ? "ExceptionOpened"
                        : material ? "ExceptionUpdated" : "ExceptionUnchanged",
                        null, exception!.Id), true);
            }

            var created = CreateAccrual(facts, isShadow, subscriptionId, planVersionId,
                resolution.RatePercent, resolution.Source, resolution.RateId, now, snapshot);
            await StageRefundDriveMarkerAsync(
                created.TenantId, created.OrderId, now, token);
            if (exception is not null)
                CloseException(exception, "Resolved", "EffectiveRate",
                    created.Id, actorId: null, note: null, now);
            return new WorkResult<CommissionProcessingResult>(
                new CommissionProcessingResult("Accrued", created.Id, exception?.Id), true);
        }, ct);
    }

    internal enum FactsVerdict { Ok, FactsMissing, CurrencyMismatch }

    /// <summary>Reason precedence (§5.1): facts first, then
    /// currency, then rate — the same facts always produce the same
    /// reason. CurrencyMismatch is present, well-formed, not PKR;
    /// a malformed currency is a missing fact, not a mismatch.</summary>
    internal static FactsVerdict ClassifyFacts(CommissionOrderFacts facts)
    {
        if (facts.Total is null or < 0
            || string.IsNullOrWhiteSpace(facts.Currency)
            || facts.Currency.Trim().Length != 3
            || !facts.Currency.Trim().All(char.IsLetter)
            || facts.BranchId is null || facts.BranchId == Guid.Empty
            || string.IsNullOrWhiteSpace(facts.OrderNumber) || facts.OrderNumber.Trim().Length > 48
            || string.IsNullOrWhiteSpace(facts.Channel) || facts.Channel.Trim().Length > 16
            || string.IsNullOrWhiteSpace(facts.OrderType) || facts.OrderType.Trim().Length > 16)
            return FactsVerdict.FactsMissing;
        return string.Equals(facts.Currency.Trim(), "PKR", StringComparison.OrdinalIgnoreCase)
            ? FactsVerdict.Ok
            : FactsVerdict.CurrencyMismatch;
    }

    /// <summary>Opens or refreshes the exception snapshot. Returns
    /// whether anything material changed (reason or a snapshot
    /// field): AttemptCount counts material attempts only, so the
    /// sweep's rotating retry of an unresolvable exception never
    /// inflates it pass after pass. LastSeenAtUtc always moves —
    /// it is the honest last-retry stamp, not an attempt counter.
    /// Captured episode + shadow stamp never move after first
    /// attempt (also save-guard enforced).</summary>
    private bool UpsertException(ref CommissionException? existing,
        CommissionOrderFacts facts, bool isShadow, Guid? subscriptionId, Guid? planVersionId,
        string reason, DateTime now,
        CommissionTrialSnapshot.Snapshot? snapshot = null)
    {
        var opened = existing is null;
        if (existing is null)
        {
            existing = new CommissionException
            {
                Id = Guid.NewGuid(),
                TenantId = facts.TenantId,
                OrderId = facts.OrderId,
                CompletedAtUtc = facts.CompletedAtUtc!.Value,
                IsShadow = isShadow,
                SubscriptionId = subscriptionId,
                PlanVersionId = planVersionId,
                SubscriptionStatusAtCompletion = snapshot?.Status,
                IsTrialAtCompletion = snapshot?.IsTrial ?? false,
                Status = "Open",
                FirstSeenAtUtc = now,
                AttemptCount = 0,
            };
            _db.CommissionExceptions.Add(existing);
        }
        // Snapshot what is present, null what is missing.
        var branchId = facts.BranchId is { } b && b != Guid.Empty ? b : (Guid?)null;
        var orderNumber = SnapshotText(facts.OrderNumber, 48);
        var channel = SnapshotText(facts.Channel, 16);
        var orderType = SnapshotText(facts.OrderType, 16);
        var orderTotal = facts.Total is { } t && t >= 0 ? t : (decimal?)null;
        var currency = SnapshotText(facts.Currency?.Trim().ToUpperInvariant(), 3);
        var material = opened
            || existing.Reason != reason
            || existing.BranchId != branchId
            || existing.StoreId != facts.StoreId
            || existing.OrderNumber != orderNumber
            || existing.Channel != channel
            || existing.OrderType != orderType
            || existing.OrderTotal != orderTotal
            || existing.Currency != currency;
        existing.BranchId = branchId;
        existing.StoreId = facts.StoreId;
        existing.OrderNumber = orderNumber;
        existing.Channel = channel;
        existing.OrderType = orderType;
        existing.OrderTotal = orderTotal;
        existing.Currency = currency;
        existing.Reason = reason;
        existing.LastSeenAtUtc = now;
        if (material) existing.AttemptCount++;
        return material;
    }

    private static string? SnapshotText(string? value, int maxLength)
        => string.IsNullOrWhiteSpace(value) || value.Trim().Length > maxLength
            ? null : value.Trim();

    internal CommissionAccrual CreateAccrual(CommissionOrderFacts facts, bool isShadow,
        Guid? subscriptionId, Guid? planVersionId, decimal ratePercent, string rateSource,
        Guid? rateId, DateTime now,
        CommissionTrialSnapshot.Snapshot? snapshot = null)
    {
        var accrual = new CommissionAccrual
        {
            Id = Guid.NewGuid(),
            TenantId = facts.TenantId,
            StoreId = facts.StoreId,
            BranchId = facts.BranchId!.Value,
            OrderId = facts.OrderId,
            OrderNumber = facts.OrderNumber!.Trim(),
            Channel = facts.Channel!.Trim(),
            OrderType = facts.OrderType!.Trim(),
            SubscriptionId = subscriptionId,
            PlanVersionId = planVersionId,
            OrderTotal = facts.Total!.Value,
            Currency = "PKR",
            RatePercent = ratePercent,
            RateSource = rateSource,
            RateId = rateId,
            CommissionAmount = CommissionFor(facts.Total.Value, ratePercent),
            CompletedAtUtc = facts.CompletedAtUtc!.Value,
            AccruedAtUtc = now,
            IsShadow = isShadow,
            SubscriptionStatusAtCompletion = snapshot?.Status,
            IsTrialAtCompletion = snapshot?.IsTrial ?? false,
            CalcVersion = CommissionCalc.CurrentVersion,
        };
        _db.CommissionAccruals.Add(accrual);
        // BILL-06 durable re-drive: the caller stages the
        // pending refund-drive marker (StageRefundDriveMarkerAsync,
        // existence-checked — a drive may already have persisted
        // it before accruing first) in the SAME transaction, so
        // no crash/throw between accrual commit and drive
        // attempt can lose the reversal obligation.
        return accrual;
    }

    /// <summary>Stages the pending refund-drive marker if absent
    /// (heal paths where the accrual already stood). Caller is
    /// inside the per-order locked transaction, so the check
    /// and insert cannot race another order writer; the PK is
    /// the final arbiter and the locked retry re-reads.</summary>
    internal async Task StageRefundDriveMarkerAsync(
        Guid tenantId, Guid orderId, DateTime now, CancellationToken ct)
    {
        if (_db.ChangeTracker.Entries<CommissionRefundDrive>()
                .Any(x => x.Entity.OrderId == orderId
                    && x.State != EntityState.Deleted))
            return;
        var exists = await _db.CommissionRefundDrives.AsNoTracking()
            .AnyAsync(x => x.OrderId == orderId, ct);
        if (!exists)
            _db.CommissionRefundDrives.Add(new CommissionRefundDrive
            {
                OrderId = orderId,
                TenantId = tenantId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            });
    }

    internal static void CloseException(CommissionException exception, string status,
        string resolutionKind, Guid? accrualId, Guid? actorId, string? note, DateTime now)
    {
        exception.Status = status;
        exception.ResolutionKind = resolutionKind;
        exception.ResolvedAccrualId = accrualId;
        exception.ResolvedBy = actorId;
        exception.ResolvedAtUtc = now;
        exception.ResolutionNote = note;
        exception.LastSeenAtUtc = now;
    }

    /// <summary>First open exception for a Live tenant alerts the
    /// tenant in plain words (rendered by kind, BILL-10), deduped
    /// per exception row. Shadow exceptions alert nobody
    /// tenant-side. A concurrent first exception on another order
    /// can also alert — the per-order lock does not serialize
    /// across orders, and a duplicate plain-words alert is the
    /// honest failure mode over a tenant-wide lock on the accrual
    /// path.</summary>
    private async Task StageFirstOpenAlertAsync(Guid tenantId, CommissionException exception,
        Guid? subscriptionId, DateTime now, CancellationToken ct)
    {
        var otherOpen = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId && x.Status == "Open" && x.Id != exception.Id, ct);
        if (otherOpen) return;
        var planName = subscriptionId is { } id
            ? await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == id).Select(x => x.PlanNameSnapshot).FirstOrDefaultAsync(ct)
            : null;
        _db.TenantAlerts.Add(new TenantAlert
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Kind = SubscriptionAlertKind.CommissionExceptionWaiting,
            PlanName = string.IsNullOrWhiteSpace(planName) ? "Commission" : planName,
            InvoiceId = null,
            InvoiceNumber = null,
            AmountDue = 0m,
            Currency = "PKR",
            PeriodStartUtc = exception.CompletedAtUtc,
            PeriodEndUtc = exception.CompletedAtUtc,
            CreatedAtUtc = now,
            DedupeKey = $"commission-exception:{exception.Id:N}",
        });
    }

    internal async Task<CommissionAccrual?> LoadAccrualAsync(Guid orderId, CancellationToken ct)
        => await _db.CommissionAccruals.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.OrderId == orderId, ct);

    internal async Task<CommissionException?> LoadExceptionAsync(Guid orderId, CancellationToken ct)
        => await _db.CommissionExceptions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.OrderId == orderId, ct);

    internal async Task<CommissionRateResolution?> ResolveAsync(Guid tenantId, Guid? branchId,
        Guid? planVersionId, DateTime atUtc, CancellationToken ct)
        => await _resolver.ResolveAsync(tenantId, branchId, planVersionId, atUtc, ct);

    internal async Task<CommissionRateChain> ResolveChainAsync(Guid tenantId, Guid? branchId,
        Guid? planVersionId, DateTime atUtc, CancellationToken ct)
        => await _resolver.ResolveChainAsync(tenantId, branchId, planVersionId, atUtc, ct);

    /// <summary>Exactly one audit row per operator mutation, same
    /// transaction (Invariant 8). Tenant-scoped commission acts
    /// carry the tenant id; the operator reason rides in the audit
    /// text and never reaches a tenant projection.</summary>
    internal void StageAudit(Guid? tenantId, string operation, string entityType,
        string entityId, Guid? actorId, string facts, string reason, DateTime now)
    {
        // Audit Reason column is varchar(500) and the operator's
        // reason is the part that must survive verbatim (validators
        // cap it at 500): when facts + reason overflow, the FACTS
        // prefix truncates with an explicit marker, never the
        // reason tail. A reason that alone fills the column keeps
        // its first 500 chars and the facts drop entirely.
        var suffix = $". Reason: {reason}";
        string text;
        if (facts.Length + suffix.Length <= 500)
            text = facts + suffix;
        else if (suffix.Length < 500)
        {
            var keep = 500 - suffix.Length - 1; // room for the marker
            text = facts[..Math.Max(0, keep)] + "…" + suffix;
        }
        else
            text = reason.Length <= 500 ? reason : reason[..500];
        _db.AuditLogs.Add(new SubscriptionAuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Operation = operation,
            EntityType = entityType,
            EntityId = entityId,
            ActorId = actorId,
            Reason = text,
            OccurredAtUtc = now,
        });
    }

    internal static string Percent(decimal rate)
        => rate.ToString("0.####", CultureInfo.InvariantCulture) + "%";

    internal static string Money(decimal amount)
        => "Rs " + amount.ToString("0.00", CultureInfo.InvariantCulture);

    internal static string Fingerprint(Guid exceptionId, decimal? ratePercent, string reason)
    {
        var payload = string.Join("|", exceptionId.ToString("N"),
            ratePercent?.ToString("0.0000", CultureInfo.InvariantCulture) ?? "resolve",
            reason.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    internal static CommissionAccrualDto ToDto(CommissionAccrual x) => new(
        x.Id, x.TenantId, x.StoreId, x.BranchId, x.OrderId, x.OrderNumber, x.Channel,
        x.OrderType, x.SubscriptionId, x.PlanVersionId, x.OrderTotal, x.Currency,
        x.RatePercent, x.RateSource, x.RateId, x.CommissionAmount, x.CompletedAtUtc,
        x.AccruedAtUtc, x.IsShadow, x.StatementId, x.StatementedAtUtc,
        x.SubscriptionStatusAtCompletion, x.IsTrialAtCompletion, x.CalcVersion);

    internal static CommissionExceptionDto ToDto(CommissionException x) => new(
        x.Id, x.TenantId, x.BranchId, x.StoreId, x.OrderId, x.OrderNumber, x.Channel,
        x.OrderType, x.OrderTotal, x.Currency, x.CompletedAtUtc, x.IsShadow,
        x.SubscriptionId, x.PlanVersionId, x.Reason, x.Status, x.ResolutionKind,
        x.FirstSeenAtUtc, x.LastSeenAtUtc, x.AttemptCount, x.ResolvedAccrualId,
        x.ResolvedBy, x.ResolvedAtUtc, x.ResolutionNote);

    internal static CommissionAdjustmentDto ToDto(CommissionAdjustment x) => new(
        x.Id, x.TenantId, x.BranchId, x.AccrualId, x.OrderId, x.Kind,
        x.OrderPaymentId, x.RefundedAmount, x.CumulativeRefundedAfter,
        x.CumulativeReversedAfter, x.Amount, x.Currency, x.IsShadow,
        x.Reason, x.ActorId, x.CreatedAtUtc, x.StatementId,
        x.StatementedAtUtc);

    /// <summary>Manual-adjustment idempotency payload binding:
    /// same key + same fingerprint replays, same key + different
    /// fingerprint conflicts (never a second correction under one
    /// key). Reason is part of the payload — a replay must be the
    /// same act, words included.</summary>
    internal static string AdjustmentFingerprint(string kind, decimal amount,
        Guid? branchId, Guid? accrualId, string reason)
    {
        var payload = string.Join("|", kind,
            amount.ToString("0.00", CultureInfo.InvariantCulture),
            branchId?.ToString("N") ?? "-", accrualId?.ToString("N") ?? "-",
            reason.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    internal static CommissionEnablementDto ToDto(CommissionEnablement x) => new(
        x.Id, x.TenantId, x.Mode, x.FromUtc, x.ToUtc, x.Reason, x.CreatedBy,
        x.CreatedAtUtc, x.ClosedBy, x.ClosedAtUtc, x.FinalStatementState);
}
