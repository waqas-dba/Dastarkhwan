using System.Data;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Refund-reversal core (BILL-05, BILL-02 §6): terminal
/// classification of every refund fact and the cumulative-target
/// reversal posting. Hook is latency, sweep is correctness,
/// UNIQUE(OrderPaymentId) is exactly-once — the accrual protocol
/// mirrored. Processing serializes on the same per-order advisory
/// lock as accrual/exception/waive/recover, so a refund racing
/// accrual creation, recovery or waive lands in exactly one
/// classification and prior-reversal sums are never torn.
///
/// Classification (§6.2): accrual stands → post reversal (shadow
/// follows the accrual); open exception → waiting, no row yet
/// (the accrual-creation/recovery/heal drive posts from the
/// cumulative total, waive closes it not-applicable); completed
/// outside every interval / never completed / waived / order
/// gone with no accrual → terminal no-op, never pending;
/// completed in-interval with no accrual or exception yet →
/// accrue first in the same pass, then reverse. Flag off defers
/// reversal creation exactly like accrual creation (§2.3: the
/// flag is a processing gate, eligibility is interval-structural)
/// and the sweep cursor holds before the deferred/waiting row so
/// release/recovery catch-up cannot fall out of the lookback.
///
/// No audit row for a system reversal — the adjustment row itself
/// is the financial record (accrual precedent); manual
/// adjustments are the audited operator act.
/// </summary>
internal sealed class CommissionRefundCore
{
    private readonly CommissionAccrualCore _core;

    public CommissionRefundCore(CommissionAccrualCore core) => _core = core;

    /// <summary>Process refund rows for one order: the named row
    /// when the hook identifies it, otherwise every row oldest
    /// first (completion-hook drive + heal). Empty when the
    /// refund port is unregistered — the sweep heals once
    /// composition supplies it, and the refund cursor never
    /// advances past rows nobody could read.</summary>
    internal async Task<IReadOnlyList<CommissionRefundResult>> ProcessForOrderAsync(
        Guid tenantId, Guid orderId, Guid? orderPaymentId, CancellationToken ct)
        => (await ProcessForOrderDetailedAsync(tenantId, orderId, orderPaymentId, ct))
            .Select(x => x.Result).ToList();

    /// <summary>ProcessForOrderAsync with the refund payment id
    /// beside each result, for sweep-pass bookkeeping: a reversal
    /// posted by an accrual-creation drive must not be counted
    /// again (or cursor-held) when the refund stream legs of the
    /// same pass re-present the row.</summary>
    internal async Task<IReadOnlyList<(Guid OrderPaymentId, CommissionRefundResult Result)>>
        ProcessForOrderDetailedAsync(
            Guid tenantId, Guid orderId, Guid? orderPaymentId, CancellationToken ct)
    {
        // BILL-06 durable re-drive: the marker is persisted
        // BEFORE the drive attempt (it is normally already
        // staged by accrual creation/heal in that transaction).
        // A transient throw anywhere below — facts read, locked
        // leg, commit — leaves the marker standing for the
        // sweep rotation / pre-statement drain, instead of the
        // reversal being lost outside stream reach. The marker
        // clears only when a FULL drive (every refund row for
        // the order, not just a hook-named row) decides every
        // row; waiting/deferred/unattributable keeps it.
        var markerVersion = await EnsureMarkerAsync(tenantId, orderId, ct);
        if (_core.RefundFactsPort is null)
            return Array.Empty<(Guid, CommissionRefundResult)>();
        var rows = await _core.RefundFactsPort.GetForOrderAsync(orderId, ct);
        // A hook-named row processes FIRST (BILL-05 attribution:
        // the first processed row carries the cumulative target),
        // then every remaining row oldest first — the full drive
        // still decides every row before the marker clears.
        if (orderPaymentId is { } namedFirst)
            rows = rows.OrderBy(x => x.OrderPaymentId == namedFirst ? 0 : 1)
                .ThenBy(x => x.RefundedAtUtc)
                .ThenBy(x => x.OrderPaymentId.ToString("N"),
                    StringComparer.Ordinal).ToList();
        var results = new List<(Guid OrderPaymentId, CommissionRefundResult Result)>();
        foreach (var row in rows)
            results.Add((row.OrderPaymentId,
                await ProcessFactAsync(row, tenantId, ct)));
        if (results.All(x => x.Result.Outcome is "ReversalRecorded"
                or "AlreadyRecorded" or "TerminalNoOp"))
            await ClearMarkerAsync(orderId, markerVersion, ct);
        else
            await TouchMarkerAsync(tenantId, orderId, ct);
        // A hook naming one row still drove every row (the
        // cumulative formula makes early recording exact), but
        // the caller-visible result stays the named row's.
        return orderPaymentId is { } named
            ? results.Where(x => x.OrderPaymentId == named).ToList()
            : results;
    }

    /// <summary>Ensures the durable marker and returns its version
    /// (UpdatedAtUtc + AttemptCount) as this drive found it, for the
    /// version-conditional clear: a concurrent drive/refund that
    /// touches the marker after this drive read its refund rows
    /// bumps the version, and this drive's clear then refuses to
    /// delete an obligation it never decided.</summary>
    private async Task<(DateTime UpdatedAtUtc, int AttemptCount)?>
        EnsureMarkerAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        var db = _core.Db;
        if (tenantId == Guid.Empty || orderId == Guid.Empty) return null;
        var existing = await db.CommissionRefundDrives.AsNoTracking()
            .FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (existing is not null)
            return (existing.UpdatedAtUtc, existing.AttemptCount);
        var now = _core.UtcNow;
        db.CommissionRefundDrives.Add(new Domain.CommissionRefundDrive
        {
            OrderId = orderId,
            TenantId = tenantId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (CommissionAccrualCore.IsRetryableRace(ex))
        {
            // Swallow only on winner-exists proof (BILL-11 O1):
            // a unique violation means a concurrent drive staged
            // the marker first, and the re-read returns its
            // version so the conditional clear compares against
            // the winner row. Busy/locked proves no winner — if
            // the re-read finds none, rethrow so the caller
            // retry/sweep re-presents the drive instead of this
            // drive proceeding marker-less and its clear
            // deleting an obligation nobody decided.
            db.ChangeTracker.Clear();
            var winner = await db.CommissionRefundDrives.AsNoTracking()
                .FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
            if (winner is null) throw;
            return (winner.UpdatedAtUtc, winner.AttemptCount);
        }
        db.ChangeTracker.Clear();
        return (now, 0);
    }

    private async Task ClearMarkerAsync(Guid orderId,
        (DateTime UpdatedAtUtc, int AttemptCount)? version, CancellationToken ct)
    {
        var db = _core.Db;
        // No version, no deletion (BILL-11 O1): a null version
        // means this drive never proved which marker state it
        // started from (unattributable tenant/order, or a race
        // with no winner — which now rethrows in Ensure), so an
        // unconditional delete could erase another drive's
        // undecided obligation. The marker stands for the next
        // full drive to decide and clear conditionally.
        if (version is not { } found) return;
        // Version-conditional: delete only the exact marker state
        // this drive started from. A version bump since (concurrent
        // undecided drive, new refund obligation) keeps the marker
        // for the next drive instead of losing the reversal.
        await db.CommissionRefundDrives
            .Where(x => x.OrderId == orderId
                && x.UpdatedAtUtc == found.UpdatedAtUtc
                && x.AttemptCount == found.AttemptCount)
            .ExecuteDeleteAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task TouchMarkerAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        var db = _core.Db;
        var marker = await db.CommissionRefundDrives
            .FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (marker is null)
        {
            // Upsert-on-undecided: a concurrent decided drive cleared
            // the marker, but THIS drive left rows undecided — the
            // obligation is re-staged, never dropped.
            if (tenantId == Guid.Empty) return;
            var now = _core.UtcNow;
            db.CommissionRefundDrives.Add(new Domain.CommissionRefundDrive
            {
                OrderId = orderId, TenantId = tenantId,
                CreatedAtUtc = now, UpdatedAtUtc = now, AttemptCount = 1,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (Exception ex) when (CommissionAccrualCore.IsRetryableRace(ex))
            {
                // Swallow only on winner-exists proof (BILL-11
                // O1): a unique violation means another drive
                // re-staged it first and the obligation stands.
                // Busy/locked with no winner row means THIS
                // undecided drive's marker never landed — rethrow
                // so the caller retry/sweep re-presents it
                // instead of the reversal waiting on a marker
                // that does not exist.
                db.ChangeTracker.Clear();
                var winnerStands = await db.CommissionRefundDrives
                    .AsNoTracking().AnyAsync(x => x.OrderId == orderId, ct);
                if (!winnerStands) throw;
            }
            db.ChangeTracker.Clear();
            return;
        }
        marker.AttemptCount++;
        marker.UpdatedAtUtc = _core.UtcNow;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    internal async Task<CommissionRefundResult> ProcessFactAsync(
        CommissionRefundFacts facts, Guid? expectedTenantId, CancellationToken ct)
    {
        if (facts.OrderPaymentId == Guid.Empty || facts.OrderId == Guid.Empty
            || facts.RefundedAmount < 0m || facts.CumulativeRefunded < 0m)
            return new CommissionRefundResult("FactsUnattributable", null, null);
        if (expectedTenantId is { } expected && expected != Guid.Empty
            && facts.TenantId is { } factTenant && factTenant != expected)
            return new CommissionRefundResult("FactsUnattributable", null, null);

        var db = _core.Db;
        var existing = await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.OrderPaymentId == facts.OrderPaymentId, ct);
        if (existing is not null)
            return new CommissionRefundResult("AlreadyRecorded", existing.Id, existing.Amount);

        // Accrue-first leg (§6.2 refund-before-accrual): completed
        // in-interval but neither accrual nor exception stands.
        // Runs outside the refund lock because accrual creation
        // takes the same per-order lock in its own transaction;
        // the locked leg below re-reads both tables, so a racing
        // hook/sweep/recover/waive is arbitrated there.
        var accrualStanding = await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.OrderId == facts.OrderId, ct);
        // BILL-06: a refund row processed directly by the stream
        // (not via a full drive) still leaves the durable marker
        // standing until a full drive decides every row — a
        // poison throw here advances the stream cursor, and the
        // marker rotation is what re-presents the order after
        // the lookback expires.
        if (accrualStanding && (facts.TenantId ?? expectedTenantId) is { } markerTenant)
            await EnsureMarkerAsync(markerTenant, facts.OrderId, ct);
        var exceptionStanding = await db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.OrderId == facts.OrderId, ct);
        if (!accrualStanding && !exceptionStanding)
        {
            if (facts.CompletedAtUtc is not { } completedAt)
                return new CommissionRefundResult("TerminalNoOp", null, null);
            var tenantId = facts.TenantId ?? expectedTenantId;
            if (tenantId is null || tenantId == Guid.Empty)
                return new CommissionRefundResult("TerminalNoOp", null, null);
            var interval = await _core.IntervalAtAsync(
                tenantId.Value, CommissionAccrualCore.NormalizeUtc(completedAt), ct);
            if (interval is null)
                return new CommissionRefundResult("TerminalNoOp", null, null);
            if (!await _core.FlagOnAsync(tenantId.Value, ct))
                return new CommissionRefundResult("FlagOffDeferred", null, null);
            if (_core.FactsPort is null)
                return new CommissionRefundResult("WaitingOnAccrual", null, null);
            var orderFacts = await _core.FactsPort.GetAsync(facts.OrderId, ct);
            if (orderFacts is null || orderFacts.TenantId != tenantId.Value)
                return new CommissionRefundResult("WaitingOnAccrual", null, null);
            var accrued = await _core.ProcessFactsAsync(
                orderFacts with { CompletedAtUtc = completedAt }, ct);
            if (accrued.Outcome == "FlagOffDeferred")
                return new CommissionRefundResult("FlagOffDeferred", null, null);
            if (accrued.Outcome == "OutsideInterval")
                return new CommissionRefundResult("TerminalNoOp", null, null);
            // Accrued / exception opened / waived race: the locked
            // leg classifies from the now-standing facts.
        }

        return await _core.ExecuteOrderLockedAsync(facts.OrderId, async token =>
        {
            var now = _core.UtcNow;
            var recorded = await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.OrderPaymentId == facts.OrderPaymentId, token);
            if (recorded is not null)
                return Done(new CommissionRefundResult(
                    "AlreadyRecorded", recorded.Id, recorded.Amount));

            var accrual = await _core.LoadAccrualAsync(facts.OrderId, token);
            var exception = await _core.LoadExceptionAsync(facts.OrderId, token);

            var standingTenant = accrual?.TenantId ?? exception?.TenantId;
            if (standingTenant is { } owner
                && ((facts.TenantId is { } factTenant && factTenant != owner)
                    || (expectedTenantId is { } expected && expected != Guid.Empty
                        && expected != owner)))
                return Done(new CommissionRefundResult("FactsUnattributable", null, null));

            if (accrual is not null)
            {
                // Reversal creation mirrors accrual creation under
                // the flag (§2.3): off defers with no row, release
                // catch-up posts from the then-current cumulative
                // total. BILL-06: the anomaly heal-close defers
                // with it — closing the exception while the
                // reversal defers would drop the order out of
                // the retry rotation with money still waiting.
                if (!await _core.FlagOnAsync(accrual.TenantId, token))
                    return Done(new CommissionRefundResult("FlagOffDeferred", null, null));
                if (exception is { Status: "Open" })
                {
                    CommissionAccrualCore.CloseException(exception, "Resolved",
                        "ResolvedByAccrual", accrual.Id, actorId: null, note: null, now);
                    await _core.StageRefundDriveMarkerAsync(
                        accrual.TenantId, accrual.OrderId, now, token);
                }

                var prior = await db.CommissionAdjustments.IgnoreQueryFilters()
                    .Where(x => x.AccrualId == accrual.Id
                        && x.Kind == CommissionAdjustmentKinds.RefundReversal)
                    .SumAsync(x => (decimal?)x.Amount, token) ?? 0m;
                var target = CommissionAccrualCore.ReversalTarget(
                    accrual.CommissionAmount, accrual.OrderTotal,
                    facts.CumulativeRefunded);
                // Never negative, never past the accrual: target is
                // capped at C and prior reversals already posted
                // against an earlier (smaller) cumulative total.
                var amount = Math.Max(0m, target - prior);
                var adjustment = new CommissionAdjustment
                {
                    Id = Guid.NewGuid(),
                    TenantId = accrual.TenantId,
                    BranchId = accrual.BranchId,
                    AccrualId = accrual.Id,
                    OrderId = accrual.OrderId,
                    Kind = CommissionAdjustmentKinds.RefundReversal,
                    OrderPaymentId = facts.OrderPaymentId,
                    RefundedAmount = facts.RefundedAmount,
                    CumulativeRefundedAfter = facts.CumulativeRefunded,
                    CumulativeReversedAfter = prior + amount,
                    Amount = amount,
                    Currency = accrual.Currency,
                    IsShadow = accrual.IsShadow,
                    Reason = null,
                    ActorId = null,
                    CreatedAtUtc = now,
                };
                db.CommissionAdjustments.Add(adjustment);
                return Done(new CommissionRefundResult(
                    "ReversalRecorded", adjustment.Id, amount));
            }

            if (exception is not null)
            {
                return Done(new CommissionRefundResult(
                    exception.Status switch
                    {
                        "Waived" => "TerminalNoOp",
                        // Open: waiting on recovery/waive. Resolved
                        // with no accrual is an anomaly that must
                        // stay visible as waiting, never silently
                        // terminal — the money may still be owed.
                        _ => "WaitingOnException",
                    }, null, null));
            }

            // Neither stands inside the lock: re-derive the
            // terminal legs from the refund fact itself (a race
            // may have waived-then-purged, or accrue-first could
            // not run). In-interval + flag-on here means accrual
            // creation is still owed — waiting, cursor holds.
            if (facts.CompletedAtUtc is not { } completedAt)
                return Done(new CommissionRefundResult("TerminalNoOp", null, null));
            var tenantId = facts.TenantId ?? expectedTenantId;
            if (tenantId is null || tenantId == Guid.Empty)
                return Done(new CommissionRefundResult("TerminalNoOp", null, null));
            var interval = await _core.IntervalAtAsync(
                tenantId.Value, CommissionAccrualCore.NormalizeUtc(completedAt), token);
            if (interval is null)
                return Done(new CommissionRefundResult("TerminalNoOp", null, null));
            if (!await _core.FlagOnAsync(tenantId.Value, token))
                return Done(new CommissionRefundResult("FlagOffDeferred", null, null));
            return Done(new CommissionRefundResult("WaitingOnAccrual", null, null));
        }, ct, IsolationLevel.ReadCommitted);
        // READ COMMITTED, not the accrual leg's REPEATABLE READ:
        // the prior-reversal sum must see a lock predecessor's
        // committed reversal for a different payment row, where no
        // unique conflict exists to force the RR retry. Under the
        // per-order lock the accrual/exception/prior reads are
        // stable against every other order-locked writer, and this
        // leg prices nothing (accrue-first ran its own RR
        // transaction above), so no snapshot coherence is lost.
    }

    private static CommissionAccrualCore.WorkResult<CommissionRefundResult> Done(
        CommissionRefundResult result) => new(result, Commit: true);
}
