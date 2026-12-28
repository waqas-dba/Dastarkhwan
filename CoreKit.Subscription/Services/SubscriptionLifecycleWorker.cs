using System.Diagnostics;
using CoreKit.Access.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Sweeps due subscriptions across ALL tenants. The optional
/// <paramref name="rls"/> is the RLS system scope (RLS plan §5),
/// registered unconditionally (null only in partial compositions), so each
/// pass declares system scope whether or not <c>Access:Rls:Enabled</c> is
/// set. Each pass runs
/// inside <c>EnterSystem()</c> so the cross-tenant sweep takes the policies'
/// system branch.
///
/// Uses adaptive backoff: a full batch loops immediately, a partial batch waits
/// one PollInterval, and an empty poll (or a failed dispatch) doubles the wait
/// up to MaxIdlePoll. This prevents log flooding during prolonged database
/// outages while keeping the sweep responsive when work is available.
/// </summary>
public sealed class SubscriptionLifecycleWorker(
    IServiceScopeFactory scopes, ILogger<SubscriptionLifecycleWorker> log, IRlsSystemScope? rls = null,
    SubscriptionLifecycleStatus? status = null, TimeProvider? time = null) : BackgroundService
{
    /// <summary>Upper bound for the idle backoff between empty polls.</summary>
    private static readonly TimeSpan MaxIdlePoll = TimeSpan.FromMinutes(5);

    /// <summary>Wait after a partial (non-empty, non-full) batch.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>BILL-11 reconciliation scan interval (§15 daily):
    /// the worker cadence is minutes, so the scan throttles
    /// inside the worker to once per 24h after a SUCCESS (the
    /// stamp is success-only); the first pass after process
    /// start is due immediately so the health snapshot
    /// populates without waiting a day. A failed scan retries
    /// after 1h, not 24h — a transient failure must not blind
    /// the health surface for a day, and hourly retry bounds
    /// the load a persistently failing scan can add. Snapshot
    /// staleness is therefore ~24h in steady state and grows
    /// only while scans keep failing (ScannedAtUtc shows it).
    /// Single-instance assumption: throttle state and snapshot
    /// are per-process; multiple instances each scan on this
    /// cadence independently.</summary>
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromHours(24);

    /// <summary>CT-05 (D-176): automatic statement generation
    /// cadence. Slices are 30-day; a 15-minute throttle bounds the
    /// candidate scan while keeping due statements prompt. First
    /// pass after start is due immediately.</summary>
    private static readonly TimeSpan StatementSweepInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ReconciliationRetryInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Idle backoff persists across iterations so an empty poll doubles the wait
        // each time, up to MaxIdlePoll. It resets whenever work is found.
        var idle = TimeSpan.FromSeconds(30);
        DateTime? nextReconciliationAtUtc = null; // null = due now
        DateTime? nextStatementSweepAtUtc = null; // CT-05: due now
        (int Count, double? OldestAgeHours)? lastWaitingLog = null;
        log.LogInformation("[WORKER] Service started | Name=SubscriptionLifecycleWorker");

        while (!stoppingToken.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            var processed = 0;

            try
            {
                using var _ = rls?.EnterSystem();
                await using var scope = scopes.CreateAsyncScope();
                // Lifecycle + sweep in their own try: a persistent
                // ProcessDueAsync failure must not starve the
                // reconciliation scan below (BILL-11 P2-3), and a
                // scan failure must not fail the lifecycle pass.
                var lifecycleOk = true;
                try
                {
                    var processor = scope.ServiceProvider.GetRequiredService<ISubscriptionLifecycleProcessor>();
                    processed = await processor.ProcessDueAsync(200, stoppingToken);
                    // BILL-04: commission reconciliation sweep in the
                    // same pass (no new worker). Optional in partial
                    // compositions; a sweep failure is logged and never
                    // fails the lifecycle pass — the cursor/lookback
                    // heal it next pass, and accrual eligibility is
                    // interval-structural so delay never reprices.
                    var commission = scope.ServiceProvider.GetService<ICommissionAccrualProcessor>();
                    if (commission is not null)
                    {
                        try
                        {
                            var sweep = await commission.SweepAsync(stoppingToken);
                            // Cadence counts only NEW work (BILL-04 fix
                            // cycle): already-processed lookback rows,
                            // unchanged exception retries, flag-deferred
                            // rows and poison errors must not loop the
                            // worker immediately or every minute. A
                            // backlogged progress scan that is still
                            // advancing loops at once to reach the
                            // newest rows; anything else idles into the
                            // normal backoff below.
                            processed += sweep.NewWork;
                            if (sweep.HasBacklog)
                                processed = Math.Max(processed, 200);
                            if (sweep.Accrued > 0 || sweep.Exceptions > 0 || sweep.Errors > 0
                                || sweep.RefundsRecorded > 0)
                                log.LogInformation(
                                    "[WORKER] Commission sweep | Scanned={Scanned} Accrued={Accrued} Exceptions={Exceptions} DeferredFlagOff={Deferred} Errors={Errors} RefundsRecorded={RefundsRecorded} RefundsWaiting={RefundsWaiting}",
                                    sweep.Scanned, sweep.Accrued, sweep.Exceptions,
                                    sweep.DeferredFlagOff, sweep.Errors,
                                    sweep.RefundsRecorded, sweep.RefundsWaiting);
                            // BILL-11 scope 3: waiting-refund visibility
                            // in the worker cycle log — durable drive
                            // count + oldest age, logged when the pair
                            // changes so a stuck wait is visible without
                            // a line every pass. Read-only; a failure
                            // here never fails the pass.
                            var scan = scope.ServiceProvider
                                .GetService<CommissionReconciliationScan>();
                            if (scan is not null)
                            {
                                try
                                {
                                    var waiting = await scan
                                        .WaitingRefundSummaryAsync(stoppingToken);
                                    var waitingKey = (waiting.Count,
                                        waiting.OldestAgeHours is { } age
                                            ? Math.Floor(age)
                                            : (double?)null);
                                    if (waiting.Count > 0
                                        && lastWaitingLog != waitingKey)
                                    {
                                        log.LogInformation(
                                            "[WORKER] Commission waiting refunds | WaitingRefunds={WaitingRefunds} OldestWaitingRefundAgeHours={OldestAgeHours}",
                                            waiting.Count, waiting.OldestAgeHours);
                                        lastWaitingLog = waitingKey;
                                    }
                                    else if (waiting.Count == 0)
                                    {
                                        lastWaitingLog = null;
                                    }
                                }
                                catch (OperationCanceledException)
                                    when (stoppingToken.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    log.LogError(ex,
                                        "[WORKER] Waiting-refund summary failed | ErrorType={ErrorType}; lifecycle pass stands.",
                                        ex.GetType().Name);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            log.LogError(ex,
                                "[WORKER] Commission sweep failed | ErrorType={ErrorType}; lifecycle pass stands, sweep retries next pass.",
                                ex.GetType().Name);
                        }
                    }
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lifecycleOk = false;
                    log.LogError(ex,
                        "[WORKER] Processing cycle failed | ErrorType={ErrorType} | DurationMs={DurationMs}",
                        ex.GetType().Name, stopwatch.ElapsedMilliseconds);
                    status?.RecordFailure(
                        (time ?? TimeProvider.System).GetUtcNow().UtcDateTime,
                        ex.GetType().Name);
                }
                // CT-05 (D-176): automatic statement generation —
                // due canonical slices, pending interval finals and
                // episode finals on expiry/cancellation, exactly-
                // once via the generator protocol; manual
                // generate-due retained. Own try + throttle: a
                // sweep failure never fails the lifecycle pass, and
                // flag-dark tenants generate nothing.
                var sweepNowUtc = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                if (nextStatementSweepAtUtc is null
                    || sweepNowUtc >= nextStatementSweepAtUtc)
                {
                    var statementSweep = scope.ServiceProvider
                        .GetService<CommissionStatementSweepService>();
                    if (statementSweep is not null)
                    {
                        try
                        {
                            var sweepResult = await statementSweep
                                .RunAsync(200, stoppingToken);
                            if (sweepResult.StatementsGenerated > 0
                                || sweepResult.Errors > 0)
                                log.LogInformation(
                                    "[WORKER] Commission statement sweep | Tenants={Tenants} Generated={Generated} EpisodeFinals={EpisodeFinals} Blocked={Blocked} Errors={Errors}",
                                    sweepResult.TenantsScanned,
                                    sweepResult.StatementsGenerated,
                                    sweepResult.EpisodeFinals,
                                    sweepResult.Blocked, sweepResult.Errors);
                            processed += sweepResult.StatementsGenerated;
                        }
                        catch (OperationCanceledException)
                            when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            log.LogError(ex,
                                "[WORKER] Commission statement sweep failed | ErrorType={ErrorType}; lifecycle pass stands, sweep retries on cadence.",
                                ex.GetType().Name);
                        }
                    }
                    nextStatementSweepAtUtc = sweepNowUtc + StatementSweepInterval;
                }
                // BILL-11 reconciliation scan (§15): daily throttle
                // inside the worker, in its own try independent of
                // the lifecycle outcome above — a persistent
                // lifecycle failure cannot starve it, and a scan
                // exception logs while the lifecycle loop
                // continues; the scan is read-only and creates no
                // tenant alerts (one summary line per run, counts
                // only). Success stamps the next run +24h; failure
                // retries after 1h.
                var nowUtc = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                if (nextReconciliationAtUtc is null
                    || nowUtc >= nextReconciliationAtUtc)
                {
                    var scan = scope.ServiceProvider
                        .GetService<CommissionReconciliationScan>();
                    if (scan is null)
                    {
                        nextReconciliationAtUtc =
                            nowUtc + ReconciliationRetryInterval;
                    }
                    else
                    {
                        try
                        {
                            var health = await scan.ScanAsync(stoppingToken);
                            log.LogInformation(
                                "[WORKER] Commission reconciliation | Issues={Issues} MissingOrders={MissingOrders} Deferred={Deferred} AgedDeferred={AgedDeferred} Truncated={Truncated} MissingUnknown={MissingUnknown} Coexistence={Coexistence} Footing={Footing} StatementsChecked={StatementsChecked} NegativeCreditTenants={NegativeCredit} RateOverlaps={RateOverlaps} OpenExceptions={OpenExceptions} OpenExceptionsOver24h={OpenOver24h} OldestExceptionAgeHours={OldestExceptionAge} OldestUnstatementedAgeHours={OldestUnstatementedAge} StaleGenerationTenants={StaleGeneration} SweepFailures={SweepFailures} CursorLagHours={CursorLag} WaitingRefunds={WaitingRefunds} OldestWaitingAgeHours={OldestWaitingAge} Poison={Poison} RateDecreases24h={RateDecreases} RateClears24h={RateClears} Waives24h={Waives} LargeManualAdjustments24h={LargeManual}",
                                health.ReconciliationIssues, health.MissingOrders,
                                health.MissingOrdersDeferred, health.AgedDeferredOrders,
                                health.MissingScanTruncated, health.MissingOrdersUnknown,
                                health.CoexistenceOrders, health.FootingIssues,
                                health.StatementsChecked, health.NegativeCreditTenants,
                                health.RateOverlapIssues, health.OpenExceptions,
                                health.OpenExceptionsOver24h,
                                health.OldestOpenExceptionAgeHours,
                                health.OldestUnstatementedAccrualAgeHours,
                                health.StatementGenerationStaleTenants,
                                health.SweepFailures, health.SweepCursorLagHours,
                                health.WaitingRefunds,
                                health.OldestWaitingRefundAgeHours, health.PoisonCount,
                                health.RateDecreases24h, health.RateClears24h,
                                health.Waives24h, health.LargeManualAdjustments24h);
                            nextReconciliationAtUtc =
                                nowUtc + ReconciliationInterval;
                        }
                        catch (OperationCanceledException)
                            when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            nextReconciliationAtUtc =
                                nowUtc + ReconciliationRetryInterval;
                            log.LogError(ex,
                                "[WORKER] Commission reconciliation scan failed | ErrorType={ErrorType}; lifecycle pass stands, scan retries after the retry interval.",
                                ex.GetType().Name);
                        }
                    }
                }
                stopwatch.Stop();

                if (lifecycleOk)
                {
                    if (processed > 0)
                        log.LogInformation(
                            "[WORKER] Processing cycle completed | Processed={Processed} | DurationMs={DurationMs}",
                            processed, stopwatch.ElapsedMilliseconds);
                    // D-127 (B-20): record the sweep for the operator surface —
                    // time, processed count, outcome only (see
                    // SubscriptionLifecycleStatus). Optional dependency: a
                    // composition without the status singleton runs unchanged.
                    status?.RecordSuccess((time ?? TimeProvider.System).GetUtcNow().UtcDateTime, processed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                stopwatch.Stop();
                log.LogError(ex, "[WORKER] Processing cycle failed | ErrorType={ErrorType} | DurationMs={DurationMs}",
                    ex.GetType().Name, stopwatch.ElapsedMilliseconds);
                status?.RecordFailure((time ?? TimeProvider.System).GetUtcNow().UtcDateTime, ex.GetType().Name);
            }

            // Full batch: loop immediately. Partial batch: wait one PollInterval.
            // Empty poll: double the idle backoff, up to MaxIdlePoll.
            idle = processed >= 200
                ? TimeSpan.Zero
                : processed > 0
                    ? PollInterval
                    : TimeSpan.FromTicks(Math.Min(idle.Ticks * 2, MaxIdlePoll.Ticks));

            try
            {
                await Task.Delay(idle, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        log.LogInformation("[WORKER] Service stopped | Name=SubscriptionLifecycleWorker");
    }
}