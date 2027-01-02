using System.Security.Claims;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Tenant commission reads (BILL-08, BILL-02 §9.2): summary,
/// effective rate, statements list/detail and per-order accrual
/// proof for the resolved tenant only. Dedicated Commission*
/// service, never a SubscriptionService partial.
///
/// Authorization: subscription.view re-checked here (D-030),
/// fail closed when actor, checker or resolved tenant is
/// absent; SubscriptionSystemCall is not honoured. No method
/// takes a tenant id. Every query runs under the EF tenant
/// filter with an explicit own-tenant predicate — tenant-context
/// reads never bypass the filter (§3.2, T73), which is why the
/// rate resolution and credit balances are re-derived here on
/// filtered sets instead of reusing the platform helpers that
/// bypass filters behind platform guards. Shadow rows are
/// excluded from every figure and list; rate reasons, internal
/// adjustment reasons, actor ids and other levels' rate values
/// never enter a DTO.
/// </summary>
public sealed class CommissionTenantService : ICommissionTenantService
{
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage =
        "The current user does not have permission to perform this subscription operation.";

    private readonly SubscriptionDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly ICommissionScopeDirectory? _scopeDirectory;
    private readonly IFeatureFlagEvaluator? _flags;

    public CommissionTenantService(SubscriptionDbContext db,
        ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        ISubscriptionPermissionChecker? permissions = null,
        ICommissionScopeDirectory? scopeDirectory = null,
        IFeatureFlagEvaluator? flags = null)
    {
        _db = db;
        _tenant = tenant;
        _http = http;
        _time = time;
        _permissions = permissions;
        _scopeDirectory = scopeDirectory;
        _flags = flags;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User
                    .FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    private async Task<(Guid TenantId, SubscriptionResult<T>? Denied)>
        GuardAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null
            || !await _permissions.HasPermissionAsync(
                SubscriptionPermissionNames.View, ct))
            return (Guid.Empty,
                SubscriptionResult<T>.Fail(ForbiddenCode, ForbiddenMessage, 403));
        if (!_tenant.IsResolved || _tenant.Id is not { } tenantId)
            return (Guid.Empty, SubscriptionResult<T>.Fail(
                "tenant.required", "A resolved tenant is required.", 400));
        return (tenantId, null);
    }

    // ------------------------------------------------------------------
    // Summary
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<TenantCommissionSummaryDto>>
        GetSummaryAsync(CancellationToken ct = default)
    {
        var (tenantId, denied) =
            await GuardAsync<TenantCommissionSummaryDto>(ct);
        if (denied is not null) return denied;
        var now = UtcNow;

        var openInterval = await _db.CommissionEnablements.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ToUtc == null)
            .OrderByDescending(x => x.FromUtc)
            .FirstOrDefaultAsync(ct);
        var mode = openInterval?.Mode switch
        {
            CommissionEnablementModes.Live => CommissionEnablementModes.Live,
            CommissionEnablementModes.Shadow => "ShadowHidden",
            _ => CommissionEnablementModes.None,
        };
        var liveOpen = mode == CommissionEnablementModes.Live;

        var rate = await ResolveRateAsync(tenantId, branchId: null, now, ct);

        TenantCommissionCurrentPeriodDto? currentPeriod = null;
        IReadOnlyList<TenantCommissionBranchBreakdownDto>? branchBreakdown = null;
        IReadOnlyList<TenantCommissionOrderTypeBreakdownDto>? typeBreakdown = null;
        if (liveOpen && openInterval is not null)
            (currentPeriod, branchBreakdown, typeBreakdown) =
                await CurrentPeriodAsync(tenantId, openInterval, now, ct);

        // Accrued unbilled (§8.5 global): live unstatemented
        // accruals − unstatemented refund reversals + unstatemented
        // manual net, all periods; never clamped. BILL-11 perf:
        // set-based aggregates (server-side on PG, identical
        // predicates; the tenant filter stays intact).
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var accruedUnbilled = await CommissionMoneyAggregates.SumAsync(
                _db.CommissionAccruals.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && !x.IsShadow
                        && x.StatementId == null && x.Currency == "PKR"),
                x => x.CommissionAmount, serverSide, ct)
            + await CommissionMoneyAggregates.SignedAdjustmentSumAsync(
                _db.CommissionAdjustments.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && !x.IsShadow
                        && x.StatementId == null && x.Currency == "PKR"),
                kind => kind switch
                {
                    CommissionAdjustmentKinds.RefundReversal => -1m,
                    CommissionAdjustmentKinds.ManualDebit => 1m,
                    CommissionAdjustmentKinds.ManualCredit => -1m,
                    _ => 0m,
                }, serverSide, ct);

        // Outstanding splits grouped by purpose in the database
        // on PG (distinct purposes are a handful of rows); the
        // subscription/commission split itself stays the exact
        // purpose-set membership below.
        var openInvoiceQuery = _db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && (x.Status == InvoiceStatus.Issued
                    || x.Status == InvoiceStatus.Overdue)
                && x.Paid < x.Total);
        var openInvoices = serverSide
            ? (await openInvoiceQuery
                .GroupBy(x => x.Purpose)
                .Select(g => new
                {
                    Purpose = g.Key,
                    Outstanding = g.Sum(x => x.Total - x.Paid),
                }).ToListAsync(ct))
                .Select(x => (x.Purpose, x.Outstanding)).ToList()
            : (await openInvoiceQuery
                .Select(x => new { x.Purpose, Outstanding = x.Total - x.Paid })
                .ToListAsync(ct))
                .GroupBy(x => x.Purpose)
                .Select(g => (Purpose: g.Key,
                    Outstanding: g.Sum(x => x.Outstanding))).ToList();
        // P2-4: commission-side is the complement of the
        // subscription purposes — an unknown/legacy purpose
        // counts commission-side (fail closed, never plan money
        // and never vanished from both totals), exactly as
        // platform attention/overview split it (P1-3).
        var outstandingCommission = openInvoices
            .Where(x => !InvoicePurposes.IsSubscriptionPurpose(x.Purpose))
            .Sum(x => x.Outstanding);
        var outstandingSubscription = openInvoices
            .Where(x => InvoicePurposes.IsSubscriptionPurpose(x.Purpose))
            .Sum(x => x.Outstanding);

        var openExceptions = await _db.CommissionExceptions.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && !x.IsShadow
                && x.Status == "Open", ct);

        // CT-07 (D-176): trial subtotals from the CT-02 snapshot.
        var trialAccruedUnbilled = await CommissionMoneyAggregates.SumAsync(
            _db.CommissionAccruals.AsNoTracking()
                .Where(x => x.TenantId == tenantId && !x.IsShadow
                    && x.StatementId == null && x.Currency == "PKR"
                    && x.IsTrialAtCompletion),
            x => x.CommissionAmount, serverSide, ct);
        var trialStatemented = await CommissionMoneyAggregates.SumAsync(
            _db.CommissionStatements.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Currency == "PKR"),
            x => x.TrialGrossCommission, serverSide, ct);
        // Fix cycle 1 P2: exceptions/adjustments/commission
        // invoices are history too — an open missing-rate
        // exception must keep the tab (and its explanation)
        // reachable even with no statement/accrual yet.
        var hasHistory = await _db.CommissionStatements.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId, ct)
            || await _db.CommissionAccruals.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && !x.IsShadow, ct)
            || await _db.CommissionExceptions.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && !x.IsShadow, ct)
            || await _db.CommissionAdjustments.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && !x.IsShadow, ct)
            || outstandingCommission > 0;
        var (consentRecorded, consentNeedsReack, isTrialing) =
            await ConsentStateAsync(tenantId, rate, now, ct);

        return SubscriptionResult<TenantCommissionSummaryDto>.Success(
            new TenantCommissionSummaryDto(
                "PKR", mode, rate.RatePercent, rate.Source,
                currentPeriod, accruedUnbilled,
                outstandingCommission, outstandingSubscription,
                await CommissionCreditBalanceAsync(tenantId, ct),
                await OverpaymentCreditBalanceAsync(tenantId, ct),
                openExceptions, currentPeriod?.PeriodEndUtc,
                Paused: liveOpen && !await FlagOnAsync(tenantId, ct),
                TrialAccruedUnbilled: trialAccruedUnbilled,
                TrialStatemented: trialStatemented,
                HasCommissionHistory: hasHistory,
                ConsentRecorded: consentRecorded,
                ConsentNeedsReacknowledgement: consentNeedsReack,
                IsTrialing: isTrialing,
                BranchBreakdown: branchBreakdown,
                OrderTypeBreakdown: typeBreakdown));
    }

    /// <summary>Current period per the §9.2 pinned definition,
    /// derived by iterating the generator's own slice derivation
    /// (CommissionStatementCore.DeriveCanonicalSlice, P2-1) from
    /// max(watermark, open Live FromUtc) to the slice containing
    /// now: generating episode at each slice start, successor-
    /// episode truncation, billing-cycle-switch re-anchor and
    /// the annual 5-day stub all land exactly as generation
    /// will claim them, even when generation is slices behind.
    /// PeriodStartUtc = max(slice start, open Live FromUtc,
    /// watermark); PeriodEndUtc = that slice's (possibly
    /// truncated) end, which is also nextStatementAtUtc.
    /// Null while no episode has started yet (Live opened
    /// against a future-dated episode, BILL-10 P1-2): there is
    /// no current period and no next-statement date to promise
    /// — never an invented pattern slice; accrued-unbilled
    /// still reports money accrued inside the interval. Once
    /// the first episode starts, derivation advances to its
    /// start exactly as the generator does, so the displayed
    /// period is the generator's first slice.</summary>
    private async Task<(TenantCommissionCurrentPeriodDto? Period,
        IReadOnlyList<TenantCommissionBranchBreakdownDto>? Branches,
        IReadOnlyList<TenantCommissionOrderTypeBreakdownDto>? Types)>
        CurrentPeriodAsync(
        Guid tenantId, CommissionEnablement openLive, DateTime now,
        CancellationToken ct)
    {
        var state = await _db.CommissionTenantStates.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        var episodes = await _db.Subscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var watermark = state?.LastStatementPeriodEndUtc;

        // A watermark ahead of now (supplemental-final advance /
        // clock movement) must not move the slice containing
        // now: derive from the interval open and let the max()
        // below clamp the start to the slice end (empty period,
        // never inverted).
        var start = watermark is { } w && w <= now
            ? (w > openLive.FromUtc ? w : openLive.FromUtc)
            : openLive.FromUtc;
        DateTime? anchor = state?.SlicePatternAnchorUtc;
        string? cycle = state?.SlicePatternCycle;
        DateTime sliceStart;
        DateTime periodEnd;
        // Slices are 5–30 days (truncation events are finite
        // episode/switch instants), so even a watermark years
        // behind iterates a few hundred pure derivations; the
        // cap only bounds pathological data.
        for (var iteration = 0; ; iteration++)
        {
            var slice = iteration < 10000
                ? CommissionStatementCore.DeriveCanonicalSlice(
                    episodes, anchor, cycle, start)
                : null;
            if (slice is null)
            {
                // No episode had started by the slice start
                // (Live opened against a future-dated episode).
                // Before the first episode starts there is no
                // current period to show (null, and
                // nextStatementAtUtc null with it) — an anchored
                // pattern slice here would promise a statement
                // date generation will not produce. Once it has
                // started, advance to its start and derive the
                // generator's first slice (BILL-10 P1-2).
                var firstStart = CommissionStatementCore
                    .FirstEpisodeStartAfter(episodes, start);
                if (firstStart is not { } episodeStart
                    || episodeStart > now)
                    return (null, null, null);
                start = episodeStart;
                continue;
            }
            sliceStart = slice.PeriodStartUtc;
            periodEnd = slice.PeriodEndUtc;
            if (periodEnd > now) break;
            start = periodEnd;
            anchor = slice.PatternAnchorUtc;
            cycle = slice.PatternCycle;
        }

        var periodStart = sliceStart;
        if (openLive.FromUtc > periodStart) periodStart = openLive.FromUtc;
        if (watermark is { } wm && wm > periodStart) periodStart = wm;
        if (periodStart > periodEnd) periodStart = periodEnd;

        // BILL-11 perf: current-period totals as bounded
        // aggregates, not a full period projection.
        var periodQuery = _db.CommissionAccruals.AsNoTracking()
            .Where(x => x.TenantId == tenantId && !x.IsShadow
                && x.StatementId == null
                && x.CompletedAtUtc >= periodStart
                && x.CompletedAtUtc < periodEnd);
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var period = new TenantCommissionCurrentPeriodDto(
            periodStart, periodEnd,
            await CommissionMoneyAggregates.SumAsync(
                periodQuery, x => x.OrderTotal, serverSide, ct),
            await periodQuery.CountAsync(ct),
            await CommissionMoneyAggregates.SumAsync(
                periodQuery, x => x.CommissionAmount, serverSide, ct));
        var (branches, types) = await PeriodBreakdownsAsync(
            periodQuery, serverSide, ct);
        return (period, branches, types);
    }

    /// <summary>Order-type bucket: WhatsApp-channel orders bucket
    /// as WhatsApp whatever their fulfilment type; the rest by
    /// OrderType. Disjoint, so buckets foot to the total.</summary>
    internal static string OrderTypeBucket(string? channel, string? orderType)
        => string.Equals(channel, "WhatsApp", StringComparison.OrdinalIgnoreCase)
            ? "WhatsApp"
            : orderType switch
            {
                "Delivery" => "Delivery",
                "Pickup" => "Pickup",
                "DineIn" => "DineIn",
                _ => "Other",
            };

    private sealed record BreakdownRow(Guid BranchId, string Channel,
        string OrderType, decimal RatePercent, int OrderCount,
        decimal OrderTotal, decimal CommissionAmount);

    /// <summary>By-branch / by-order-type over the exact
    /// current-period predicate. PostgreSQL aggregates grouped
    /// server-side (branch × channel × type × rate — a handful
    /// of rows); the SQLite test store cannot sum decimal, so
    /// it projects the bounded period columns and aggregates
    /// in memory over the identical predicate (the
    /// CommissionMoneyAggregates precedent).</summary>
    private async Task<(
        IReadOnlyList<TenantCommissionBranchBreakdownDto> Branches,
        IReadOnlyList<TenantCommissionOrderTypeBreakdownDto> Types)>
        PeriodBreakdownsAsync(
            IQueryable<CommissionAccrual> periodQuery, bool serverSide,
            CancellationToken ct)
    {
        List<BreakdownRow> rows;
        if (serverSide)
        {
            rows = (await periodQuery
                .GroupBy(x => new
                    { x.BranchId, x.Channel, x.OrderType, x.RatePercent })
                .Select(g => new
                {
                    g.Key.BranchId, g.Key.Channel, g.Key.OrderType,
                    g.Key.RatePercent, OrderCount = g.Count(),
                    OrderTotal = g.Sum(x => x.OrderTotal),
                    CommissionAmount = g.Sum(x => x.CommissionAmount),
                }).ToListAsync(ct))
                .Select(x => new BreakdownRow(x.BranchId, x.Channel,
                    x.OrderType, x.RatePercent, x.OrderCount,
                    x.OrderTotal, x.CommissionAmount)).ToList();
        }
        else
        {
            rows = (await periodQuery
                .Select(x => new
                {
                    x.BranchId, x.Channel, x.OrderType, x.RatePercent,
                    x.OrderTotal, x.CommissionAmount,
                }).ToListAsync(ct))
                .GroupBy(x => (x.BranchId, x.Channel, x.OrderType,
                    x.RatePercent))
                .Select(g => new BreakdownRow(g.Key.BranchId,
                    g.Key.Channel, g.Key.OrderType, g.Key.RatePercent,
                    g.Count(), g.Sum(x => x.OrderTotal),
                    g.Sum(x => x.CommissionAmount))).ToList();
        }
        var branches = rows.GroupBy(x => x.BranchId)
            .Select(g =>
            {
                var rates = g.Select(x => x.RatePercent).Distinct().ToList();
                return new TenantCommissionBranchBreakdownDto(
                    g.Key, null,
                    rates.Count == 1 ? rates[0] : null,
                    g.Sum(x => x.OrderCount), g.Sum(x => x.OrderTotal),
                    g.Sum(x => x.CommissionAmount));
            })
            .OrderByDescending(x => x.CommissionAmount)
            .ThenBy(x => x.BranchId).ToList();
        var types = rows
            .GroupBy(x => OrderTypeBucket(x.Channel, x.OrderType))
            .Select(g => new TenantCommissionOrderTypeBreakdownDto(
                g.Key, g.Sum(x => x.OrderCount),
                g.Sum(x => x.OrderTotal), g.Sum(x => x.CommissionAmount)))
            .OrderByDescending(x => x.EligibleOrderTotal)
            .ThenBy(x => x.OrderType).ToList();
        return (branches, types);
    }

    // ------------------------------------------------------------------
    // Effective rate
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<TenantCommissionEffectiveRateDto>>
        GetEffectiveRateAsync(Guid? branchId, CancellationToken ct = default)
    {
        var (tenantId, denied) =
            await GuardAsync<TenantCommissionEffectiveRateDto>(ct);
        if (denied is not null) return denied;
        if (branchId is { } branch
            && await ValidateBranchAsync<
                TenantCommissionEffectiveRateDto>(tenantId, branch, ct)
                is { } invalid)
            return invalid;
        var rate = await ResolveRateAsync(tenantId, branchId, UtcNow, ct);
        return SubscriptionResult<TenantCommissionEffectiveRateDto>.Success(
            new TenantCommissionEffectiveRateDto(
                rate.RatePercent, rate.Source, SourceLabel(rate.Source),
                rate.EffectiveFromUtc, 1000m,
                rate.RatePercent is { } percent
                    ? Math.Round(1000m * percent / 100m, 2,
                        MidpointRounding.AwayFromZero)
                    : null));
    }

    private sealed record TenantRate(decimal? RatePercent, string Source,
        DateTime? EffectiveFromUtc);

    /// <summary>Branch → Tenant → pinned plan version → Platform
    /// at the instant, first hit wins including explicit 0%
    /// (§3.2), on filtered sets: the rates filter already admits
    /// platform rows (TenantId null) plus own-tenant rows, and
    /// the explicit predicates name the legs. Only the winning
    /// leg leaves this method — other levels' values and every
    /// Reason stay server-side. The plan leg follows the one
    /// display rule shared with the platform preview (§9.1 #10,
    /// P2-2): covering episode's pinned version, else the
    /// latest episode overall (current pinned — e.g. successor
    /// not yet started after a cancellation). Accrual is
    /// deliberately different: covering-only at completion
    /// (§5.2 money truth), so a displayed plan rate in a gap
    /// never retro-prices an order completed in that gap.</summary>
    private async Task<TenantRate> ResolveRateAsync(
        Guid tenantId, Guid? branchId, DateTime atUtc, CancellationToken ct)
    {
        var rows = await _db.CommissionRates.AsNoTracking()
            .Where(x => x.CancelledAtUtc == null
                && x.EffectiveFromUtc <= atUtc
                && (x.EffectiveToUtc == null || x.EffectiveToUtc > atUtc)
                && ((branchId != null
                        && x.Scope == CommissionRateScope.Branch
                        && x.TenantId == tenantId && x.BranchId == branchId)
                    || (x.Scope == CommissionRateScope.Tenant
                        && x.TenantId == tenantId)
                    || x.Scope == CommissionRateScope.Platform))
            .OrderByDescending(x => x.EffectiveFromUtc)
            .ToListAsync(ct);
        var branch = rows.FirstOrDefault(
            x => x.Scope == CommissionRateScope.Branch);
        if (branch is not null)
            return new TenantRate(branch.RatePercent, "Branch",
                branch.EffectiveFromUtc);
        var tenant = rows.FirstOrDefault(
            x => x.Scope == CommissionRateScope.Tenant);
        if (tenant is not null)
            return new TenantRate(tenant.RatePercent, "Tenant",
                tenant.EffectiveFromUtc);

        var episodes = await _db.Subscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var episode = CommissionStatementCore.CoveringEpisode(
                episodes, atUtc)
            ?? CommissionStatementCore.LatestEpisode(episodes);
        if (episode is not null)
        {
            var planRate = await _db.PlanVersions.AsNoTracking()
                .Where(x => x.Id == episode.PlanVersionId
                    && x.Status == PlanStatus.Published)
                .Select(x => x.CommissionRatePercent)
                .FirstOrDefaultAsync(ct);
            if (planRate is { } rate)
                return new TenantRate(rate, "Plan", null);
        }

        var platform = rows.FirstOrDefault(
            x => x.Scope == CommissionRateScope.Platform);
        return platform is not null
            ? new TenantRate(platform.RatePercent, "Platform",
                platform.EffectiveFromUtc)
            : new TenantRate(null, "Missing", null);
    }

    private static string SourceLabel(string source) => source switch
    {
        "Branch" => "Rate set for this branch",
        "Tenant" => "Rate set for your business",
        "Plan" => "Rate from your plan",
        "Platform" => "Standard Dastarkhwan rate",
        _ => "No commission rate is set yet",
    };

    // ------------------------------------------------------------------
    // Statements
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<
        SubscriptionPage<TenantCommissionStatementDto>>> ListStatementsAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var result = await ListStatementsPageAsync(
            new TenantCommissionStatementQuery(Page: page, PageSize: pageSize),
            ct);
        if (!result.IsSuccess || result.Value is null)
            return SubscriptionResult<
                SubscriptionPage<TenantCommissionStatementDto>>.Fail(
                result.Failure!.Code, result.Failure.Message,
                result.Failure.HttpStatus);
        var value = result.Value;
        return SubscriptionResult<
            SubscriptionPage<TenantCommissionStatementDto>>.Success(
            new SubscriptionPage<TenantCommissionStatementDto>(
                value.Items, value.Page, value.PageSize, value.TotalCount));
    }

    /// <summary>Statement status predicate, mirroring the tenant
    /// UI derivation exactly (pending-issuance first, then
    /// no-invoice, then invoice outstanding). Joined to the
    /// invoice leg so to-pay/settled use live outstanding.</summary>
    private IQueryable<CommissionStatement> StatementStatusFilter(
        IQueryable<CommissionStatement> query, Guid tenantId, string status)
        => status switch
        {
            "pending-issuance" => query.Where(x =>
                x.IssuanceState == "PendingIssuance"
                || (x.InvoiceId == null
                    && (x.AmountDueAtIssue > 0 || x.PreCreditNetAmount > 0))),
            "nothing-to-pay" or "no-bill" => query.Where(x =>
                x.IssuanceState != "PendingIssuance" && x.InvoiceId == null
                && x.AmountDueAtIssue <= 0 && x.PreCreditNetAmount <= 0),
            "credit" => query.Where(x =>
                x.IssuanceState != "PendingIssuance" && x.InvoiceId == null
                && x.AmountDueAtIssue <= 0 && x.PreCreditNetAmount <= 0
                && (x.CreditEarned > 0 || x.PreCreditNetAmount < 0)),
            "to-pay" => query.Where(x => x.InvoiceId != null
                && _db.Invoices.Any(i => i.TenantId == tenantId
                    && i.Id == x.InvoiceId && i.Total > i.Paid)),
            "settled" or "paid" => query.Where(x => x.InvoiceId != null
                && !_db.Invoices.Any(i => i.TenantId == tenantId
                    && i.Id == x.InvoiceId && i.Total > i.Paid)),
            // Unknown status matches nothing — never widens.
            _ => query.Where(x => false),
        };

    private static (int Month, int Year)? ParseMonthYear(string search)
    {
        var parts = search.Split(
            new[] { ' ', '-', '/', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;
        var months = new[]
        {
            "january", "february", "march", "april", "may", "june",
            "july", "august", "september", "october", "november",
            "december",
        };
        int? month = null, year = null;
        foreach (var part in parts)
        {
            var lower = part.ToLowerInvariant();
            var index = Array.FindIndex(months,
                m => m == lower || m[..3] == lower);
            if (index >= 0) month = index + 1;
            else if (int.TryParse(part, out var y) && y is >= 2000 and <= 2100)
                year = y;
        }
        return month is { } m && year is { } yr ? (m, yr) : null;
    }

    public async Task<SubscriptionResult<
        TenantCommissionStatementPageDto>> ListStatementsPageAsync(
        TenantCommissionStatementQuery query, CancellationToken ct = default)
    {
        var (tenantId, denied) = await GuardAsync<
            TenantCommissionStatementPageDto>(ct);
        if (denied is not null) return denied;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        IQueryable<CommissionStatement> Base(bool withStatus, bool withYear)
        {
            var q = _db.CommissionStatements.AsNoTracking()
                .Where(x => x.TenantId == tenantId);
            var search = query.Search?.Trim();
            if (!string.IsNullOrEmpty(search))
            {
                if (ParseMonthYear(search) is { } my)
                {
                    var monthStart = new DateTime(my.Year, my.Month, 1,
                        0, 0, 0, DateTimeKind.Utc);
                    var monthEnd = monthStart.AddMonths(1);
                    q = q.Where(x => x.PeriodStartUtc < monthEnd
                        && x.PeriodEndUtc > monthStart);
                }
                else
                {
                    var needle = search.ToLowerInvariant();
                    q = q.Where(x =>
                        (x.StatementNumber != null
                            && x.StatementNumber.ToLower().Contains(needle))
                        || x.Kind.ToLower().Contains(needle)
                        || (x.InvoiceId != null && _db.Invoices.Any(i =>
                            i.TenantId == tenantId && i.Id == x.InvoiceId
                            && i.Number.ToLower().Contains(needle))));
                }
            }
            if (withStatus && !string.IsNullOrWhiteSpace(query.Status)
                && !string.Equals(query.Status, "all",
                    StringComparison.OrdinalIgnoreCase))
                q = StatementStatusFilter(q, tenantId,
                    query.Status.Trim().ToLowerInvariant());
            if (withYear && query.Year is { } year)
                q = q.Where(x => x.PeriodStartUtc.Year == year);
            return q;
        }

        var filtered = Base(withStatus: true, withYear: true);
        var total = await filtered.CountAsync(ct);
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var filteredNet = await CommissionMoneyAggregates.SumAsync(
            filtered, x => x.PreCreditNetAmount, serverSide, ct);
        var rows = await filtered
            .OrderByDescending(x => x.PeriodEndUtc)
            .ThenByDescending(x => x.IssuedAtUtc)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var invoices = await InvoicesByIdAsync(
            tenantId, rows.Where(x => x.InvoiceId is not null)
                .Select(x => x.InvoiceId!.Value), ct);

        // Facets: status counts ignore the status filter, year
        // counts ignore the year filter; both keep search.
        var statusBase = Base(withStatus: false, withYear: true);
        var statusCounts = new List<TenantCommissionFilterCountDto>();
        foreach (var status in new[]
                 { "to-pay", "settled", "pending-issuance",
                   "nothing-to-pay", "credit" })
            statusCounts.Add(new TenantCommissionFilterCountDto(status,
                await StatementStatusFilter(statusBase, tenantId, status)
                    .CountAsync(ct)));
        var yearBase = Base(withStatus: true, withYear: false);
        var years = await yearBase
            .Select(x => x.PeriodStartUtc.Year).Distinct()
            .OrderByDescending(y => y).ToListAsync(ct);
        var yearCounts = new List<TenantCommissionFilterCountDto>();
        foreach (var year in years)
            yearCounts.Add(new TenantCommissionFilterCountDto(
                year.ToString(System.Globalization.CultureInfo.InvariantCulture),
                await yearBase.CountAsync(
                    x => x.PeriodStartUtc.Year == year, ct)));

        return SubscriptionResult<
            TenantCommissionStatementPageDto>.Success(
            new TenantCommissionStatementPageDto(
                rows.Select(x => ToStatementDto(x, invoices)).ToList(),
                page, pageSize, total, filteredNet,
                statusCounts, yearCounts));
    }

    public async Task<SubscriptionResult<
        TenantCommissionStatementDetailDto>> GetStatementAsync(
        Guid statementId, CancellationToken ct = default)
    {
        var (tenantId, denied) =
            await GuardAsync<TenantCommissionStatementDetailDto>(ct);
        if (denied is not null) return denied;
        // Own-tenant predicate + EF filter: a cross-tenant id and
        // a missing id answer the identical 404.
        var statement = await _db.CommissionStatements.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == statementId
                && x.TenantId == tenantId, ct);
        if (statement is null)
            return SubscriptionResult<
                TenantCommissionStatementDetailDto>.Fail(
                "subscription.commission_statement_not_found",
                "That commission statement was not found.", 404);

        // BILL-11 perf: bands aggregate set-based; adjustment
        // order numbers resolve only the linked accrual ids
        // (bounded by adjustment count), never the whole
        // claimed set.
        var bands = (await CommissionStatementCore.StatementBandsAsync(
                _db, tenantId, statement.Id, ignoreFilters: false, ct))
            .Select(band => new TenantCommissionStatementBandDto(
                band.BranchId, null, band.RatePercent,
                TenantSource(band.RateSource), band.OrderTotal,
                band.OrderCount, band.CommissionAmount))
            .ToList();

        var adjustments = await _db.CommissionAdjustments.AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && x.StatementId == statement.Id && !x.IsShadow)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var linkedIds = adjustments
            .Where(x => x.AccrualId is not null)
            .Select(x => x.AccrualId!.Value).Distinct().ToList();
        var orderNumbers = linkedIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.CommissionAccruals.AsNoTracking()
                .Where(x => x.TenantId == tenantId
                    && linkedIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.OrderNumber, ct);

        var invoices = await InvoicesByIdAsync(tenantId,
            statement.InvoiceId is { } invoiceId
                ? new[] { invoiceId } : Array.Empty<Guid>(), ct);
        return SubscriptionResult<
            TenantCommissionStatementDetailDto>.Success(
            new TenantCommissionStatementDetailDto(
                ToStatementDto(statement, invoices), bands,
                adjustments.Select(x => ToAdjustmentDto(x,
                    x.AccrualId is { } id
                        ? orderNumbers.GetValueOrDefault(id) : null))
                    .ToList()));
    }

    /// <summary>Tenant-safe adjustment label derivation (§9.2,
    /// deterministic): the stored Reason and actor never reach
    /// the tenant.</summary>
    private static TenantCommissionAdjustmentDto ToAdjustmentDto(
        CommissionAdjustment adjustment, string? orderNumber)
    {
        var (label, signed) = adjustment.Kind switch
        {
            CommissionAdjustmentKinds.RefundReversal => (
                orderNumber is not null
                    ? $"Refund given back on order {orderNumber}"
                    : "Refund adjustment",
                -adjustment.Amount),
            CommissionAdjustmentKinds.ManualCredit => (
                "Correction from Dastarkhwan — reduces your commission",
                -adjustment.Amount),
            CommissionAdjustmentKinds.ManualDebit => (
                "Correction from Dastarkhwan — adds to your commission",
                adjustment.Amount),
            _ => ("Correction from Dastarkhwan", adjustment.Amount),
        };
        return new TenantCommissionAdjustmentDto(
            adjustment.Kind, label, signed, orderNumber,
            adjustment.CreatedAtUtc);
    }

    private async Task<Dictionary<Guid, SubscriptionInvoice>>
        InvoicesByIdAsync(Guid tenantId, IEnumerable<Guid> invoiceIds,
            CancellationToken ct)
    {
        var ids = invoiceIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, SubscriptionInvoice>();
        return await _db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
    }

    private static TenantCommissionStatementDto ToStatementDto(
        CommissionStatement statement,
        IReadOnlyDictionary<Guid, SubscriptionInvoice> invoices)
    {
        var invoice = statement.InvoiceId is { } id
            ? invoices.GetValueOrDefault(id) : null;
        return new TenantCommissionStatementDto(
            statement.Id, statement.Kind,
            statement.PeriodStartUtc, statement.PeriodEndUtc,
            statement.Currency, statement.GrossCommission,
            statement.ReversalTotal, statement.ManualAdjustmentNet,
            statement.PreCreditNetAmount,
            statement.CommissionCreditApplied,
            statement.OverpaymentCreditApplied, statement.CreditEarned,
            statement.AmountDueAtIssue, statement.AccrualCount,
            statement.AdjustmentCount,
            statement.OpenExceptionCountAtIssue, statement.IssuedAtUtc,
            statement.InvoiceId, invoice?.Number,
            invoice?.DueAtUtc ?? statement.DueAtUtc,
            invoice?.Total, invoice?.Paid,
            invoice is null ? 0m : invoice.Total - invoice.Paid,
            statement.IssuanceState,
            statement.TrialGrossCommission,
            statement.NonTrialGrossCommission,
            statement.StatementNumber);
    }

    // ------------------------------------------------------------------
    // Accrual proof lines
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<
        SubscriptionPage<TenantCommissionAccrualDto>>> ListAccrualsAsync(
        Guid? statementId, Guid? branchId, int page, int pageSize,
        CancellationToken ct = default)
    {
        var result = await ListAccrualsPageAsync(
            new TenantCommissionAccrualQuery(
                StatementId: statementId, BranchId: branchId,
                Page: page, PageSize: pageSize), ct);
        if (!result.IsSuccess || result.Value is null)
            return SubscriptionResult<
                SubscriptionPage<TenantCommissionAccrualDto>>.Fail(
                result.Failure!.Code, result.Failure.Message,
                result.Failure.HttpStatus);
        var value = result.Value;
        return SubscriptionResult<
            SubscriptionPage<TenantCommissionAccrualDto>>.Success(
            new SubscriptionPage<TenantCommissionAccrualDto>(
                value.Items, value.Page, value.PageSize, value.TotalCount));
    }

    /// <summary>Order-type bucket predicate (disjoint buckets —
    /// see OrderTypeBucket). Unknown bucket matches nothing.</summary>
    private static IQueryable<CommissionAccrual> OrderTypeFilter(
        IQueryable<CommissionAccrual> query, string bucket)
        => bucket switch
        {
            "WhatsApp" => query.Where(x => x.Channel == "WhatsApp"),
            "Delivery" or "Pickup" or "DineIn" => query.Where(x =>
                x.Channel != "WhatsApp" && x.OrderType == bucket),
            "Other" => query.Where(x => x.Channel != "WhatsApp"
                && x.OrderType != "Delivery" && x.OrderType != "Pickup"
                && x.OrderType != "DineIn"),
            _ => query.Where(x => false),
        };

    private static string? NormalizeBucket(string? orderType)
    {
        if (string.IsNullOrWhiteSpace(orderType)) return null;
        var value = orderType.Trim();
        if (string.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var bucket in new[]
                 { "Delivery", "Pickup", "DineIn", "WhatsApp", "Other" })
            if (string.Equals(value, bucket,
                    StringComparison.OrdinalIgnoreCase)
                || (bucket == "DineIn" && string.Equals(value, "dine-in",
                    StringComparison.OrdinalIgnoreCase)))
                return bucket;
        return value; // unknown: OrderTypeFilter matches nothing
    }

    public async Task<SubscriptionResult<
        TenantCommissionAccrualPageDto>> ListAccrualsPageAsync(
        TenantCommissionAccrualQuery query, CancellationToken ct = default)
    {
        var (tenantId, denied) = await GuardAsync<
            TenantCommissionAccrualPageDto>(ct);
        if (denied is not null) return denied;
        if (query.BranchId is { } branch
            && await ValidateBranchAsync<
                TenantCommissionAccrualPageDto>(
                tenantId, branch, ct) is { } invalidBranch)
            return invalidBranch;
        if (query.StatementId is { } statement
            && !await _db.CommissionStatements.AsNoTracking().AnyAsync(
                x => x.Id == statement && x.TenantId == tenantId, ct))
            return SubscriptionResult<
                TenantCommissionAccrualPageDto>.Fail(
                "subscription.commission_statement_not_found",
                "That commission statement was not found.", 404);

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var bucket = NormalizeBucket(query.OrderType);

        IQueryable<CommissionAccrual> Base(bool withType, bool withBranch)
        {
            var q = _db.CommissionAccruals.AsNoTracking()
                .Where(x => x.TenantId == tenantId && !x.IsShadow
                    && (query.StatementId == null
                        || x.StatementId == query.StatementId)
                    && (query.FromUtc == null
                        || x.CompletedAtUtc >= query.FromUtc)
                    && (query.ToUtc == null
                        || x.CompletedAtUtc < query.ToUtc));
            if (withBranch && query.BranchId is { } branchId)
                q = q.Where(x => x.BranchId == branchId);
            if (withType && bucket is not null)
                q = OrderTypeFilter(q, bucket);
            var search = query.Search?.Trim().TrimStart('#').Trim();
            if (!string.IsNullOrEmpty(search))
            {
                var needle = search.ToLowerInvariant();
                q = q.Where(x =>
                    x.OrderNumber.ToLower().Contains(needle)
                    || x.OrderType.ToLower().Contains(needle)
                    || x.Channel.ToLower().Contains(needle));
            }
            return q;
        }

        var filtered = Base(withType: true, withBranch: true);
        var total = await filtered.CountAsync(ct);
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var filteredOrderTotal = await CommissionMoneyAggregates.SumAsync(
            filtered, x => x.OrderTotal, serverSide, ct);
        var filteredCommission = await CommissionMoneyAggregates.SumAsync(
            filtered, x => x.CommissionAmount, serverSide, ct);

        var sorted = query.Sort?.Trim().ToLowerInvariant() switch
        {
            "commission-desc" => filtered
                .OrderByDescending(x => x.CommissionAmount)
                .ThenByDescending(x => x.CompletedAtUtc)
                .ThenByDescending(x => x.Id),
            "total-desc" => filtered
                .OrderByDescending(x => x.OrderTotal)
                .ThenByDescending(x => x.CompletedAtUtc)
                .ThenByDescending(x => x.Id),
            _ => filtered
                .OrderByDescending(x => x.CompletedAtUtc)
                .ThenByDescending(x => x.Id),
        };
        var rows = await sorted
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        // Facets: type counts ignore the type filter, branch
        // counts ignore the branch filter; both keep search,
        // time and statement scope.
        var typeBase = Base(withType: false, withBranch: true);
        var typeCounts = new List<TenantCommissionFilterCountDto>();
        foreach (var name in new[]
                 { "Delivery", "Pickup", "DineIn", "WhatsApp", "Other" })
            typeCounts.Add(new TenantCommissionFilterCountDto(name,
                await OrderTypeFilter(typeBase, name).CountAsync(ct)));
        var branchBase = Base(withType: true, withBranch: false);
        var branchIds = await branchBase.Select(x => x.BranchId)
            .Distinct().ToListAsync(ct);
        var branchCounts = new List<TenantCommissionFilterCountDto>();
        foreach (var branchId in branchIds)
            branchCounts.Add(new TenantCommissionFilterCountDto(
                branchId.ToString(),
                await branchBase.CountAsync(
                    x => x.BranchId == branchId, ct),
                BranchId: branchId));
        branchCounts = branchCounts
            .OrderByDescending(x => x.Count).ThenBy(x => x.Key).ToList();

        return SubscriptionResult<
            TenantCommissionAccrualPageDto>.Success(
            new TenantCommissionAccrualPageDto(
                rows.Select(x => new TenantCommissionAccrualDto(
                    x.Id, x.OrderId, x.OrderNumber, x.BranchId, null,
                    x.Channel, x.CompletedAtUtc, x.OrderTotal,
                    x.RatePercent, TenantSource(x.RateSource),
                    x.CommissionAmount, x.StatementId,
                    x.IsTrialAtCompletion, x.OrderType)).ToList(),
                page, pageSize, total,
                filteredOrderTotal, filteredCommission,
                typeCounts, branchCounts));
    }

    private static string TenantSource(string rateSource)
        => rateSource == "PlanVersion" ? "Plan" : rateSource;

    // ------------------------------------------------------------------
    // Disclosure + consent (CT-03, D-176; fix cycle 1 P1-2)
    // ------------------------------------------------------------------

    /// <summary>Branch special rates in force now for this tenant:
    /// the branch legs that override the shop-level rate. Own
    /// tenant rows only; reasons never leave the server.</summary>
    private async Task<List<(Guid BranchId, decimal RatePercent)>>
        BranchRatesAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        var rows = await _db.CommissionRates.AsNoTracking()
            .Where(x => x.Scope == CommissionRateScope.Branch
                && x.TenantId == tenantId && x.BranchId != null
                && x.CancelledAtUtc == null
                && x.EffectiveFromUtc <= now
                && (x.EffectiveToUtc == null || x.EffectiveToUtc > now))
            .OrderByDescending(x => x.EffectiveFromUtc)
            .Select(x => new { x.BranchId, x.RatePercent })
            .ToListAsync(ct);
        return rows.GroupBy(x => x.BranchId!.Value)
            .Select(g => (g.Key, g.First().RatePercent))
            .OrderBy(x => x.Key).ToList();
    }

    /// <summary>All consents for the tenant, newest first. Bound
    /// state is "any acknowledgement matches the terms shown now"
    /// — same-instant records have no reliable order, and a rate
    /// returning to previously acknowledged terms is covered by
    /// that acknowledgement.</summary>
    private async Task<List<CommissionDisclosure>> ConsentsAsync(
        Guid tenantId, CancellationToken ct)
        => await _db.CommissionDisclosures.AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(ct);

    /// <summary>Bound consent state for the summary: recorded only
    /// when the latest acknowledgement names the rate + source +
    /// branch set shown now; any earlier consent under different
    /// terms needs re-acknowledgement (rate-change notice).</summary>
    private async Task<(bool Recorded, bool NeedsReack, bool IsTrialing)>
        ConsentStateAsync(Guid tenantId, TenantRate rate, DateTime now,
            CancellationToken ct)
    {
        var branchRates = await BranchRatesAsync(tenantId, now, ct);
        var snapshot = CommissionTrialSnapshot.BranchRatesSnapshot(branchRates);
        var consents = await ConsentsAsync(tenantId, ct);
        var recorded = consents.Any(x =>
            CommissionTrialSnapshot.ConsentMatches(
                x, rate.RatePercent, rate.Source, snapshot));
        var consent = consents.FirstOrDefault();
        var episodes = await _db.Subscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var episode = CommissionStatementCore.CoveringEpisode(episodes, now)
            ?? CommissionStatementCore.LatestEpisode(episodes);
        return (recorded,
            consent is not null && !recorded,
            episode?.Status == SubscriptionStatus.Trialing);
    }

    public async Task<SubscriptionResult<TenantCommissionDisclosureDto>>
        GetDisclosureAsync(CancellationToken ct = default)
    {
        var (tenantId, denied) =
            await GuardAsync<TenantCommissionDisclosureDto>(ct);
        if (denied is not null) return denied;
        var (rate, mode, episode, branchRates) =
            await DisclosureContextAsync(tenantId, ct);
        var snapshot = CommissionTrialSnapshot.BranchRatesSnapshot(branchRates);
        var consents = await ConsentsAsync(tenantId, ct);
        var matching = consents.FirstOrDefault(x =>
            CommissionTrialSnapshot.ConsentMatches(
                x, rate.RatePercent, rate.Source, snapshot));
        var consent = matching ?? consents.FirstOrDefault();
        var recorded = matching is not null;
        return SubscriptionResult<TenantCommissionDisclosureDto>.Success(
            new TenantCommissionDisclosureDto(
                rate.RatePercent, rate.Source,
                CommissionTrialSnapshot.DisclosureText(
                    rate.RatePercent, rate.Source, branchRates),
                CommissionCalc.DisclosureVersion,
                recorded, recorded ? consent?.CreatedAtUtc : null, mode,
                episode?.Status == SubscriptionStatus.Trialing,
                BranchRates: branchRates.Select(x =>
                    new CommissionBranchRateDto(x.BranchId, null,
                        x.RatePercent)).ToList(),
                NeedsReacknowledgement: consent is not null && !recorded,
                ConsentRatePercent: consent?.RatePercent,
                ConsentRateSource: consent?.RateSource,
                HasAnyConsent: consent is not null));
    }

    public async Task<SubscriptionResult<CommissionDisclosureDto>>
        RecordDisclosureAsync(RecordCommissionDisclosureRequest request,
            CancellationToken ct = default)
    {
        var (tenantId, denied) =
            await GuardAsync<CommissionDisclosureDto>(ct);
        if (denied is not null) return denied;
        // Enablement is reserved vocabulary with no caller by
        // design (explicit scope): a platform act can never
        // consent for the merchant.
        if (request is null || request.Kind is not (
                CommissionDisclosureKinds.TrialStart
                or CommissionDisclosureKinds.MerchantAcknowledgement))
            return SubscriptionResult<CommissionDisclosureDto>.Fail(
                "subscription.validation",
                "Disclosure kind must be TrialStart or MerchantAcknowledgement.");
        var (rate, mode, episode, branchRates) =
            await DisclosureContextAsync(tenantId, ct);
        var snapshot = CommissionTrialSnapshot.BranchRatesSnapshot(branchRates);
        var existing = await ExistingConsentAsync(
            tenantId, request.Kind, rate, snapshot, episode, ct);
        if (existing is not null)
            return SubscriptionResult<CommissionDisclosureDto>.Success(
                ToDisclosureDto(existing));
        var row = new CommissionDisclosure
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubscriptionId = episode?.Id,
            Kind = request.Kind,
            DisclosureVersion = CommissionCalc.DisclosureVersion,
            RatePercent = rate.RatePercent,
            RateSource = rate.Source,
            EnablementMode = mode,
            DisclosureText = CommissionTrialSnapshot.DisclosureText(
                rate.RatePercent, rate.Source, branchRates),
            BranchRatesSnapshot = snapshot,
            ActorId = ActorId,
            CreatedAtUtc = UtcNow,
        };
        _db.CommissionDisclosures.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Unique consent index arbitrated a concurrent replay:
            // return the standing record, never a duplicate/error.
            _db.ChangeTracker.Clear();
            var winner = await ExistingConsentAsync(
                tenantId, request.Kind, rate, snapshot, episode, ct);
            if (winner is null) throw;
            return SubscriptionResult<CommissionDisclosureDto>.Success(
                ToDisclosureDto(winner));
        }
        return SubscriptionResult<CommissionDisclosureDto>.Success(
            ToDisclosureDto(row));
    }

    private async Task<CommissionDisclosure?> ExistingConsentAsync(
        Guid tenantId, string kind, TenantRate rate, string snapshot,
        TenantSubscription? episode, CancellationToken ct)
        => await _db.CommissionDisclosures.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Kind == kind
                && x.DisclosureVersion == CommissionCalc.DisclosureVersion
                && x.RatePercent == rate.RatePercent
                && x.RateSource == rate.Source
                && x.BranchRatesSnapshot == snapshot
                && x.SubscriptionId == (episode == null ? null : episode.Id))
            .OrderByDescending(x => x.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

    private async Task<(TenantRate Rate, string Mode,
        TenantSubscription? Episode,
        List<(Guid BranchId, decimal RatePercent)> BranchRates)>
        DisclosureContextAsync(Guid tenantId, CancellationToken ct)
    {
        var now = UtcNow;
        var rate = await ResolveRateAsync(tenantId, branchId: null, now, ct);
        var branchRates = await BranchRatesAsync(tenantId, now, ct);
        var openInterval = await _db.CommissionEnablements.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ToUtc == null)
            .OrderByDescending(x => x.FromUtc)
            .FirstOrDefaultAsync(ct);
        var mode = openInterval?.Mode switch
        {
            CommissionEnablementModes.Live => CommissionEnablementModes.Live,
            CommissionEnablementModes.Shadow => "ShadowHidden",
            _ => CommissionEnablementModes.None,
        };
        var episodes = await _db.Subscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var episode = CommissionStatementCore.CoveringEpisode(episodes, now)
            ?? CommissionStatementCore.LatestEpisode(episodes);
        return (rate, mode, episode, branchRates);
    }

    private static CommissionDisclosureDto ToDisclosureDto(
        CommissionDisclosure x) => new(
        x.Id, x.TenantId, x.SubscriptionId, x.Kind, x.DisclosureVersion,
        x.RatePercent, x.RateSource, x.EnablementMode, x.DisclosureText,
        x.ActorId, x.CreatedAtUtc, x.BranchRatesSnapshot);

    // ------------------------------------------------------------------
    // Balances (filtered-set twins of the §8.5 formulas)
    // ------------------------------------------------------------------

    private async Task<decimal> CommissionCreditBalanceAsync(
        Guid tenantId, CancellationToken ct)
    {
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var earned = await CommissionMoneyAggregates.SumAsync(
            _db.CommissionCredits.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Currency == "PKR"),
            x => x.Amount, serverSide, ct);
        var applied = await CommissionMoneyAggregates.SumAsync(
            _db.CommissionCreditApplications.AsNoTracking()
                .Where(x => x.TenantId == tenantId),
            x => x.Amount, serverSide, ct);
        return Math.Max(0m, earned - applied);
    }

    private async Task<decimal> OverpaymentCreditBalanceAsync(
        Guid tenantId, CancellationToken ct)
    {
        var kinds = new[]
        {
            MoneyCorrectionKind.OverpaymentCredit,
            MoneyCorrectionKind.CreditApplied,
            MoneyCorrectionKind.CreditRefunded,
            MoneyCorrectionKind.CreditReversed,
            MoneyCorrectionKind.CreditRestored,
            MoneyCorrectionKind.CreditClawedBack,
        };
        // Per-source remaining aggregated server-side on PG
        // (one row per source back, clamped per source exactly
        // as before); SQLite groups the same projection.
        var query = _db.MoneyCorrections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Currency == "PKR"
                && kinds.Contains(x.Kind));
        IEnumerable<decimal> remainings;
        if (CommissionMoneyAggregates.ServerSide(_db))
        {
            remainings = await query
                .GroupBy(x => x.PaymentId)
                .Select(g =>
                    g.Sum(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit
                        || x.Kind == MoneyCorrectionKind.CreditRestored
                        ? x.Amount : 0m)
                    - g.Sum(x => x.Kind == MoneyCorrectionKind.CreditApplied
                        || x.Kind == MoneyCorrectionKind.CreditRefunded
                        || x.Kind == MoneyCorrectionKind.CreditReversed
                        ? x.Amount : 0m))
                .ToListAsync(ct);
        }
        else
        {
            var rows = await query
                .Select(x => new { x.PaymentId, x.Kind, x.Amount })
                .ToListAsync(ct);
            remainings = rows.GroupBy(x => x.PaymentId)
                .Select(group => group.Sum(row => row.Kind switch
                {
                    MoneyCorrectionKind.OverpaymentCredit => row.Amount,
                    MoneyCorrectionKind.CreditRestored => row.Amount,
                    MoneyCorrectionKind.CreditApplied => -row.Amount,
                    MoneyCorrectionKind.CreditRefunded => -row.Amount,
                    MoneyCorrectionKind.CreditReversed => -row.Amount,
                    _ => 0m,
                }));
        }
        return remainings.Sum(remaining => Math.Max(0m, remaining));
    }

    private async Task<bool> FlagOnAsync(Guid tenantId, CancellationToken ct)
    {
        if (_flags is null) return false;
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

    /// <summary>Foreign and unknown branches are the identical
    /// 404 (§9 conventions); an unavailable scope directory
    /// fails closed with 503, never a guessed answer.</summary>
    private async Task<SubscriptionResult<T>?> ValidateBranchAsync<T>(
        Guid tenantId, Guid branchId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return SubscriptionResult<T>.Fail(
                "subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.",
                503);
        try
        {
            return await _scopeDirectory.BranchBelongsToTenantAsync(
                    tenantId, branchId, ct)
                ? null
                : SubscriptionResult<T>.Fail(
                    "subscription.branch_not_found",
                    "That branch was not found.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SubscriptionResult<T>.Fail(
                "subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.",
                503);
        }
    }
}
