using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Store service-charge rate (D-133, A-05): the dedicated operation that
/// writes the store-wide percentage Orders snapshot at placement
/// (STR-SEC-008) — a structural twin of the tax operation (D-118): fresh
/// store.manage guard, T-3, validation bounds (0–100, ≤ 2dp,
/// reject-never-round), the no-change shortcut, one audit row per actual
/// change, and composition through the ordering-settings reader Orders
/// consumes (the SAME store probe that reads the tax rate). Same harness
/// shape as StoreDiscountThresholdTests (TestDb, D-062).
/// </summary>
public sealed class StoreServiceChargeTests : IDisposable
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

    public StoreServiceChargeTests()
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
            .CountAsync(x => x.Operation == "store.service_charge_updated");

    [Fact]
    public async Task Setting_the_rate_persists_and_audits_once()
    {
        var store = await SetupAsync();
        Assert.Equal(0m, store.ServiceChargeRatePercent); // not configured charges nothing

        var result = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(5m));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(5m, result.Value!.ServiceChargeRatePercent);

        var reread = await Service().GetCurrentStoreAsync();
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.Equal(5m, reread.Value!.ServiceChargeRatePercent); // persisted, not just echoed
        Assert.Equal(1, await AuditCountAsync());
    }

    [Fact]
    public async Task Setting_zero_from_a_configured_rate_is_a_real_audited_change()
    {
        await SetupAsync();
        Assert.True((await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(5m))).IsSuccess);

        var cleared = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(0m));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Equal(0m, cleared.Value!.ServiceChargeRatePercent);
        Assert.Equal(2, await AuditCountAsync()); // set + clear-to-zero are two changes
    }

    [Fact]
    public async Task The_boundary_value_one_hundred_is_accepted()
    {
        await SetupAsync();
        var result = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(100m));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(100m, result.Value!.ServiceChargeRatePercent);
    }

    [Theory]
    [InlineData(100.01)]
    [InlineData(-0.01)]
    [InlineData(5.005)] // more than two decimal places: rejected, never rounded
    public async Task Out_of_range_or_over_precise_rates_are_validation_failures(decimal value)
    {
        await SetupAsync();
        var result = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(value));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
        Assert.Equal(0, await AuditCountAsync());
        Assert.Equal(0m, (await Service().GetCurrentStoreAsync()).Value!.ServiceChargeRatePercent);
    }

    [Fact]
    public async Task A_no_change_request_succeeds_without_a_save_or_audit_row()
    {
        await SetupAsync();
        // Zero over the default zero is no change at all.
        var noop = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(0m));
        Assert.True(noop.IsSuccess, noop.Failure?.Message);
        Assert.Equal(0, await AuditCountAsync());

        Assert.True((await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(7.5m))).IsSuccess);
        var again = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(7.5m));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(1, await AuditCountAsync()); // still exactly one
    }

    [Fact]
    public async Task Without_fresh_store_manage_the_operation_is_forbidden()
    {
        await SetupAsync();
        var checker = new FakeStorePermissionChecker(allowAll: false, StorePermissionNames.View);
        checker.FreshAllowed.Add(StorePermissionNames.View);

        var result = await Service(checker).UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(5m));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
        Assert.Equal(0m, (await Service().GetCurrentStoreAsync()).Value!.ServiceChargeRatePercent);
    }

    [Fact]
    public async Task A_suspended_tenant_is_blocked_by_the_T3_guard()
    {
        await SetupAsync();
        _tenantStatus.NonActive.Add(_tenant.Id!.Value);

        var result = await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(5m));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.tenant_suspended", result.Failure!.Code);
        Assert.Equal(0, await AuditCountAsync());
    }

    [Fact]
    public async Task The_ordering_settings_reader_returns_both_rates_from_the_parent_store()
    {
        await SetupAsync();
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        Assert.True((await Service().UpdateStoreTaxAsync(new UpdateStoreTaxRequest(16m))).IsSuccess);
        Assert.True((await Service().UpdateStoreServiceChargeAsync(
            new UpdateStoreServiceChargeRequest(5m))).IsSuccess);

        var reader = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var settings = await reader.GetBranchOrderingSettingsAsync(_tenant.Id!.Value, branch.Value!.Id);
        Assert.NotNull(settings);
        Assert.Equal(16m, settings!.TaxRatePercent);
        Assert.Equal(5m, settings.ServiceChargeRatePercent); // same store probe as the tax rate

        Assert.Null(await reader.GetBranchOrderingSettingsAsync(Guid.NewGuid(), branch.Value.Id));
        Assert.Null(await reader.GetBranchOrderingSettingsAsync(_tenant.Id.Value, Guid.NewGuid()));
    }

    [Fact]
    public void The_service_charge_column_carries_its_facets_in_snapshot_and_live_models()
    {
        // D-133 (A-05), the N-12 lesson applied to the new column in BOTH
        // models: ServiceChargeRatePercent is a percentage — numeric(5,2),
        // NOT NULL — never money-shaped.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveFacetModel() })
        {
            var store = model.FindEntityType("CoreKit.Store.Domain.Store");
            Assert.NotNull(store);
            var rate = store!.FindProperty("ServiceChargeRatePercent");
            Assert.NotNull(rate);
            Assert.Equal(5, rate!.GetPrecision());
            Assert.Equal(2, rate.GetScale());
            Assert.False(rate.IsNullable);
        }
        Assert.Equal("numeric(5,2)",
            BuildLiveFacetModel().FindEntityType("CoreKit.Store.Domain.Store")!
                .FindProperty("ServiceChargeRatePercent")!.GetColumnType());
    }

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new StoreDbContext(options);
        return db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
    }

    private static IModel BuildLiveFacetModel()
    {
        // Npgsql options purely to shape the model's store types; building
        // the design-time model never opens a connection (the
        // MigrationSnapshotTests device).
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=<redacted>")
            .Options;
        using var db = new StoreDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }
}
