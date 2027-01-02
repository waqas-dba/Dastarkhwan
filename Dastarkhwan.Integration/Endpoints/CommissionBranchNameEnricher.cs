using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// BILL-08/BILL-11 branch-name composition for commission
/// reads: stamps branch names onto tenant statement bands,
/// tenant accrual proof rows and platform statement-detail
/// bands from Store facts (one batch read for the distinct
/// branch ids, the owning tenant only). Enrichment is
/// decoration, never the read itself: a throwing/unavailable
/// branch-facts reader degrades every name to null (the
/// client shows a plain fallback) instead of failing the
/// whole statement/accrual read with a 500, and a deleted or
/// foreign branch simply has no name. Cancellation still
/// propagates. Failures of the underlying commission result
/// pass through untouched.
/// </summary>
public static class CommissionBranchNameEnricher
{
    public static async Task<SubscriptionResult<
        TenantCommissionStatementDetailDto>> EnrichTenantStatementDetailAsync(
        SubscriptionResult<TenantCommissionStatementDetailDto> result,
        IStoreBranchFactsReader branchFacts, ICurrentTenant tenant,
        CancellationToken ct = default)
    {
        if (!result.IsSuccess || result.Value is null
            || result.Value.BranchBands.Count == 0
            || !tenant.IsResolved || tenant.Id is not { } tenantId)
            return result;
        var names = await BranchNamesAsync(branchFacts, tenantId,
            result.Value.BranchBands.Select(x => x.BranchId), ct);
        return SubscriptionResult<TenantCommissionStatementDetailDto>
            .Success(result.Value with
            {
                BranchBands = result.Value.BranchBands
                    .Select(band => band with
                    {
                        BranchName = names.GetValueOrDefault(band.BranchId)
                    }).ToList()
            });
    }

    public static async Task<SubscriptionResult<
        TenantCommissionAccrualPageDto>> EnrichTenantAccrualPageAsync(
        SubscriptionResult<TenantCommissionAccrualPageDto> result,
        IStoreBranchFactsReader branchFacts, ICurrentTenant tenant,
        CancellationToken ct = default)
    {
        if (!result.IsSuccess || result.Value is null
            || !tenant.IsResolved || tenant.Id is not { } tenantId)
            return result;
        var names = await BranchNamesAsync(branchFacts, tenantId,
            result.Value.Items.Select(x => x.BranchId)
                .Concat(result.Value.BranchCounts
                    .Where(x => x.BranchId is not null)
                    .Select(x => x.BranchId!.Value)), ct);
        return SubscriptionResult<
            TenantCommissionAccrualPageDto>.Success(
            result.Value with
            {
                Items = result.Value.Items.Select(row => row with
                {
                    BranchName = names.GetValueOrDefault(row.BranchId)
                }).ToList(),
                BranchCounts = result.Value.BranchCounts.Select(row =>
                    row.BranchId is { } branchId
                        ? row with
                        {
                            BranchName = names.GetValueOrDefault(branchId)
                        }
                        : row).ToList()
            });
    }

    /// <summary>Branch names on the summary's current-period
    /// by-branch breakdown, same decoration rule.</summary>
    public static async Task<SubscriptionResult<
        TenantCommissionSummaryDto>> EnrichTenantSummaryAsync(
        SubscriptionResult<TenantCommissionSummaryDto> result,
        IStoreBranchFactsReader branchFacts, ICurrentTenant tenant,
        CancellationToken ct = default)
    {
        if (!result.IsSuccess || result.Value?.BranchBreakdown
                is not { Count: > 0 } breakdown
            || !tenant.IsResolved || tenant.Id is not { } tenantId)
            return result;
        var names = await BranchNamesAsync(branchFacts, tenantId,
            breakdown.Select(x => x.BranchId), ct);
        return SubscriptionResult<TenantCommissionSummaryDto>.Success(
            result.Value with
            {
                BranchBreakdown = breakdown.Select(row => row with
                {
                    BranchName = names.GetValueOrDefault(row.BranchId)
                }).ToList()
            });
    }

    /// <summary>BILL-11 platform statement detail (#14): bands
    /// carry branch names resolved inside the statement's own
    /// tenant; degraded/deleted branches read null.</summary>
    public static async Task<CommissionStatementDetailDto>
        EnrichPlatformStatementDetailAsync(
            CommissionStatementDetailDto detail,
            IStoreBranchFactsReader branchFacts,
            CancellationToken ct = default)
    {
        if (detail.BranchBands.Count == 0) return detail;
        var names = await BranchNamesAsync(branchFacts,
            detail.Statement.TenantId,
            detail.BranchBands.Select(x => x.BranchId), ct);
        return detail with
        {
            BranchBands = detail.BranchBands
                .Select(band => band with
                {
                    BranchName = names.GetValueOrDefault(band.BranchId)
                }).ToList()
        };
    }

    /// <summary>Fix cycle 1 P1-2: branch names on the merchant
    /// disclosure's branch special rates, same decoration rule.</summary>
    public static async Task<SubscriptionResult<
        TenantCommissionDisclosureDto>> EnrichDisclosureAsync(
        SubscriptionResult<TenantCommissionDisclosureDto> result,
        IStoreBranchFactsReader branchFacts, ICurrentTenant tenant,
        CancellationToken ct = default)
    {
        if (!result.IsSuccess || result.Value is null
            || result.Value.BranchRates is not { Count: > 0 }
            || !tenant.IsResolved || tenant.Id is not { } tenantId)
            return result;
        var names = await BranchNamesAsync(branchFacts, tenantId,
            result.Value.BranchRates.Select(x => x.BranchId), ct);
        return SubscriptionResult<TenantCommissionDisclosureDto>.Success(
            result.Value with
            {
                BranchRates = result.Value.BranchRates
                    .Select(x => x with
                    {
                        BranchName = names.GetValueOrDefault(x.BranchId)
                    }).ToList()
            });
    }

    /// <summary>Fix cycle 2: branch names on the platform
    /// trial-activation rows' branch special rates. Each row's
    /// names resolve inside that row's own tenant (the list spans
    /// tenants); same decoration rule — a throwing reader degrades
    /// names to null, never fails the readiness read. Before this,
    /// activation BranchName was always null on the wire while the
    /// FE fixture showed a name the BE never sent.</summary>
    public static async Task<SubscriptionResult<
        CommissionTrialActivationDto>> EnrichTrialActivationAsync(
        SubscriptionResult<CommissionTrialActivationDto> result,
        IStoreBranchFactsReader branchFacts,
        CancellationToken ct = default)
    {
        if (!result.IsSuccess || result.Value is null
            || result.Value.Rows.All(
                r => r.BranchRates is not { Count: > 0 }))
            return result;
        var rows = new List<CommissionTrialActivationRowDto>();
        foreach (var row in result.Value.Rows)
        {
            if (row.BranchRates is not { Count: > 0 })
            {
                rows.Add(row);
                continue;
            }
            var names = await BranchNamesAsync(branchFacts, row.TenantId,
                row.BranchRates.Select(x => x.BranchId), ct);
            rows.Add(row with
            {
                BranchRates = row.BranchRates
                    .Select(x => x with
                    {
                        BranchName = names.GetValueOrDefault(x.BranchId)
                    }).ToList()
            });
        }
        return SubscriptionResult<CommissionTrialActivationDto>.Success(
            result.Value with { Rows = rows });
    }

    private static async Task<Dictionary<Guid, string>> BranchNamesAsync(
        IStoreBranchFactsReader branchFacts, Guid tenantId,
        IEnumerable<Guid> branchIds, CancellationToken ct)
    {
        var ids = branchIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, string>();
        try
        {
            var facts = await branchFacts.GetBranchFactsAsync(
                tenantId, ids, ct);
            return facts.ToDictionary(x => x.BranchId, x => x.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Decoration must never 500 the money read.
            return new Dictionary<Guid, string>();
        }
    }
}
