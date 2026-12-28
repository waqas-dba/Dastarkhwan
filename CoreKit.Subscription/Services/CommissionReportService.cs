using System.Globalization;
using System.Security.Claims;
using System.Text;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// CT-04/CT-06 (D-176): platform commission money dashboard,
/// CSV export and trial-start activation readiness. Server
/// aggregates over live (non-shadow) rows only; the trial split
/// reads the CT-02 snapshot so it is reconstructable forever.
/// Reads require either platform money key, re-checked here
/// (D-030), fail closed when actor/checker is absent. This
/// service changes nothing: readiness never enables charging,
/// and the flag/Live/go-live gates stay separate owner acts.
/// </summary>
public sealed class CommissionReportService : ICommissionReportService
{
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage =
        "The current user does not have permission to perform this subscription operation.";

    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly IFeatureFlagEvaluator? _flags;
    private readonly ITenantService? _tenants;
    private readonly CommissionRateResolver _resolver;

    public CommissionReportService(SubscriptionDbContext db,
        IHttpContextAccessor http, TimeProvider time,
        ISubscriptionPermissionChecker? permissions = null,
        IFeatureFlagEvaluator? flags = null,
        ITenantService? tenants = null)
    {
        _db = db;
        _http = http;
        _time = time;
        _permissions = permissions;
        _flags = flags;
        _tenants = tenants;
        _resolver = new CommissionRateResolver(db);
    }

    /// <summary>Tenant display name for dashboard/activation rows
    /// (fix cycle 1 P2): decoration only — a missing/throwing
    /// tenant read leaves the name null and the client shows the
    /// short id, never an invented label.</summary>
    private async Task<string?> TenantNameAsync(Guid tenantId,
        CancellationToken ct)
    {
        if (_tenants is null) return null;
        try
        {
            var result = await _tenants.GetAsync(tenantId, ct);
            return result.IsSuccess ? result.Value!.Name : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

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

    private async Task<SubscriptionResult<T>?> GuardReadAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return SubscriptionResult<T>.Fail(ForbiddenCode, ForbiddenMessage, 403);
        if (await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformManage, ct)
            || await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct))
            return null;
        return SubscriptionResult<T>.Fail(ForbiddenCode, ForbiddenMessage, 403);
    }

    // ------------------------------------------------------------------
    // Dashboard (CT-06)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<CommissionDashboardDto>>
        GetDashboardAsync(CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionDashboardDto>(ct) is { } denied)
            return denied;
        return SubscriptionResult<CommissionDashboardDto>.Success(
            await BuildDashboardAsync(ct));
    }

    public async Task<SubscriptionResult<string>> ExportDashboardCsvAsync(
        CancellationToken ct = default)
    {
        if (await GuardReadAsync<string>(ct) is { } denied) return denied;
        var d = await BuildDashboardAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine("section,key,trial,non_trial,total,count");
        Row(sb, "accrued", "all", d.AccruedTrial, d.AccruedNonTrial, d.AccruedTotal, null);
        Row(sb, "statemented", "all", d.StatementedTrial, d.StatementedNonTrial,
            d.StatementedTrial + d.StatementedNonTrial, d.StatementCount);
        Row(sb, "unstatemented", "all", d.UnstatementedTrial, d.UnstatementedNonTrial,
            d.UnstatementedTrial + d.UnstatementedNonTrial, null);
        Row(sb, "adjustments", "reversals", null, null, d.ReversalTotal, null);
        Row(sb, "adjustments", "manual_net", null, null, d.ManualAdjustmentNet, null);
        Row(sb, "invoices", "invoiced", null, null, d.InvoicedTotal, null);
        Row(sb, "invoices", "paid", null, null, d.PaidTotal, null);
        Row(sb, "invoices", "outstanding", null, null, d.OutstandingTotal, null);
        Row(sb, "invoices", "overdue", null, null, d.OverdueTotal, null);
        Row(sb, "exceptions", "open", null, null, null, d.OpenExceptionCount);
        foreach (var store in d.ByStore)
            Row(sb, "store",
                store.TenantName ?? store.TenantId.ToString("N"),
                store.AccruedTrial,
                store.AccruedNonTrial, store.AccruedTrial + store.AccruedNonTrial,
                store.OrderCount);
        foreach (var plan in d.ByPlan)
            Row(sb, "plan", plan.PlanName, plan.AccruedTrial, plan.AccruedNonTrial,
                plan.AccruedTrial + plan.AccruedNonTrial, plan.OrderCount);
        foreach (var period in d.ByPeriod)
            Row(sb, "period", period.Period, period.TrialGrossCommission,
                period.GrossCommission - period.TrialGrossCommission,
                period.PreCreditNet, period.StatementCount);
        return SubscriptionResult<string>.Success(sb.ToString());

        static void Row(StringBuilder sb, string section, string key,
            decimal? trial, decimal? nonTrial, decimal? total, int? count)
            => sb.AppendLine(string.Join(",",
                Csv(section), Csv(key), Money(trial), Money(nonTrial),
                Money(total), count?.ToString(CultureInfo.InvariantCulture) ?? ""));
        static string Money(decimal? value) => value is { } v
            ? v.ToString("0.00", CultureInfo.InvariantCulture) : "";
        // Fix cycle 1 P2: RFC4180 quoting incl. CR, plus
        // spreadsheet formula-injection defence — a shop/plan name
        // starting with = + - @ (or tab/CR) is prefixed with an
        // apostrophe so Excel/Sheets never executes it.
        static string Csv(string value)
        {
            var safe = value.Length > 0
                && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
                ? "'" + value : value;
            return safe.Contains(',') || safe.Contains('"')
                    || safe.Contains('\n') || safe.Contains('\r')
                ? "\"" + safe.Replace("\"", "\"\"") + "\"" : safe;
        }
    }

    private async Task<CommissionDashboardDto> BuildDashboardAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        var accruals = _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .Where(x => !x.IsShadow && x.Currency == "PKR");

        async Task<decimal> AccrualSum(
            System.Linq.Expressions.Expression<Func<Domain.CommissionAccrual, bool>> filter)
            => await CommissionMoneyAggregates.SumAsync(
                accruals.Where(filter), x => x.CommissionAmount, serverSide, ct);

        var accruedTrial = await AccrualSum(x => x.IsTrialAtCompletion);
        var accruedNonTrial = await AccrualSum(x => !x.IsTrialAtCompletion);
        var unstatementedTrial = await AccrualSum(
            x => x.IsTrialAtCompletion && x.StatementId == null);
        var unstatementedNonTrial = await AccrualSum(
            x => !x.IsTrialAtCompletion && x.StatementId == null);

        var statements = _db.CommissionStatements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Currency == "PKR");
        var statementedTrial = await CommissionMoneyAggregates.SumAsync(
            statements, x => x.TrialGrossCommission, serverSide, ct);
        var statementedNonTrial = await CommissionMoneyAggregates.SumAsync(
            statements, x => x.NonTrialGrossCommission, serverSide, ct);
        var statementCount = await statements.CountAsync(ct);

        var adjustments = _db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => !x.IsShadow && x.Currency == "PKR");
        var reversals = await CommissionMoneyAggregates.SumAsync(
            adjustments.Where(x => x.Kind == CommissionAdjustmentKinds.RefundReversal),
            x => x.Amount, serverSide, ct);
        var manualNet = await CommissionMoneyAggregates.SignedAdjustmentSumAsync(
            adjustments, kind => kind switch
            {
                CommissionAdjustmentKinds.ManualDebit => 1m,
                CommissionAdjustmentKinds.ManualCredit => -1m,
                _ => 0m,
            }, serverSide, ct);

        var invoices = _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Purpose == InvoicePurposes.Commission
                && x.Status != InvoiceStatus.Void
                && x.Status != InvoiceStatus.Draft);
        var invoiced = await CommissionMoneyAggregates.SumAsync(
            invoices, x => x.Total, serverSide, ct);
        var paid = await CommissionMoneyAggregates.SumAsync(
            invoices, x => x.Paid, serverSide, ct);
        var openInvoices = invoices.Where(x =>
            (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
            && x.Paid < x.Total);
        var outstanding = serverSide
            ? await openInvoices.SumAsync(x => x.Total - x.Paid, ct)
            : (await openInvoices.Select(x => new { x.Total, x.Paid }).ToListAsync(ct))
                .Sum(x => x.Total - x.Paid);
        var overdueQuery = openInvoices.Where(x =>
            x.Status == InvoiceStatus.Overdue || x.DueAtUtc < now);
        var overdue = serverSide
            ? await overdueQuery.SumAsync(x => x.Total - x.Paid, ct)
            : (await overdueQuery.Select(x => new { x.Total, x.Paid }).ToListAsync(ct))
                .Sum(x => x.Total - x.Paid);

        var overdueInvoiceCount = await overdueQuery.CountAsync(ct);
        var liveTenantCount = await _db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Mode == CommissionEnablementModes.Live
                && x.ToUtc == null)
            .Select(x => x.TenantId).Distinct().CountAsync(ct);
        var trialTenantCount = await _db.Subscriptions
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == SubscriptionStatus.Trialing)
            .Select(x => x.TenantId).Distinct().CountAsync(ct);
        var openExceptions = await _db.CommissionExceptions.IgnoreQueryFilters()
            .AsNoTracking().CountAsync(x => !x.IsShadow && x.Status == "Open", ct);
        var tenantCount = await accruals.Select(x => x.TenantId)
            .Distinct().CountAsync(ct);

        // By-store / by-plan from one grouped aggregate
        // (tenant × episode × trial), server-side on PG.
        List<(Guid TenantId, Guid? SubscriptionId, bool IsTrial,
            decimal Amount, int Count)> groups;
        if (serverSide)
        {
            groups = (await accruals
                .GroupBy(x => new { x.TenantId, x.SubscriptionId, x.IsTrialAtCompletion })
                .Select(g => new
                {
                    g.Key.TenantId, g.Key.SubscriptionId,
                    IsTrial = g.Key.IsTrialAtCompletion,
                    Amount = g.Sum(x => x.CommissionAmount),
                    Count = g.Count(),
                }).ToListAsync(ct))
                .Select(x => (x.TenantId, x.SubscriptionId, x.IsTrial,
                    x.Amount, x.Count)).ToList();
        }
        else
        {
            var projected = await accruals.Select(x => new
            {
                x.TenantId, x.SubscriptionId, x.IsTrialAtCompletion,
                x.CommissionAmount,
            }).ToListAsync(ct);
            groups = projected
                .GroupBy(x => new { x.TenantId, x.SubscriptionId, x.IsTrialAtCompletion })
                .Select(g => (g.Key.TenantId, g.Key.SubscriptionId,
                    g.Key.IsTrialAtCompletion, g.Sum(x => x.CommissionAmount),
                    g.Count())).ToList();
        }

        var outstandingByTenant = serverSide
            ? (await openInvoices.GroupBy(x => x.TenantId)
                .Select(g => new { TenantId = g.Key, Total = g.Sum(x => x.Total - x.Paid) })
                .ToListAsync(ct)).ToDictionary(x => x.TenantId, x => x.Total)
            : (await openInvoices.Select(x => new { x.TenantId, x.Total, x.Paid })
                    .ToListAsync(ct))
                .GroupBy(x => x.TenantId)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Total - x.Paid));

        var statementedByTenant = serverSide
            ? (await statements.GroupBy(x => x.TenantId)
                .Select(g => new
                {
                    TenantId = g.Key,
                    Total = g.Sum(x => x.TrialGrossCommission
                        + x.NonTrialGrossCommission),
                }).ToListAsync(ct))
                .ToDictionary(x => x.TenantId, x => x.Total)
            : (await statements.Select(x => new
                {
                    x.TenantId, x.TrialGrossCommission,
                    x.NonTrialGrossCommission,
                }).ToListAsync(ct))
                .GroupBy(x => x.TenantId)
                .ToDictionary(g => g.Key, g => g.Sum(x =>
                    x.TrialGrossCommission + x.NonTrialGrossCommission));
        var byStore = new List<CommissionDashboardStoreRowDto>();
        foreach (var g in groups.GroupBy(x => x.TenantId))
            byStore.Add(new CommissionDashboardStoreRowDto(
                g.Key, await TenantNameAsync(g.Key, ct),
                g.Where(x => x.IsTrial).Sum(x => x.Amount),
                g.Where(x => !x.IsTrial).Sum(x => x.Amount),
                outstandingByTenant.GetValueOrDefault(g.Key),
                g.Sum(x => x.Count),
                statementedByTenant.GetValueOrDefault(g.Key)));
        byStore = byStore
            .OrderByDescending(x => x.AccruedTrial + x.AccruedNonTrial)
            .ToList();

        var episodeIds = groups.Where(x => x.SubscriptionId is not null)
            .Select(x => x.SubscriptionId!.Value).Distinct().ToList();
        var planNames = episodeIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(x => episodeIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.PlanNameSnapshot, ct);
        var byPlan = groups
            .GroupBy(x => x.SubscriptionId is { } id
                && planNames.TryGetValue(id, out var name) ? name : "(no episode)")
            .Select(g => new CommissionDashboardPlanRowDto(
                g.Key,
                g.Where(x => x.IsTrial).Sum(x => x.Amount),
                g.Where(x => !x.IsTrial).Sum(x => x.Amount),
                g.Sum(x => x.Count)))
            .OrderByDescending(x => x.AccruedTrial + x.AccruedNonTrial)
            .ToList();

        List<CommissionDashboardPeriodRowDto> byPeriod;
        if (serverSide)
        {
            byPeriod = (await statements
                .GroupBy(x => new { x.PeriodEndUtc.Year, x.PeriodEndUtc.Month })
                .Select(g => new
                {
                    g.Key.Year, g.Key.Month,
                    Gross = g.Sum(x => x.GrossCommission),
                    Trial = g.Sum(x => x.TrialGrossCommission),
                    Net = g.Sum(x => x.PreCreditNetAmount),
                    Count = g.Count(),
                }).ToListAsync(ct))
                .Select(x => new CommissionDashboardPeriodRowDto(
                    $"{x.Year:D4}-{x.Month:D2}", x.Gross, x.Trial, x.Net, x.Count,
                    x.Gross - x.Trial))
                .OrderBy(x => x.Period).ToList();
        }
        else
        {
            var projected = await statements.Select(x => new
            {
                x.PeriodEndUtc, x.GrossCommission, x.TrialGrossCommission,
                x.PreCreditNetAmount,
            }).ToListAsync(ct);
            byPeriod = projected
                .GroupBy(x => $"{x.PeriodEndUtc.Year:D4}-{x.PeriodEndUtc.Month:D2}")
                .Select(g => new CommissionDashboardPeriodRowDto(
                    g.Key, g.Sum(x => x.GrossCommission),
                    g.Sum(x => x.TrialGrossCommission),
                    g.Sum(x => x.PreCreditNetAmount), g.Count(),
                    g.Sum(x => x.GrossCommission)
                        - g.Sum(x => x.TrialGrossCommission)))
                .OrderBy(x => x.Period).ToList();
        }

        return new CommissionDashboardDto(
            "PKR", accruedTrial, accruedNonTrial, accruedTrial + accruedNonTrial,
            statementedTrial, statementedNonTrial,
            unstatementedTrial, unstatementedNonTrial,
            reversals, manualNet, invoiced, paid, outstanding, overdue,
            openExceptions, statementCount, tenantCount,
            byStore, byPlan, byPeriod,
            GeneratedAtUtc: now,
            OverdueInvoiceCount: overdueInvoiceCount,
            LiveTenantCount: liveTenantCount,
            TrialTenantCount: trialTenantCount);
    }

    // ------------------------------------------------------------------
    // Trial-start activation readiness (CT-04)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<CommissionTrialActivationDto>>
        GetTrialActivationAsync(CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionTrialActivationDto>(ct) is { } denied)
            return denied;
        var now = _time.GetUtcNow().UtcDateTime;
        var episodes = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == SubscriptionStatus.Trialing
                || x.Status == SubscriptionStatus.Pending)
            .ToListAsync(ct);
        // Latest episode per tenant only.
        var latest = episodes.GroupBy(x => x.TenantId)
            .Select(g => CommissionStatementCore.LatestEpisode(g.ToList())!)
            .OrderBy(x => x.TrialEndsAtUtc ?? x.StartsAtUtc)
            .Take(500).ToList();

        var rows = new List<CommissionTrialActivationRowDto>();
        var flagOnForAny = false;
        foreach (var episode in latest)
        {
            var resolution = await _resolver.ResolveAsync(
                episode.TenantId, branchId: null, episode.PlanVersionId, now, ct);
            var openInterval = await _db.CommissionEnablements.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => x.TenantId == episode.TenantId && x.ToUtc == null)
                .OrderByDescending(x => x.FromUtc)
                .FirstOrDefaultAsync(ct);
            var mode = openInterval?.Mode ?? CommissionEnablementModes.None;
            // Fix cycle 1 P1-2: branch special rates + consent
            // bound to rate/source/branch set shown now. A stale
            // acknowledgement (rate changed, missing -> set) reads
            // NoConsent here exactly as the merchant is re-asked.
            var branchRateRows = await _db.CommissionRates
                .IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Scope == CommissionRateScope.Branch
                    && x.TenantId == episode.TenantId && x.BranchId != null
                    && x.CancelledAtUtc == null
                    && x.EffectiveFromUtc <= now
                    && (x.EffectiveToUtc == null || x.EffectiveToUtc > now))
                .OrderByDescending(x => x.EffectiveFromUtc)
                .Select(x => new { x.BranchId, x.RatePercent })
                .ToListAsync(ct);
            var branchRates = branchRateRows
                .GroupBy(x => x.BranchId!.Value)
                .Select(g => (BranchId: g.Key,
                    RatePercent: g.First().RatePercent))
                .OrderBy(x => x.BranchId).ToList();
            var source = resolution is null ? "Missing"
                : resolution.Source == "PlanVersion" ? "Plan"
                : resolution.Source;
            var consents = await _db.CommissionDisclosures
                .IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == episode.TenantId)
                .ToListAsync(ct);
            var consent = consents.Any(x =>
                CommissionTrialSnapshot.ConsentMatches(
                    x, resolution?.RatePercent, source,
                    CommissionTrialSnapshot.BranchRatesSnapshot(branchRates)));
            var flagOn = await FlagOnAsync(episode.TenantId, ct);
            flagOnForAny |= flagOn;

            var blockers = new List<string>();
            if (resolution is null) blockers.Add("MissingRate");
            if (!consent) blockers.Add("NoConsent");
            if (mode != CommissionEnablementModes.Live)
                blockers.Add("NotLiveEnabled");
            if (!flagOn) blockers.Add("FlagOff");

            rows.Add(new CommissionTrialActivationRowDto(
                episode.TenantId,
                await TenantNameAsync(episode.TenantId, ct), episode.Id,
                episode.Status.ToString(),
                episode.TrialEndedAtUtc ?? episode.TrialEndsAtUtc,
                resolution?.RatePercent, source,
                mode, consent, blockers,
                // Ready = no blockers at all; DisclosureReady is
                // the narrower rate + bound-consent leg.
                Ready: blockers.Count == 0,
                PlanName: episode.PlanNameSnapshot,
                TrialStartedAtUtc: episode.TrialStartedAtUtc,
                BranchRates: branchRates.Select(x =>
                    new CommissionBranchRateDto(x.BranchId, null,
                        x.RatePercent)).ToList(),
                DisclosureReady: resolution is not null && consent));
        }

        return SubscriptionResult<CommissionTrialActivationDto>.Success(
            new CommissionTrialActivationDto(
                rows,
                rows.Count(x => x.Blockers.Contains("MissingRate")),
                rows.Count(x => x.Ready),
                flagOnForAny,
                GeneratedAtUtc: now,
                DisclosureReadyCount: rows.Count(x => x.DisclosureReady)));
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
}
