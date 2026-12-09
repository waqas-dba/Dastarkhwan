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
/// Store discount-approval threshold (D-124, B-03): the dedicated operation
/// that writes the store-wide percentage above which an order discount
/// needs discounts.approve at placement (STR-SEC-008) — fresh store.manage
/// guard, nullable semantics (null = no approval tier, the default),
/// validation bounds (0–100, ≤ 2dp, reject-never-round), the no-change
/// shortcut, one audit row per actual change, and composition through the
/// ordering-settings reader Orders consumes. Same harness shape as
/// StoreDeliverySettingsTests (TestDb, D-062).
/// </summary>
public sealed class StoreDiscountThresholdTests : IDisposable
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

    public StoreDiscountThresholdTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;

    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    /// <summary>Registers a tenant and creates its store. The ambient
    /// tenant is left on the new tenant.</summary>
    private async Task<StoreDto> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        return store.Value!;
    }

    private async Task<int> AuditCountAsync()
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.Operation == "store.discount_threshold_updated");

    [Fact]
    public async Task The_threshold_defaults_to_null_and_setting_it_persists_and_audits_once()
    {
        var store = await SetupAsync();
        Assert.Null(store.DiscountApprovalThresholdPercent); // no tier by default

        var result = await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(20m));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(20m, result.Value!.DiscountApprovalThresholdPercent);

        var reread = await Service().GetCurrentStoreAsync();
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.Equal(20m, reread.Value!.DiscountApprovalThresholdPercent); // persisted
        Assert.Equal(1, await AuditCountAsync());
    }

    [Fact]
    public async Task Clearing_the_threshold_with_null_restores_the_no_tier_default()
    {
        await SetupAsync();
        Assert.True((await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(20m))).IsSuccess);

        var cleared = await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.DiscountApprovalThresholdPercent);
        Assert.Equal(2, await AuditCountAsync()); // set + clear are two changes
    }

    [Fact]
    public async Task A_no_change_request_succeeds_without_a_save_or_audit_row()
    {
        await SetupAsync();
        // Null over the default null is no change at all.
        var noop = await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(null));
        Assert.True(noop.IsSuccess, noop.Failure?.Message);
        Assert.Equal(0, await AuditCountAsync());

        Assert.True((await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(15m))).IsSuccess);
        var again = await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(15m));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(1, await AuditCountAsync()); // still exactly one
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100.01)]
    [InlineData(10.005)] // more than two decimal places: rejected, never rounded
    public async Task Out_of_range_or_over_precise_thresholds_are_validation_failures(decimal value)
    {
        await SetupAsync();
        var result = await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(value));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
        Assert.Equal(0, await AuditCountAsync());
        Assert.Null((await Service().GetCurrentStoreAsync()).Value!.DiscountApprovalThresholdPercent);
    }

    [Fact]
    public async Task The_boundary_values_zero_and_one_hundred_are_accepted()
    {
        await SetupAsync();
        Assert.True((await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(100m))).IsSuccess);
        Assert.True((await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(0m))).IsSuccess);
    }

    [Fact]
    public async Task Without_fresh_store_manage_the_operation_is_forbidden()
    {
        await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.View);
        checker.FreshAllowed.Add(StorePermissionNames.View);

        var result = await Service(checker).UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(20m));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
    }

    [Fact]
    public async Task The_ordering_settings_reader_composes_the_threshold_from_the_parent_store()
    {
        var store = await SetupAsync();
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        Assert.True((await Service().UpdateStoreDiscountThresholdAsync(
            new UpdateStoreDiscountThresholdRequest(25m))).IsSuccess);
        _ = store;

        var reader = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var settings = await reader.GetBranchOrderingSettingsAsync(_tenant.Id!.Value, branch.Value!.Id);
        Assert.NotNull(settings);
        Assert.Equal(25m, settings!.DiscountApprovalThresholdPercent); // resolved from the parent store

        Assert.Null(await reader.GetBranchOrderingSettingsAsync(Guid.NewGuid(), branch.Value.Id));
    }
}
