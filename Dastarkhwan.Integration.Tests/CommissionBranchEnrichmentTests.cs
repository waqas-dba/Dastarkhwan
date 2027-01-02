using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Integration.Membership;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// BILL-11 branch-name enrichment + branch directory:
/// enrichment is decoration — a throwing branch-facts reader
/// degrades tenant detail / tenant accruals / platform
/// statement-detail band names to null and the money read
/// still succeeds (never a 500); a deleted branch reads null;
/// a working reader stamps names. The branch directory
/// (commission-only branch-by-branch rates) returns id + name
/// only, null name when facts cannot resolve it, and throws
/// (service maps to 503) when the scope reader leg is absent
/// instead of answering an empty list.
/// </summary>
public sealed class CommissionBranchEnrichmentTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid BranchId = Guid.NewGuid();
    private static readonly DateTime T0 =
        new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private static TenantCommissionStatementDetailDto TenantDetail() => new(
        new TenantCommissionStatementDto(
            Guid.NewGuid(), "Canonical", T0.AddDays(-30), T0, "PKR",
            90m, 0m, 0m, 90m, 0m, 0m, 0m, 90m, 3, 0, 0, T0,
            null, null, null, null, null, 0m, "Issued"),
        new[]
        {
            new TenantCommissionStatementBandDto(
                BranchId, null, 3m, "Plan", 3000m, 3, 90m),
        },
        Array.Empty<TenantCommissionAdjustmentDto>());

    private static CommissionStatementDetailDto PlatformDetail() => new(
        new CommissionStatementDto(
            Guid.NewGuid(), TenantId, Guid.NewGuid(), "Canonical", null,
            "commission:seed", T0.AddDays(-30), T0, "PKR",
            90m, 0m, 0m, 90m, 0m, 0m, 0m, 90m, 3, 0, 0,
            "Issued", "Issued", null, null, T0, null),
        new[]
        {
            new CommissionStatementBandDto(
                BranchId, 3m, "PlanVersion", 3000m, 3, 90m),
        },
        Array.Empty<CommissionAdjustmentDto>());

    [Fact]
    public async Task ThrowingReader_DegradesToNullNames_NeverFailsRead()
    {
        var tenant = new FakeTenant(TenantId);
        var throwing = new ThrowingBranchFactsReader();

        var detail = await CommissionBranchNameEnricher
            .EnrichTenantStatementDetailAsync(
                SubscriptionResult<TenantCommissionStatementDetailDto>
                    .Success(TenantDetail()),
                throwing, tenant);
        Assert.True(detail.IsSuccess);
        Assert.Null(detail.Value!.BranchBands[0].BranchName);
        Assert.Equal(90m, detail.Value.BranchBands[0].CommissionAmount);

        var page = await CommissionBranchNameEnricher
            .EnrichTenantAccrualPageAsync(
                SubscriptionResult<
                    TenantCommissionAccrualPageDto>.Success(
                    new TenantCommissionAccrualPageDto(
                        new[]
                        {
                            new TenantCommissionAccrualDto(
                                Guid.NewGuid(), Guid.NewGuid(), "DK-1",
                                BranchId, null, "Storefront", T0,
                                1000m, 3m, "Plan", 30m, null),
                        }, 1, 20, 1, 1000m, 30m,
                        Array.Empty<TenantCommissionFilterCountDto>(),
                        new[]
                        {
                            new TenantCommissionFilterCountDto(
                                BranchId.ToString(), 1, BranchId),
                        })),
                throwing, tenant);
        Assert.True(page.IsSuccess);
        Assert.Null(page.Value!.Items[0].BranchName);

        var platform = await CommissionBranchNameEnricher
            .EnrichPlatformStatementDetailAsync(PlatformDetail(), throwing);
        Assert.Null(platform.BranchBands[0].BranchName);
        Assert.Equal(90m, platform.BranchBands[0].CommissionAmount);
    }

    [Fact]
    public async Task WorkingReader_StampsNames_DeletedBranchNull()
    {
        var tenant = new FakeTenant(TenantId);
        var reader = new FakeBranchFactsReader(
            new Dictionary<Guid, string> { [BranchId] = "Main Branch" });

        var detail = await CommissionBranchNameEnricher
            .EnrichTenantStatementDetailAsync(
                SubscriptionResult<TenantCommissionStatementDetailDto>
                    .Success(TenantDetail()),
                reader, tenant);
        Assert.Equal("Main Branch", detail.Value!.BranchBands[0].BranchName);
        Assert.Equal(TenantId, reader.LastTenantId);

        var platform = await CommissionBranchNameEnricher
            .EnrichPlatformStatementDetailAsync(PlatformDetail(), reader);
        Assert.Equal("Main Branch", platform.BranchBands[0].BranchName);

        // Deleted branch: facts read returns nothing for the id.
        var deleted = await CommissionBranchNameEnricher
            .EnrichPlatformStatementDetailAsync(
                PlatformDetail(),
                new FakeBranchFactsReader(new Dictionary<Guid, string>()));
        Assert.Null(deleted.BranchBands[0].BranchName);
    }

    [Fact]
    public async Task BranchDirectory_IdAndNameOnly_NullNameWhenUnresolved()
    {
        var otherBranch = Guid.NewGuid();
        var directory = new CommissionScopeDirectory(
            branches: new FakeBranchScopeReader(
                new[] { BranchId, otherBranch }),
            branchFacts: new FakeBranchFactsReader(
                new Dictionary<Guid, string> { [BranchId] = "Main Branch" }));

        var branches = await directory.ListBranchesAsync(TenantId);
        Assert.Equal(2, branches.Count);
        Assert.Equal("Main Branch",
            branches.Single(x => x.BranchId == BranchId).Name);
        Assert.Null(branches.Single(x => x.BranchId == otherBranch).Name);

        // Missing scope leg throws (service maps to 503), never
        // an empty list dressed as "no branches".
        var broken = new CommissionScopeDirectory();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => broken.ListBranchesAsync(TenantId));
    }

    // Fix cycle 2: trial-activation branch rates carry names
    // resolved inside each row's own tenant; a throwing reader
    // degrades to null, never fails the readiness read.
    [Fact]
    public async Task TrialActivation_BranchNamesEnrichedPerRowTenant()
    {
        var activation = new CommissionTrialActivationDto(
            new[]
            {
                new CommissionTrialActivationRowDto(
                    TenantId, null, Guid.NewGuid(), "Trialing", T0,
                    null, "Missing", "None", false,
                    new[] { "MissingRate" }, false,
                    BranchRates: new[]
                    {
                        new CommissionBranchRateDto(BranchId, null, 5m),
                    }),
            },
            MissingRateCount: 1, ReadyCount: 0, FlagOnForAny: false,
            GeneratedAtUtc: T0);

        var reader = new FakeBranchFactsReader(
            new Dictionary<Guid, string> { [BranchId] = "Main Branch" });
        var enriched = await CommissionBranchNameEnricher
            .EnrichTrialActivationAsync(
                SubscriptionResult<CommissionTrialActivationDto>
                    .Success(activation), reader);
        Assert.True(enriched.IsSuccess);
        Assert.Equal("Main Branch",
            enriched.Value!.Rows[0].BranchRates![0].BranchName);
        Assert.Equal(TenantId, reader.LastTenantId);

        var degraded = await CommissionBranchNameEnricher
            .EnrichTrialActivationAsync(
                SubscriptionResult<CommissionTrialActivationDto>
                    .Success(activation),
                new ThrowingBranchFactsReader());
        Assert.True(degraded.IsSuccess);
        Assert.Null(degraded.Value!.Rows[0].BranchRates![0].BranchName);
        Assert.Equal(5m, degraded.Value.Rows[0].BranchRates![0].RatePercent);
    }

    private sealed class FakeTenant(Guid id) : ICurrentTenant
    {
        public bool IsResolved => true;
        public Guid? Id => id;
        public Guid RequiredId => id;
        public IDisposable Change(Guid? tenantId) => new Noop();
        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class ThrowingBranchFactsReader : IStoreBranchFactsReader
    {
        public Task<StoreBranchFactsDto?> GetBranchFactsAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => throw new InvalidOperationException("store down");
        public Task<IReadOnlyList<StoreBranchFactsDto>> GetBranchFactsAsync(
            Guid tenantId, IReadOnlyList<Guid> branchIds,
            CancellationToken ct = default)
            => throw new InvalidOperationException("store down");
    }

    private sealed class FakeBranchFactsReader(
        IReadOnlyDictionary<Guid, string> names) : IStoreBranchFactsReader
    {
        public Guid? LastTenantId { get; private set; }

        public Task<StoreBranchFactsDto?> GetBranchFactsAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(names.TryGetValue(branchId, out var name)
                ? Facts(branchId, name)
                : null);

        public Task<IReadOnlyList<StoreBranchFactsDto>> GetBranchFactsAsync(
            Guid tenantId, IReadOnlyList<Guid> branchIds,
            CancellationToken ct = default)
        {
            LastTenantId = tenantId;
            return Task.FromResult<IReadOnlyList<StoreBranchFactsDto>>(
                branchIds
                    .Where(names.ContainsKey)
                    .Select(id => Facts(id, names[id]))
                    .ToList());
        }

        private static StoreBranchFactsDto Facts(Guid branchId, string name)
            => new(branchId, name, null, null, false, false);
    }

    private sealed class FakeBranchScopeReader(
        IReadOnlyList<Guid> branchIds) : IStoreBranchScopeReader
    {
        public Task<StoreBranchScopeDto?> GetBranchScopeAsync(
            Guid branchId, CancellationToken ct = default)
            => Task.FromResult<StoreBranchScopeDto?>(
                branchIds.Contains(branchId)
                    ? new StoreBranchScopeDto(
                        branchId, TenantId, StoreBranchStatus.Active)
                    : null);

        public Task<IReadOnlyList<Guid>> ListBranchIdsAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(branchIds);
    }
}
