using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Branch delivery settings (D-118, F1/F4): the dedicated operation that
/// writes the branch's flat delivery fee and service-area radius
/// (STR-SEC-008) — fresh store.manage guard, store-scoped branch resolution
/// (foreign ≡ missing), validation bounds (the D-100 money rule for the
/// fee, a positive ≤ 2dp radius), the Closed-branch freeze, the no-change
/// shortcut, and one audit row per actual change. Same harness shape as
/// StoreChannelServiceTests (TestDb, D-062).
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class StoreDeliverySettingsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreDeliverySettingsTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;

    /// <summary>One accessor per test instance — see TestHttpContextAccessor
    /// for why a fresh real accessor per call loses the actor (D-093).</summary>
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    /// <summary>Registers a tenant and creates its store with one branch.
    /// The ambient tenant is left on the new tenant.</summary>
    private async Task<StoreBranchDto> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return branch.Value!;
    }

    private async Task<int> AuditCountAsync(Guid branchId)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == "branch.delivery_settings_updated");

    [Fact]
    public async Task Setting_the_fee_and_radius_succeeds_persists_and_audits_once()
    {
        var branch = await SetupAsync();
        Assert.Equal(0m, branch.DeliveryFeeAmount); // not configured charges nothing
        Assert.Null(branch.DeliveryRadiusKm);       // and restricts nothing

        var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(DeliveryFeeAmount: 150m, DeliveryRadiusKm: 5.5m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(150m, result.Value!.DeliveryFeeAmount);
        Assert.Equal(5.5m, result.Value.DeliveryRadiusKm);

        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.Equal(150m, reread.Value!.DeliveryFeeAmount); // persisted, not just echoed
        Assert.Equal(5.5m, reread.Value.DeliveryRadiusKm);
        Assert.Equal(1, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_no_change_request_succeeds_without_a_save_or_audit_row()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, 5.5m))).IsSuccess);

        var again = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, 5.5m));

        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(1, await AuditCountAsync(branch.Id)); // still exactly one
    }

    [Fact]
    public async Task The_radius_can_be_cleared_back_to_unrestricted()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, 5.5m))).IsSuccess);

        var cleared = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null));

        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.DeliveryRadiusKm);
        Assert.Equal(150m, cleared.Value.DeliveryFeeAmount);
    }

    [Fact]
    public async Task A_negative_or_three_decimal_fee_is_a_validation_failure()
    {
        var branch = await SetupAsync();

        var negative = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(-1m, null));
        Assert.False(negative.IsSuccess);
        Assert.Equal("store.validation", negative.Failure!.Code);
        Assert.Equal(400, negative.Failure.HttpStatus);

        // Reject, never round (D-100): 10.005 is not silently 10.01 or 10.00.
        var threeDp = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(10.005m, null));
        Assert.False(threeDp.IsSuccess);
        Assert.Equal("store.validation", threeDp.Failure!.Code);

        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_non_positive_or_three_decimal_radius_is_a_validation_failure()
    {
        var branch = await SetupAsync();

        foreach (var radius in new[] { 0m, -3m, 5.555m })
        {
            var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
                new UpdateBranchDeliverySettingsRequest(0m, radius));
            Assert.False(result.IsSuccess, $"radius {radius} should fail");
            Assert.Equal("store.validation", result.Failure!.Code);
        }
        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_radius_of_twenty_thousand_is_accepted_but_above_it_is_a_validation_failure()
    {
        var branch = await SetupAsync();

        var accepted = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(0m, 20000m));
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
        Assert.Equal(20000m, accepted.Value!.DeliveryRadiusKm);

        var over = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(0m, 20000.01m));
        Assert.False(over.IsSuccess);
        Assert.Equal("store.validation", over.Failure!.Code);

        // The rejected value was not saved: the accepted radius stands.
        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.Equal(20000m, reread.Value!.DeliveryRadiusKm);
        Assert.Equal(1, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_closed_branch_freezes_its_delivery_settings()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task An_unknown_branch_is_not_found()
    {
        await SetupAsync();

        var result = await Service().UpdateBranchDeliverySettingsAsync(Guid.NewGuid(),
            new UpdateBranchDeliverySettingsRequest(150m, null));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Without_fresh_store_manage_the_operation_is_forbidden()
    {
        var branch = await SetupAsync();
        // The standard check would pass; the FRESH check is what a write
        // uses, and it does not hold store.manage.
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.View);
        checker.FreshAllowed.Add(StorePermissionNames.View);

        var result = await Service(checker).UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
    }

    [Fact]
    public async Task The_ordering_settings_reader_composes_branch_fee_with_the_store_tax_rate()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().UpdateStoreTaxAsync(new UpdateStoreTaxRequest(16m))).IsSuccess);
        Assert.True((await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, 5.5m))).IsSuccess);
        Assert.True((await Service().UpdateBranchLocationAsync(branch.Id,
            new UpdateBranchLocationRequest(24.86m, 67.0m))).IsSuccess);

        var reader = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var settings = await reader.GetBranchOrderingSettingsAsync(_tenant.Id!.Value, branch.Id);

        Assert.NotNull(settings);
        Assert.Equal(branch.Id, settings!.BranchId);
        Assert.Equal(150m, settings.DeliveryFeeAmount);
        Assert.Equal(16m, settings.TaxRatePercent); // resolved from the parent store
        Assert.Equal(5.5m, settings.DeliveryRadiusKm);
        Assert.Equal(24.86m, settings.Latitude);
        Assert.Equal(67.0m, settings.Longitude);

        // A branch of another tenant — or no tenant at all — answers null.
        Assert.Null(await reader.GetBranchOrderingSettingsAsync(Guid.NewGuid(), branch.Id));
        Assert.Null(await reader.GetBranchOrderingSettingsAsync(_tenant.Id.Value, Guid.NewGuid()));
    }
}
