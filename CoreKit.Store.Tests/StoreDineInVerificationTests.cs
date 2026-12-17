using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>Branch dine-in verification configuration + normalized
/// table/section names (table ordering, 2026-12-16): absent row =
/// disabled/qr_only, entitlement gates enabling a check (never
/// disabling), shape validation, tables.* any-of permissions, and
/// duplicate names judged on the normalized form.
/// COMPILE-VERIFIED ONLY in the sandbox (no dotnet); first executed
/// verdict is CI.</summary>
public sealed class StoreDineInVerificationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;
    private int _setupCount;

    public StoreDineInVerificationTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, _accessor ??= new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private async Task<StoreBranchDto> SetupAsync(bool dineInEntitled = true)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, dineInEntitled);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Verification Kitchen", $"verification-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return branch.Value!;
    }

    private static SaveBranchDineInVerificationRequest RadiusCheck() => new(
        DineInVerificationAreaModes.Radius, DineInVerificationPolicies.Check,
        31.5204m, 74.3587m, 200, null, 100);

    [Fact]
    public async Task Absent_row_reads_disabled_qr_only_then_radius_round_trips()
    {
        var branch = await SetupAsync();
        var absent = await Service().GetBranchDineInVerificationAsync(branch.Id);
        Assert.True(absent.IsSuccess, absent.Failure?.Message);
        Assert.Equal(DineInVerificationAreaModes.Disabled, absent.Value!.AreaMode);
        Assert.Equal(DineInVerificationPolicies.QrOnly, absent.Value.Policy);
        Assert.Equal(100, absent.Value.MaxAccuracyMeters);
        Assert.Null(absent.Value.Polygon);

        var saved = await Service().SaveBranchDineInVerificationAsync(branch.Id, RadiusCheck());
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal(200, saved.Value!.RadiusMeters);

        var polygon = new[]
        {
            new DineInPolygonPointDto(31.50m, 74.34m), new DineInPolygonPointDto(31.50m, 74.38m),
            new DineInPolygonPointDto(31.54m, 74.38m), new DineInPolygonPointDto(31.54m, 74.34m)
        };
        var savedPolygon = await Service().SaveBranchDineInVerificationAsync(branch.Id,
            new SaveBranchDineInVerificationRequest(
                DineInVerificationAreaModes.Polygon, DineInVerificationPolicies.Strict,
                Polygon: polygon, MaxAccuracyMeters: 50));
        Assert.True(savedPolygon.IsSuccess, savedPolygon.Failure?.Message);
        Assert.Null(savedPolygon.Value!.CenterLatitude); // XOR: circle leg cleared
        Assert.Equal(polygon, savedPolygon.Value.Polygon!);
        Assert.Equal(1, await _db.BranchDineInVerifications.CountAsync());
        Assert.Equal(2, await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.Operation == "branch.dine_in_verification_saved"));
    }

    [Fact]
    public async Task Activation_mode_defaults_to_scan_and_order_and_round_trips()
    {
        var branch = await SetupAsync();
        // E-01: absent row = scan-and-order default.
        var absent = await Service().GetBranchDineInVerificationAsync(branch.Id);
        Assert.Equal(DineInActivationModes.ScanAndOrder, absent.Value!.ActivationMode);

        // Manager switches the branch to waiter activation.
        var waiter = await Service().SaveBranchDineInVerificationAsync(branch.Id,
            new SaveBranchDineInVerificationRequest(
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                ActivationMode: DineInActivationModes.WaiterActivation));
        Assert.True(waiter.IsSuccess, waiter.Failure?.Message);
        Assert.Equal(DineInActivationModes.WaiterActivation, waiter.Value!.ActivationMode);
        var read = await Service().GetBranchDineInVerificationAsync(branch.Id);
        Assert.Equal(DineInActivationModes.WaiterActivation, read.Value!.ActivationMode);

        // An older client saving only the location check (no mode)
        // must not silently flip the branch back to scan-and-order.
        var preserved = await Service().SaveBranchDineInVerificationAsync(branch.Id, RadiusCheck());
        Assert.True(preserved.IsSuccess, preserved.Failure?.Message);
        Assert.Equal(DineInActivationModes.WaiterActivation, preserved.Value!.ActivationMode);

        // Unknown mode words are refused and change nothing.
        var invalid = await Service().SaveBranchDineInVerificationAsync(branch.Id,
            RadiusCheck() with { ActivationMode = "open_sesame" });
        Assert.False(invalid.IsSuccess);
        var after = await Service().GetBranchDineInVerificationAsync(branch.Id);
        Assert.Equal(DineInActivationModes.WaiterActivation, after.Value!.ActivationMode);
    }

    [Fact]
    public async Task Enabling_a_check_needs_the_dine_in_entitlement_disabling_never_does()
    {
        var branch = await SetupAsync(dineInEntitled: false);
        var refused = await Service().SaveBranchDineInVerificationAsync(branch.Id, RadiusCheck());
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);

        var qrOnly = await Service().SaveBranchDineInVerificationAsync(branch.Id,
            new SaveBranchDineInVerificationRequest(
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly));
        Assert.True(qrOnly.IsSuccess, qrOnly.Failure?.Message);
    }

    [Fact]
    public async Task Invalid_shapes_are_refused()
    {
        var branch = await SetupAsync();
        // Radius below the 10 m floor.
        Assert.False((await Service().SaveBranchDineInVerificationAsync(branch.Id,
            RadiusCheck() with { RadiusMeters = 5 })).IsSuccess);
        // Radius without a centre.
        Assert.False((await Service().SaveBranchDineInVerificationAsync(branch.Id,
            RadiusCheck() with { CenterLatitude = null })).IsSuccess);
        // A check policy with no area.
        Assert.False((await Service().SaveBranchDineInVerificationAsync(branch.Id,
            new SaveBranchDineInVerificationRequest(
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.Check))).IsSuccess);
        // Polygon with two corners.
        Assert.False((await Service().SaveBranchDineInVerificationAsync(branch.Id,
            new SaveBranchDineInVerificationRequest(
                DineInVerificationAreaModes.Polygon, DineInVerificationPolicies.Check,
                Polygon: new[]
                {
                    new DineInPolygonPointDto(31.50m, 74.34m),
                    new DineInPolygonPointDto(31.54m, 74.38m)
                }))).IsSuccess);
        // Accuracy ceiling outside 10..1000.
        Assert.False((await Service().SaveBranchDineInVerificationAsync(branch.Id,
            RadiusCheck() with { MaxAccuracyMeters = 5 })).IsSuccess);
        // Nothing was written.
        var read = await Service().GetBranchDineInVerificationAsync(branch.Id);
        Assert.Equal(DineInVerificationAreaModes.Disabled, read.Value!.AreaMode);
    }

    [Fact]
    public async Task Tables_permissions_read_and_write_store_view_alone_cannot_write()
    {
        var branch = await SetupAsync();
        var viewer = new FakeStorePermissionChecker(false, StorePermissionNames.TablesView);
        Assert.True((await Service(viewer).GetBranchDineInVerificationAsync(branch.Id)).IsSuccess);
        var denied = await Service(viewer).SaveBranchDineInVerificationAsync(branch.Id, RadiusCheck());
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);

        var manager = new FakeStorePermissionChecker(false, StorePermissionNames.TablesManage);
        Assert.True((await Service(manager)
            .SaveBranchDineInVerificationAsync(branch.Id, RadiusCheck())).IsSuccess);
    }

    [Fact]
    public async Task Duplicate_names_are_judged_normalized_for_tables_and_sections()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().CreateSectionAsync(branch.Id,
            new CreateBranchSectionRequest("Family  Hall"))).IsSuccess);
        // Same section, different case + spacing: refused.
        Assert.False((await Service().CreateSectionAsync(branch.Id,
            new CreateBranchSectionRequest(" family hall "))).IsSuccess);

        var table = await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("Table  1"));
        Assert.True(table.IsSuccess, table.Failure?.Message);
        Assert.False((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("table 1"))).IsSuccess);

        // Deactivating frees the active-table name (existing rule kept).
        Assert.True((await Service().DeactivateTableAsync(branch.Id, table.Value!.Id)).IsSuccess);
        Assert.True((await Service().CreateTableAsync(branch.Id,
            new CreateBranchTableRequest("TABLE 1"))).IsSuccess);
    }
}
