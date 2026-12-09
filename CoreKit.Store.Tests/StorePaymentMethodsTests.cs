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
/// Branch payment methods (D-125, B-07): the dedicated operation that writes
/// the branch's three accepted-payment-method toggles (STR-SEC-008) — fresh
/// store.manage guard, store-scoped branch resolution (foreign ≡ missing),
/// the all-ON default that preserves pre-B-07 behaviour, the Closed-branch
/// freeze, the no-change shortcut, one audit row per actual change, and the
/// ordering-settings reader carrying the toggles to Orders. Same harness
/// shape as StoreDeliverySettingsTests (TestDb, D-062).
/// </summary>
public sealed class StorePaymentMethodsTests : IDisposable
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

    public StorePaymentMethodsTests()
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
    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupAsync()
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
        return (tenantId, branch.Value!);
    }

    private async Task<int> AuditCountAsync(Guid branchId)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == "branch.payment_methods_updated");

    [Fact]
    public async Task A_new_branch_accepts_all_three_payment_methods_by_default()
    {
        var (_, branch) = await SetupAsync();

        // The pre-B-07 behaviour, preserved: nothing was ever refused.
        Assert.True(branch.CashAtCounterEnabled);
        Assert.True(branch.CashOnDeliveryEnabled);
        Assert.True(branch.ManualTransferEnabled);
    }

    [Fact]
    public async Task Turning_a_method_off_succeeds_persists_and_audits_once()
    {
        var (_, branch) = await SetupAsync();

        var result = await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(
                CashAtCounterEnabled: true, CashOnDeliveryEnabled: false, ManualTransferEnabled: true));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.CashAtCounterEnabled);
        Assert.False(result.Value.CashOnDeliveryEnabled);
        Assert.True(result.Value.ManualTransferEnabled);

        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Message);
        Assert.False(reread.Value!.CashOnDeliveryEnabled); // persisted, not just echoed
        Assert.Equal(1, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_no_change_request_succeeds_without_a_save_or_audit_row()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(true, false, true))).IsSuccess);

        var again = await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(true, false, true));

        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(1, await AuditCountAsync(branch.Id)); // still exactly one
    }

    [Fact]
    public async Task The_ordering_settings_reader_carries_the_toggles_to_orders()
    {
        var (tenantId, branch) = await SetupAsync();
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(false, true, false))).IsSuccess);

        var reader = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var settings = await ((IBranchOrderingSettingsReader)reader)
            .GetBranchOrderingSettingsAsync(tenantId, branch.Id);

        Assert.NotNull(settings);
        Assert.False(settings!.CashAtCounterEnabled);
        Assert.True(settings.CashOnDeliveryEnabled);
        Assert.False(settings.ManualTransferEnabled);
    }

    [Fact]
    public async Task A_foreign_branch_is_indistinguishable_from_a_missing_one()
    {
        var (_, branch) = await SetupAsync();
        // A second tenant's ambient context: the first tenant's branch must
        // answer as not found (STR-SEC-002), never as a writable row.
        var otherTenant = Guid.NewGuid();
        _knownTenants.Add(otherTenant);
        _tenant.Id = otherTenant;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var otherStore = await Service().CreateStoreAsync(
            new CreateStoreRequest("Other Kitchen", $"other-kitchen-{++_setupCount}"));
        Assert.True(otherStore.IsSuccess, otherStore.Failure?.Message);

        var result = await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(false, false, false));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.not_found", result.Failure!.Code);
    }

    [Fact]
    public async Task A_closed_branch_freezes_its_payment_methods()
    {
        var (_, branch) = await SetupAsync();
        Assert.True((await Service().ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var result = await Service().UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(false, true, true));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Without_store_manage_the_operation_is_refused()
    {
        var (_, branch) = await SetupAsync();
        var denied = new FakeStorePermissionChecker(allowAll: false);

        var result = await Service(denied).UpdateBranchPaymentMethodsAsync(branch.Id,
            new UpdateBranchPaymentMethodsRequest(false, true, true));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
    }
}
