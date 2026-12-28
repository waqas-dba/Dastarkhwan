using System.Data;
using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Platform commission administration (BILL-04, D-174): enablement
/// intervals (Shadow/Live), effective-rate preview, exception
/// queue/recovery/waive and accrual drill-down — endpoints #10,
/// #11, #12, #16–#18, #21 (+ accrual detail). Dedicated service,
/// never a SubscriptionService partial.
///
/// Authorization re-checked here (D-030): reads either platform
/// key, writes platform.commission.manage only, fail closed when
/// actor or checker is absent; SubscriptionSystemCall is NOT
/// honoured — commission authority is money authority. Tenant/
/// branch scope is proven through ICommissionScopeDirectory before
/// any read or write (unknown = 404 with no row/audit, unverifiable
/// = 503). Platform paths IgnoreQueryFilters only behind the
/// platform guard, always with explicit tenant predicates.
///
/// Enablement rules (BILL-02 §2.2): same-mode enable and
/// already-disabled disable are idempotent no-ops (changed=false,
/// no audit, preconditions not re-checked). Live preconditions in
/// order — flag on for the tenant, rate resolves, episode exists.
/// Shadow has no rate/flag precondition; the response warns.
/// Closing a Live interval records the pending-final intent
/// (pending | pending_flag | pending_exceptions | none); statement
/// issuance itself is BILL-06/07 and nothing here issues. Disable
/// always succeeds: flag kill, tenant Block and open exceptions
/// never block stopping charging.
/// </summary>
public sealed class CommissionBillingService : ICommissionBillingService
{
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage =
        "The current user does not have permission to perform this subscription operation.";

    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly ICommissionScopeDirectory? _scopeDirectory;
    private readonly CommissionAccrualCore _core;
    private readonly CommissionRefundCore _refunds;
    private readonly CommissionStatementEngine _statements;
    private readonly IValidator<EnableCommissionRequest> _enableValidator;
    private readonly IValidator<DisableCommissionRequest> _disableValidator;
    private readonly IValidator<RecoverCommissionExceptionRequest> _recoverValidator;
    private readonly IValidator<WaiveCommissionExceptionRequest> _waiveValidator;

    public CommissionBillingService(SubscriptionDbContext db, IHttpContextAccessor http,
        TimeProvider time, ISubscriptionPermissionChecker? permissions = null,
        ICommissionScopeDirectory? scopeDirectory = null,
        IFeatureFlagEvaluator? flags = null, ICommissionOrderFactsPort? facts = null,
        CommissionRateResolver? resolver = null,
        IValidator<EnableCommissionRequest>? enableValidator = null,
        IValidator<DisableCommissionRequest>? disableValidator = null,
        IValidator<RecoverCommissionExceptionRequest>? recoverValidator = null,
        IValidator<WaiveCommissionExceptionRequest>? waiveValidator = null,
        ICommissionRefundFactsPort? refundFacts = null)
    {
        _db = db;
        _http = http;
        _time = time;
        _permissions = permissions;
        _scopeDirectory = scopeDirectory;
        // The refund port (Integration composition; absent in
        // partial compositions) exists here for one leg only:
        // recovery creates/heals an accrual, and that accrual
        // owes its order a refund drive (BILL-05 fix cycle P1) —
        // a pre-completion refund scanned terminal and since
        // fallen out of the refund lookback is invisible to the
        // sweep's refund streams, so recovery itself must post
        // the reversal from the cumulative refunded total.
        _core = new CommissionAccrualCore(db, time, flags, facts, resolver, refundFacts);
        _refunds = new CommissionRefundCore(_core);
        // BILL-06: closing a Live interval attempts the final
        // statement after the close commits (separate
        // transaction, §2.2); blocked finals stay pending by
        // derivation. Positive finals record PendingIssuance —
        // invoice issuance is BILL-07.
        _statements = new CommissionStatementEngine(db, time, flags, facts, refundFacts);
        _enableValidator = enableValidator ?? new EnableCommissionRequestValidator();
        _disableValidator = disableValidator ?? new DisableCommissionRequestValidator();
        _recoverValidator = recoverValidator ?? new RecoverCommissionExceptionRequestValidator();
        _waiveValidator = waiveValidator ?? new WaiveCommissionExceptionRequestValidator();
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    // ------------------------------------------------------------------
    // Enable / disable (#11, #12)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<CommissionEnablementChangeDto>> EnableAsync(
        Guid tenantId, EnableCommissionRequest request, CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionEnablementChangeDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionEnablementChangeDto>("subscription.validation",
                "Commission enablement details are required.");
        if (await FirstValidationErrorAsync(_enableValidator, request, ct) is { } validation)
            return Fail<CommissionEnablementChangeDto>("subscription.validation", validation);
        if (await ValidateTenantAsync<CommissionEnablementChangeDto>(tenantId, ct) is { } invalid)
            return invalid;

        var enableResult = await ExecuteTenantLockedAsync(tenantId, async token =>
        {
            var now = UtcNow;
            var open = await LoadOpenIntervalTrackedAsync(tenantId, token);
            if (open is not null && open.Mode == request.Mode)
            {
                // Idempotent same-mode replay: no churn, no audit,
                // preconditions not re-checked.
                var warnings = request.Mode == CommissionEnablementModes.Shadow
                    ? await ShadowWarningsAsync(tenantId, now, token)
                    : Array.Empty<string>();
                return Done(new CommissionEnablementChangeDto(
                    CommissionAccrualCore.ToDto(open), false, "none", warnings));
            }

            if (request.Mode == CommissionEnablementModes.Live)
            {
                // Live preconditions, in spec order. Without the
                // flag leg a Live interval opened while dark would
                // silently accumulate catch-up charges for a period
                // when nothing was visibly billing.
                if (!await _core.FlagOnAsync(tenantId, token))
                    return FailWork<CommissionEnablementChangeDto>(
                        "subscription.commission_disabled",
                        "Commission billing is not turned on for this business yet, so it cannot go live. Turn the commission flag on for this business first.", 409);
                var episode = await _core.CoveringEpisodeAsync(tenantId, now, token)
                    ?? await _core.LatestEpisodeAsync(tenantId, token);
                var resolution = await _core.ResolveAsync(
                    tenantId, null, episode?.PlanVersionId, now, token);
                if (resolution is null)
                    return FailWork<CommissionEnablementChangeDto>(
                        "subscription.commission_rate_not_configured",
                        "No commission rate is set for this business, its plan, or the platform default, so it cannot go live. Set a rate first.", 409);
                if (episode is null)
                    return FailWork<CommissionEnablementChangeDto>(
                        "subscription.not_found",
                        "This business has no subscription yet, so commission cannot go live. Assign a plan first.", 409);
            }

            var finalStatement = "none";
            string? closedFacts = null;
            var effectiveFrom = now;
            if (open is not null)
            {
                (finalStatement, effectiveFrom) = await CloseIntervalAsync(
                    open, now, request.ForceFinal, token);
                closedFacts = $"closed {open.Mode} interval from {Instant(open.FromUtc)}, "
                    + $"final statement {finalStatement}";
            }
            var interval = new CommissionEnablement
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Mode = request.Mode,
                FromUtc = effectiveFrom,
                Reason = request.Reason.Trim(),
                CreatedBy = ActorId,
                CreatedAtUtc = now,
            };
            _db.CommissionEnablements.Add(interval);
            _core.StageAudit(tenantId, "commission.enabled", "commission-enablement",
                interval.Id.ToString("N"), ActorId,
                $"enabled {request.Mode} from {Instant(effectiveFrom)}"
                + (closedFacts is null ? "" : $"; {closedFacts}"),
                request.Reason.Trim(), now);
            var shadowWarnings = request.Mode == CommissionEnablementModes.Shadow
                ? await ShadowWarningsAsync(tenantId, now, token)
                : Array.Empty<string>();
            return Done(new CommissionEnablementChangeDto(
                CommissionAccrualCore.ToDto(interval), true, finalStatement, shadowWarnings));
        }, ct);
        return await AttemptFinalAfterCloseAsync(tenantId, request.Reason, enableResult, ct);
    }

    public async Task<SubscriptionResult<CommissionEnablementChangeDto>> DisableAsync(
        Guid tenantId, DisableCommissionRequest request, CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionEnablementChangeDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionEnablementChangeDto>("subscription.validation",
                "A reason is required for disabling commission.");
        if (await FirstValidationErrorAsync(_disableValidator, request, ct) is { } validation)
            return Fail<CommissionEnablementChangeDto>("subscription.validation", validation);
        if (await ValidateTenantAsync<CommissionEnablementChangeDto>(tenantId, ct) is { } invalid)
            return invalid;

        // Disable always succeeds once authorized and scoped: flag
        // kill switch, tenant Block and open exceptions never block
        // stopping charging; the final statement stays pending
        // instead (§2.2).
        var disableResult = await ExecuteTenantLockedAsync(tenantId, async token =>
        {
            var now = UtcNow;
            var open = await LoadOpenIntervalTrackedAsync(tenantId, token);
            if (open is null)
                return Done(new CommissionEnablementChangeDto(
                    null, false, "none", Array.Empty<string>()));
            var (finalStatement, closeAt) = await CloseIntervalAsync(
                open, now, request.ForceFinal, token);
            _core.StageAudit(tenantId, "commission.disabled", "commission-enablement",
                open.Id.ToString("N"), ActorId,
                $"disabled {open.Mode} interval from {Instant(open.FromUtc)} at {Instant(closeAt)}, "
                + $"final statement {finalStatement}",
                request.Reason.Trim(), now);
            return Done(new CommissionEnablementChangeDto(
                CommissionAccrualCore.ToDto(open), true, finalStatement, Array.Empty<string>()));
        }, ct);
        return await AttemptFinalAfterCloseAsync(tenantId, request.Reason, disableResult, ct);
    }

    /// <summary>BILL-06 final attempt after a Live interval
    /// close commits (§2.2): the close itself always succeeds;
    /// the final is attempted in its own transaction and a
    /// blocked/failed final stays pending by derivation
    /// (pending_flag | pending_exceptions | pending_episode),
    /// completed later by generate-due final (BILL-07 endpoint)
    /// once the
    /// blocker clears. Only a close that recorded a pending
    /// intent attempts generation; "none" (shadow close,
    /// same-mode no-op, nothing owed at close) still derives
    /// truthfully if a late row/exception made a final pending
    /// in the meantime — derivation, not the stored state,
    /// decides. The response enablement DTO's
    /// FinalStatementState is re-derived to match.</summary>
    private async Task<SubscriptionResult<CommissionEnablementChangeDto>>
        AttemptFinalAfterCloseAsync(Guid tenantId, string reason,
            SubscriptionResult<CommissionEnablementChangeDto> result,
            CancellationToken ct)
    {
        if (!result.IsSuccess || result.Value is not { Changed: true } change)
            return result;
        if (change.FinalStatement == "none"
            && await _statements.PendingFinalStateAsync(tenantId, ct) is null)
            return result;
        string finalStatement;
        try
        {
            // Force is NOT forwarded: the just-closed interval's
            // recorded FinalForceRequested governs its own final.
            // Forwarding it would force an earlier interval's
            // exception-blocked final the operator never forced.
            var generation = await _statements.GenerateFinalAsync(
                tenantId, ActorId, force: false, reason.Trim(), ct);
            finalStatement = generation.FinalStatement;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Disable/switch stands committed; the final stays
            // pending by derivation and attention surfaces it. The
            // response vocabulary is the spec set only
            // (issued|pending_flag|pending_exceptions|
            // pending_episode|none): derive
            // the blocker; a ready-but-failed final reports
            // pending_flag (issuance paused, completed by
            // generate-due once the failure clears) — preview and
            // attention keep showing the derived truth.
            finalStatement = await _statements.PendingFinalStateAsync(tenantId, ct) switch
            {
                "pending_exceptions" => "pending_exceptions",
                "pending_episode" => "pending_episode",
                null => "none",
                _ => "pending_flag",
            };
        }
        if (finalStatement == "pending")
            finalStatement = await _statements.PendingFinalStateAsync(tenantId, ct) switch
            {
                "pending_exceptions" => "pending_exceptions",
                "pending_episode" => "pending_episode",
                null => "none",
                _ => "pending_flag",
            };
        // Stored FinalStatementState vocabulary is unchanged
        // (Pending | PendingFlag | PendingExceptions — no
        // migration): pending_episode is a wire-only refinement
        // of the generic stored Pending.
        var derivedState = finalStatement switch
        {
            "pending_flag" => "PendingFlag",
            "pending_exceptions" => "PendingExceptions",
            "pending_episode" => "Pending",
            _ => null,
        };
        // The derived state belongs to the closed Live interval;
        // a successor interval DTO (Live→Shadow) never carries it.
        var enablement = change.Enablement is { Mode: CommissionEnablementModes.Live } dto
            ? dto with { FinalStatementState = derivedState }
            : change.Enablement;
        return SubscriptionResult<CommissionEnablementChangeDto>.Success(
            change with { Enablement = enablement, FinalStatement = finalStatement });
    }

    /// <summary>Closes an open interval at now and records the
    /// pending-final intent when a Live interval closes with
    /// unstatemented Live accruals completed inside it. Returns the
    /// response vocabulary; issuance is BILL-06/07.</summary>
    private async Task<(string FinalStatement, DateTime CloseAtUtc)> CloseIntervalAsync(
        CommissionEnablement open, DateTime now, bool forceFinal, CancellationToken ct)
    {
        // Same-instant enable→disable/switch: the interval must
        // still end after it starts, so the close instant is
        // 1µs (10 ticks) past FromUtc and a successor interval
        // opens there — half-open, no overlap, no zero-length
        // row. 10 ticks, not 1: PostgreSQL timestamptz resolves
        // to 1µs, so a 1-tick (100ns) close rounds back to
        // FromUtc on store and CK_..._Interval (To > From)
        // refuses the save.
        var closeAt = now > open.FromUtc ? now : open.FromUtc.AddTicks(10);
        open.ToUtc = closeAt;
        open.ClosedBy = ActorId;
        open.ClosedAtUtc = now;
        if (open.Mode != CommissionEnablementModes.Live)
            return ("none", closeAt);

        // BILL-06: the force flag persists on every Live close,
        // whether or not rows are unstatemented right now — a
        // late recovery/reversal after the close must still
        // honour the operator's forced-final decision, and
        // pending-final derivation reads the flag, never the
        // stored state alone.
        open.FinalForceRequested = forceFinal;
        // Unstatemented owner rows owe the final: accruals by
        // completion inside the interval, adjustments by owner
        // derivation (reversal accrual completion / manual
        // episode — not adjustment CreatedAt alone, so a
        // reversal created after the close still counts).
        var unstatemented = await CommissionStatementCore.ClaimableAccruals(
                _db, open.TenantId, open, closeAt).AnyAsync(ct)
            || await CommissionStatementCore.ClaimableAdjustments(
                _db, open.TenantId, open, DateTime.MaxValue).AnyAsync(ct);
        var openExceptionsExist = await CommissionStatementCore
            .OpenLiveExceptions(_db, open.TenantId, closeAt)
            .AnyAsync(x => x.CompletedAtUtc >= open.FromUtc, ct);
        if (!unstatemented && !openExceptionsExist)
            return ("none", closeAt);
        if (!await _core.FlagOnAsync(open.TenantId, ct))
        {
            open.FinalStatementState = "PendingFlag";
            return ("pending_flag", closeAt);
        }
        if (openExceptionsExist && !forceFinal)
        {
            open.FinalStatementState = "PendingExceptions";
            return ("pending_exceptions", closeAt);
        }
        open.FinalStatementState = "Pending";
        return ("pending", closeAt);
    }

    private async Task<IReadOnlyList<string>> ShadowWarningsAsync(
        Guid tenantId, DateTime now, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (!await _core.FlagOnAsync(tenantId, ct))
            warnings.Add("Commission billing is not turned on for this business yet, "
                + "so shadow commission will not be worked out until it is turned on. "
                + "Orders completing in the shadow period will be worked out then.");
        var episode = await _core.CoveringEpisodeAsync(tenantId, now, ct)
            ?? await _core.LatestEpisodeAsync(tenantId, ct);
        if (await _core.ResolveAsync(tenantId, null, episode?.PlanVersionId, now, ct) is null)
            warnings.Add("No commission rate resolves for this business yet, "
                + "so completed orders will raise missing-rate exceptions in shadow.");
        return warnings;
    }

    // ------------------------------------------------------------------
    // Effective-rate preview (#10)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<CommissionEffectiveRateDto>> GetEffectiveRateAsync(
        Guid tenantId, Guid? branchId, DateTime? atUtc, Guid? planVersionId,
        CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionEffectiveRateDto>(ct) is { } denied) return denied;
        if (await ValidateTenantAsync<CommissionEffectiveRateDto>(tenantId, ct) is { } invalid)
            return invalid;
        if (branchId is { } branch
            && await ValidateBranchAsync<CommissionEffectiveRateDto>(tenantId, branch, ct) is { } branchInvalid)
            return branchInvalid;

        var at = atUtc is { } raw ? CommissionAccrualCore.NormalizeUtc(raw) : UtcNow;
        Guid? effectivePlanVersionId;
        string planVersionSource;
        if (planVersionId is not null)
        {
            effectivePlanVersionId = planVersionId;
            planVersionSource = "Supplied";
        }
        else if (await _core.CoveringEpisodeAsync(tenantId, at, ct) is { } covering)
        {
            effectivePlanVersionId = covering.PlanVersionId;
            planVersionSource = "CoveringEpisode";
        }
        else if (await _core.LatestEpisodeAsync(tenantId, ct) is { } latest)
        {
            effectivePlanVersionId = latest.PlanVersionId;
            planVersionSource = "CurrentPinned";
        }
        else
        {
            effectivePlanVersionId = null;
            planVersionSource = "None";
        }

        var chain = await _core.ResolveChainAsync(
            tenantId, branchId, effectivePlanVersionId, at, ct);
        var open = await _core.OpenIntervalAsync(tenantId, ct);
        var openExceptions = await _db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.Status == "Open", ct);
        var resolved = chain.Resolution;
        return SubscriptionResult<CommissionEffectiveRateDto>.Success(
            new CommissionEffectiveRateDto(tenantId, branchId, at, chain.Legs,
                resolved?.RatePercent, resolved?.Source, 1000m,
                resolved is null
                    ? null
                    : CommissionAccrualCore.CommissionFor(1000m, resolved.RatePercent),
                open?.Mode ?? CommissionEnablementModes.None,
                openExceptions, effectivePlanVersionId, planVersionSource));
    }

    // ------------------------------------------------------------------
    // Exceptions (#16-#18)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<SubscriptionPage<CommissionExceptionDto>>> ListExceptionsAsync(
        Guid? tenantId, string? status, int page, int pageSize, CancellationToken ct = default)
    {
        if (await GuardReadAsync<SubscriptionPage<CommissionExceptionDto>>(ct) is { } denied)
            return denied;
        if (tenantId is { } tenant
            && await ValidateTenantAsync<SubscriptionPage<CommissionExceptionDto>>(tenant, ct) is { } invalid)
            return invalid;
        var effectiveStatus = string.IsNullOrWhiteSpace(status) ? "Open" : status.Trim();
        if (effectiveStatus is not ("Open" or "Resolved" or "Waived"))
            return Fail<SubscriptionPage<CommissionExceptionDto>>("subscription.validation",
                "Exception status must be Open, Resolved or Waived.");
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == effectiveStatus
                && (tenantId == null || x.TenantId == tenantId));
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(x => x.FirstSeenAtUtc).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return SubscriptionResult<SubscriptionPage<CommissionExceptionDto>>.Success(
            new SubscriptionPage<CommissionExceptionDto>(
                rows.Select(CommissionAccrualCore.ToDto).ToList(), page, pageSize, total));
    }

    public async Task<SubscriptionResult<CommissionAccrualDto>> RecoverExceptionAsync(
        Guid exceptionId, RecoverCommissionExceptionRequest request, CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionAccrualDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionAccrualDto>("subscription.validation",
                "Commission exception recovery details are required.");
        if (await FirstValidationErrorAsync(_recoverValidator, request, ct) is { } validation)
            return Fail<CommissionAccrualDto>("subscription.validation", validation);
        var known = await _db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == exceptionId, ct);
        if (known is null)
            return Fail<CommissionAccrualDto>("subscription.commission_exception_not_found",
                "That commission exception was not found.", 404);
        if (_core.FactsPort is null)
            return Fail<CommissionAccrualDto>("subscription.commission_order_facts_unavailable",
                "Order details are unavailable right now, so the exception was not recovered. Try again shortly.", 503);

        var fingerprint = CommissionAccrualCore.Fingerprint(
            exceptionId, request.RatePercent, request.Reason);
        var recovered = await _core.ExecuteOrderLockedAsync(known.OrderId, async token =>
        {
            var now = UtcNow;
            var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == exceptionId, token);
            if (exception is null)
                return FailWork<CommissionAccrualDto>(
                    "subscription.commission_exception_not_found",
                    "That commission exception was not found.", 404);

            if (exception.Status == "Waived")
                return FailWork<CommissionAccrualDto>(
                    "subscription.commission_exception_closed",
                    "This commission exception was waived and cannot be recovered.", 409);
            if (exception.Status == "Resolved")
            {
                if (exception.ResolutionIdempotencyKey == request.IdempotencyKey.Trim()
                    && exception.ResolutionFingerprint is not null
                    && exception.ResolutionFingerprint != fingerprint)
                    return FailWork<CommissionAccrualDto>(
                        "subscription.idempotency_conflict",
                        "This idempotency key was already used with different recovery details.", 409);
                var existing = await _core.LoadAccrualAsync(exception.OrderId, token);
                return existing is null
                    ? FailWork<CommissionAccrualDto>(
                        "subscription.commission_exception_closed",
                        "This commission exception is already closed.", 409)
                    : Done(CommissionAccrualCore.ToDto(existing));
            }

            // Open, but an accrual already stands beside it (the
            // §5.4 anomaly a racing sweep/hook can leave): the
            // accrual is the financial fact, so heal the exception
            // to ResolvedByAccrual and return the existing accrual
            // instead of colliding with UNIQUE(OrderId) as a 500.
            // BILL-06 (BILL-05 P1 residual): the heal-close is
            // flag-gated exactly like accrual creation — closing
            // while flag-off would drop the order from the retry
            // rotation while its refund drive defers, losing the
            // waiting reversal outside stream reach. Refuse 409
            // and leave the exception Open for retry/release.
            var standingAccrual = await _core.LoadAccrualAsync(exception.OrderId, token);
            if (standingAccrual is not null)
            {
                if (!await _core.FlagOnAsync(exception.TenantId, token))
                    return FailWork<CommissionAccrualDto>(
                        "subscription.commission_disabled",
                        "Commission billing is not turned on for this business right now, so the exception was not recovered. Turn the commission flag on for this business first, or waive the exception.", 409);
                CommissionAccrualCore.CloseException(exception, "Resolved",
                    "ResolvedByAccrual", standingAccrual.Id, ActorId,
                    request.Reason.Trim(), now);
                await _core.StageRefundDriveMarkerAsync(
                    exception.TenantId, exception.OrderId, now, token);
                _core.StageAudit(exception.TenantId, "commission.exception_auto_closed",
                    "commission-exception", exception.Id.ToString("N"), ActorId,
                    $"recovery found accrual already standing for order "
                    + $"{standingAccrual.OrderNumber} at "
                    + $"{CommissionAccrualCore.Percent(standingAccrual.RatePercent)} "
                    + $"({standingAccrual.RateSource}) = "
                    + $"{CommissionAccrualCore.Money(standingAccrual.CommissionAmount)}; "
                    + "exception closed as resolved by that accrual, no second charge"
                    + (exception.IsShadow ? ", shadow" : ""),
                    request.Reason.Trim(), now);
                return Done(CommissionAccrualCore.ToDto(standingAccrual));
            }

            // Recovery creates an accrual, so it requires the flag
            // on for the tenant AT PROCESSING (inside the lock),
            // exactly like hook/sweep accrual creation: flag off
            // refuses 409 and leaves the exception open and
            // untouched (no attempt counted). Enablement being
            // disabled does NOT block recovery — the interval
            // already decided eligibility at completion; only the
            // processing gate matters. Waive stays flag-exempt.
            if (!await _core.FlagOnAsync(exception.TenantId, token))
                return FailWork<CommissionAccrualDto>(
                    "subscription.commission_disabled",
                    "Commission billing is not turned on for this business right now, so the exception was not recovered. Turn the commission flag on for this business first, or waive the exception.", 409);

            // Open. CurrencyMismatch is waive-only, always (§5.1):
            // no override, re-resolution or later rate can price a
            // non-PKR accrual.
            if (exception.Reason == "CurrencyMismatch")
                return FailWork<CommissionAccrualDto>(
                    "subscription.commission_currency_mismatch",
                    "This order was not in rupees, so commission cannot be charged on it. Waive the exception instead.", 409);

            // Recovery re-reads authoritative facts; snapshot facts
            // are operator context, never priced.
            var facts = await _core.FactsPort!.GetAsync(exception.OrderId, token);
            if (facts is not null && facts.TenantId != exception.TenantId)
                facts = null;
            if (facts is not null)
                facts = facts with { CompletedAtUtc = exception.CompletedAtUtc };
            var verdict = facts is null
                ? CommissionAccrualCore.FactsVerdict.FactsMissing
                : CommissionAccrualCore.ClassifyFacts(facts);
            if (verdict == CommissionAccrualCore.FactsVerdict.CurrencyMismatch)
            {
                // Facts now complete but non-PKR: reclassify, then
                // the waive-only rule applies from here on.
                exception.Reason = "CurrencyMismatch";
                exception.Currency = facts!.Currency!.Trim().ToUpperInvariant();
                exception.LastSeenAtUtc = now;
                exception.AttemptCount++;
                return new CommissionAccrualCore.WorkResult<SubscriptionResult<CommissionAccrualDto>>(
                    SubscriptionResult<CommissionAccrualDto>.Fail(
                        "subscription.commission_currency_mismatch",
                        "This order was not in rupees, so commission cannot be charged on it. Waive the exception instead.", 409),
                    Commit: true);
            }
            if (verdict == CommissionAccrualCore.FactsVerdict.FactsMissing)
            {
                exception.LastSeenAtUtc = now;
                exception.AttemptCount++;
                return new CommissionAccrualCore.WorkResult<SubscriptionResult<CommissionAccrualDto>>(
                    SubscriptionResult<CommissionAccrualDto>.Fail(
                        "subscription.commission_order_facts_missing",
                        "This order's details are still incomplete, so commission cannot be worked out yet. An override rate cannot price an unknown order total.", 409),
                    Commit: true);
            }

            decimal ratePercent;
            string rateSource;
            Guid? rateId;
            string resolutionKind;
            if (request.RatePercent is { } overrideRate)
            {
                // The explicit retroactive act, attributable per
                // exception (D2).
                ratePercent = overrideRate;
                rateSource = "RecoveryOverride";
                rateId = null;
                resolutionKind = "RecoveryOverride";
            }
            else
            {
                var resolution = await _core.ResolveAsync(exception.TenantId,
                    facts!.BranchId, exception.PlanVersionId, exception.CompletedAtUtc, token);
                if (resolution is null)
                {
                    exception.LastSeenAtUtc = now;
                    exception.AttemptCount++;
                    return new CommissionAccrualCore.WorkResult<SubscriptionResult<CommissionAccrualDto>>(
                        SubscriptionResult<CommissionAccrualDto>.Fail(
                            "subscription.commission_rate_still_missing",
                            "No commission rate applied when this order completed, so it still cannot be charged. Supply an override rate for this order, or waive it.", 409),
                        Commit: true);
                }
                ratePercent = resolution.RatePercent;
                rateSource = resolution.Source;
                rateId = resolution.RateId;
                resolutionKind = "EffectiveRate";
            }

            var accrual = _core.CreateAccrual(facts!, exception.IsShadow,
                exception.SubscriptionId, exception.PlanVersionId,
                ratePercent, rateSource, rateId, now,
                new CommissionTrialSnapshot.Snapshot(
                    exception.SubscriptionStatusAtCompletion,
                    exception.IsTrialAtCompletion));
            await _core.StageRefundDriveMarkerAsync(
                accrual.TenantId, accrual.OrderId, now, token);
            CommissionAccrualCore.CloseException(exception, "Resolved", resolutionKind,
                accrual.Id, ActorId, request.Reason.Trim(), now);
            exception.ResolutionIdempotencyKey = request.IdempotencyKey.Trim();
            exception.ResolutionFingerprint = fingerprint;
            _core.StageAudit(exception.TenantId, "commission.exception_recovered",
                "commission-exception", exception.Id.ToString("N"), ActorId,
                $"recovered order {facts!.OrderNumber} at {CommissionAccrualCore.Percent(ratePercent)} "
                + $"({rateSource}) = {CommissionAccrualCore.Money(accrual.CommissionAmount)}"
                + (exception.IsShadow ? ", shadow" : ""),
                request.Reason.Trim(), now);
            return Done(CommissionAccrualCore.ToDto(accrual));
        }, ct);

        // BILL-05 fix cycle P1: every successful recovery shape —
        // accrual created, anomaly healed to ResolvedByAccrual,
        // idempotent replay of a resolved exception — leaves an
        // accrual standing, so it owes the order its refund
        // drive after commit (the refund leg takes the same
        // per-order lock in its own transaction). A refund
        // scanned terminal before completion and since fallen
        // out of the 7-day refund lookback would otherwise never
        // reverse: no refund stream re-presents it, and the
        // exception no longer waits to hold a cursor. Driving
        // on replay too makes a failed drive retryable by the
        // operator's own replay; exactly-once is
        // UNIQUE(OrderPaymentId). A drive failure propagates —
        // the recovery stands committed, the failure is visible
        // instead of a silent lost reversal, and replay heals.
        // No refund port composed: drive is empty and the sweep
        // refund streams remain the only (lookback-bounded)
        // path, exactly as before this leg existed.
        if (recovered is { IsSuccess: true, Value: { } accrualDto })
            await _refunds.ProcessForOrderAsync(
                accrualDto.TenantId, accrualDto.OrderId, null, ct);
        return recovered;
    }

    public async Task<SubscriptionResult<CommissionExceptionDto>> WaiveExceptionAsync(
        Guid exceptionId, WaiveCommissionExceptionRequest request, CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionExceptionDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionExceptionDto>("subscription.validation",
                "A reason is required for waiving a commission exception.");
        if (await FirstValidationErrorAsync(_waiveValidator, request, ct) is { } validation)
            return Fail<CommissionExceptionDto>("subscription.validation", validation);
        var known = await _db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == exceptionId, ct);
        if (known is null)
            return Fail<CommissionExceptionDto>("subscription.commission_exception_not_found",
                "That commission exception was not found.", 404);

        var waived = await _core.ExecuteOrderLockedAsync(known.OrderId, async token =>
        {
            var now = UtcNow;
            var exception = await _db.CommissionExceptions.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == exceptionId, token);
            if (exception is null)
                return FailWork<CommissionExceptionDto>(
                    "subscription.commission_exception_not_found",
                    "That commission exception was not found.", 404);
            if (exception.Status != "Open")
                return FailWork<CommissionExceptionDto>(
                    "subscription.commission_exception_closed",
                    "This commission exception is already closed.", 409);
            // An accrual racing the waive wins as the financial
            // fact (§5.4): close as resolved-by-accrual instead of
            // recording a waiver the accrual contradicts.
            var accrual = await _core.LoadAccrualAsync(exception.OrderId, token);
            if (accrual is not null)
            {
                CommissionAccrualCore.CloseException(exception, "Resolved",
                    "ResolvedByAccrual", accrual.Id, ActorId, request.Reason.Trim(), now);
                await _core.StageRefundDriveMarkerAsync(
                    exception.TenantId, exception.OrderId, now, token);
                // The operator asked to waive but the accrual
                // stands: exactly one audit row records that the
                // waiver did NOT take effect and why (Invariant 8).
                _core.StageAudit(exception.TenantId, "commission.exception_auto_closed",
                    "commission-exception", exception.Id.ToString("N"), ActorId,
                    $"waive found accrual already standing for order "
                    + $"{accrual.OrderNumber} at "
                    + $"{CommissionAccrualCore.Percent(accrual.RatePercent)} "
                    + $"({accrual.RateSource}) = "
                    + $"{CommissionAccrualCore.Money(accrual.CommissionAmount)}; "
                    + "exception closed as resolved by that accrual, not waived"
                    + (exception.IsShadow ? ", shadow" : ""),
                    request.Reason.Trim(), now);
                return Done(CommissionAccrualCore.ToDto(exception));
            }
            CommissionAccrualCore.CloseException(exception, "Waived", "Waived",
                null, ActorId, request.Reason.Trim(), now);
            _core.StageAudit(exception.TenantId, "commission.exception_waived",
                "commission-exception", exception.Id.ToString("N"), ActorId,
                $"waived order {exception.OrderNumber ?? exception.OrderId.ToString("N")} "
                + $"({exception.Reason})" + (exception.IsShadow ? ", shadow" : "")
                + "; any waiting refund adjustment for this order closes not-applicable",
                request.Reason.Trim(), now);
            return Done(CommissionAccrualCore.ToDto(exception));
        }, ct, IsolationLevel.ReadCommitted);
        // READ COMMITTED, not the accrual leg's REPEATABLE READ
        // (BILL-05 fix cycle P2, refund-leg precedent): an RR
        // snapshot is taken at the advisory-lock statement,
        // before blocking, so a waive waiting behind an
        // accrual-creation transaction would read its stale
        // snapshot afterwards — exception still Open, accrual
        // invisible — and commit Waived beside the standing
        // accrual with an audit claiming a waiver the money
        // contradicts. No row-version conflict forces the RR
        // retry when the creator left the exception row
        // untouched (the accrual+open-exception anomaly shape).
        // Under READ COMMITTED the post-lock reads see the
        // predecessor's committed accrual and the heal branch
        // above closes ResolvedByAccrual truthfully. Waive
        // prices nothing, so no snapshot coherence is lost;
        // under the per-order lock its reads are stable against
        // every other order-locked writer.
        // BILL-06 (BILL-05 P1 residual): a waive-heal leaves an
        // accrual standing, so it owes the order its post-commit
        // refund drive exactly like recovery — a waiting refund
        // row behind the cursor/lookback would otherwise never
        // reverse. The marker staged in the heal transaction
        // makes a drive throw/deferral durable for the sweep
        // rotation; the failure still propagates visibly.
        if (waived is { IsSuccess: true, Value: { } waivedDto }
            && waivedDto.ResolutionKind == "ResolvedByAccrual")
            await _refunds.ProcessForOrderAsync(
                waivedDto.TenantId, waivedDto.OrderId, null, ct);
        return waived;
    }

    // ------------------------------------------------------------------
    // Accrual drill-down (#21 + detail)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<SubscriptionPage<CommissionAccrualDto>>> ListAccrualsAsync(
        Guid tenantId, Guid? statementId, Guid? branchId, bool? shadow,
        int page, int pageSize, CancellationToken ct = default)
    {
        if (await GuardReadAsync<SubscriptionPage<CommissionAccrualDto>>(ct) is { } denied)
            return denied;
        if (await ValidateTenantAsync<SubscriptionPage<CommissionAccrualDto>>(tenantId, ct) is { } invalid)
            return invalid;
        if (branchId is { } branch
            && await ValidateBranchAsync<SubscriptionPage<CommissionAccrualDto>>(tenantId, branch, ct) is { } branchInvalid)
            return branchInvalid;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && (statementId == null || x.StatementId == statementId)
                && (branchId == null || x.BranchId == branchId)
                && (shadow == null || x.IsShadow == shadow));
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.CompletedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return SubscriptionResult<SubscriptionPage<CommissionAccrualDto>>.Success(
            new SubscriptionPage<CommissionAccrualDto>(
                rows.Select(CommissionAccrualCore.ToDto).ToList(), page, pageSize, total));
    }

    public async Task<SubscriptionResult<CommissionAccrualDto>> GetAccrualAsync(
        Guid tenantId, Guid accrualId, CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionAccrualDto>(ct) is { } denied) return denied;
        if (await ValidateTenantAsync<CommissionAccrualDto>(tenantId, ct) is { } invalid)
            return invalid;
        var row = await _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == accrualId, ct);
        return row is null
            ? Fail<CommissionAccrualDto>("subscription.commission_accrual_not_found",
                "That commission accrual was not found for this business.", 404)
            : SubscriptionResult<CommissionAccrualDto>.Success(CommissionAccrualCore.ToDto(row));
    }

    // ------------------------------------------------------------------
    // Guards, scope, locking
    // ------------------------------------------------------------------

    private async Task<CommissionEnablement?> LoadOpenIntervalTrackedAsync(
        Guid tenantId, CancellationToken ct)
        => await _db.CommissionEnablements.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ToUtc == null, ct);

    /// <summary>Per-tenant enablement lock: interval transitions
    /// serialize so intervals never overlap and the open-interval
    /// partial unique is never the arbiter of a routine race. One
    /// retry on a unique/serialization race, re-reading inside.</summary>
    private async Task<SubscriptionResult<T>> ExecuteTenantLockedAsync<T>(Guid tenantId,
        Func<CancellationToken, Task<CommissionAccrualCore.WorkResult<SubscriptionResult<T>>>> work,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var strategy = _db.Database.CreateExecutionStrategy();
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await _db.Database.BeginTransactionAsync(ct);
                    try
                    {
                        if (_db.Database.ProviderName == CommissionAccrualCore.NpgsqlProviderName)
                        {
                            var key = $"subscription:commission-enablement:{tenantId:N}";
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
            catch (Exception ex) when (attempt == 0 && CommissionAccrualCore.IsRetryableRace(ex))
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    private static CommissionAccrualCore.WorkResult<SubscriptionResult<T>> Done<T>(T value)
        => new(SubscriptionResult<T>.Success(value), Commit: true);

    private static CommissionAccrualCore.WorkResult<SubscriptionResult<T>> FailWork<T>(
        string code, string message, int status)
        => new(SubscriptionResult<T>.Fail(code, message, status), Commit: false);

    private async Task<SubscriptionResult<T>?> GuardReadAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        if (await _permissions.HasPlatformPermissionAsync(SubscriptionPermissionNames.PlatformManage, ct)
            || await _permissions.HasPlatformPermissionAsync(SubscriptionPermissionNames.PlatformCommissionManage, ct))
            return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    private async Task<SubscriptionResult<T>?> GuardWriteAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>The authoritative scope guard (§3.2), same shape as
    /// CommissionRateService: unknown tenant 404 before any
    /// read/write, absent/failing port 503 fail-closed.</summary>
    private async Task<SubscriptionResult<T>?> ValidateTenantAsync<T>(Guid tenantId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now, so commission was not changed. Try again shortly.", 503);
        try
        {
            return await _scopeDirectory.TenantExistsAsync(tenantId, ct)
                ? null
                : Fail<T>("subscription.tenant_not_found", "That business was not found.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now, so commission was not changed. Try again shortly.", 503);
        }
    }

    private async Task<SubscriptionResult<T>?> ValidateBranchAsync<T>(
        Guid tenantId, Guid branchId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.", 503);
        try
        {
            return await _scopeDirectory.BranchBelongsToTenantAsync(tenantId, branchId, ct)
                ? null
                : Fail<T>("subscription.branch_not_found",
                    "That branch was not found for this business.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.", 503);
        }
    }

    private static async Task<string?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        return validation.IsValid ? null : validation.Errors[0].ErrorMessage;
    }

    private static string Instant(DateTime utc)
        => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",
            System.Globalization.CultureInfo.InvariantCulture);

    private static SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);
}
