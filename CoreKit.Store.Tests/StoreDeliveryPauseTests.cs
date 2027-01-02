using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Store.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// Delivery-channel pause (2027-01-02): one channel at one branch.
/// Pausing refuses new delivery only — pickup stays eligible, the
/// public profile says deliveryPaused with Channels.Delivery false,
/// pause/resume are idempotent with one audit row per real change,
/// and a branch manager reaches only their assigned branch.
/// </summary>
public sealed class StoreDeliveryPauseTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    // Thursday 2026-12-17 12:00 UTC = 17:00 PKT, inside 09:00-22:00.
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;
    private readonly FakeDeliveryService _delivery = new();
    private Guid _tenantId;

    public StoreDeliveryPauseTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(
        FakeStorePermissionChecker? permissions = null,
        IBranchAccessGuard? branchGuard = null) => new(
        _db, _tenant, _accessor ??= new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        permissions ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus,
        delivery: _delivery, branchGuard: branchGuard);

    private StoreResolver Resolver() => new(
        _db, _tenantStatus, new StoreEntitlementGate(_entitlements), delivery: _delivery);

    private async Task<Guid> SetupOpenShopAsync()
    {
        _tenantId = Guid.NewGuid();
        _knownTenants.Add(_tenantId);
        _tenant.Id = _tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 3);
        _entitlements.ScriptBoolean("ordering.takeaway", true);
        _entitlements.ScriptBoolean("ordering.dine_in", true);
        _entitlements.ScriptBoolean("ordering.whatsapp", true);
        _entitlements.ScriptBoolean("ordering.delivery", true);
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Pause Kitchen", "pause-kitchen"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Pause Kitchen", null, null, "+92 300 1234567", null, null, null,
            "PKR", "en-PK", true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch", null));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        var branchId = branch.Value!.Id;
        Assert.True((await Service().UpdateBranchAsync(branchId, new UpdateBranchRequest(
            "Main Branch", "+92 300 1234567", null, null, "Asia/Karachi"))).IsSuccess);
        Assert.True((await Service().UpdateBranchAddressAsync(branchId, new UpdateBranchAddressRequest(
            new StoreBranchAddressDto("PK", "Punjab", "Lahore", "Lahore", null, "Main Street", null, null, null)))).IsSuccess);
        Assert.True((await Service().UpdateBranchLocationAsync(
            branchId, new UpdateBranchLocationRequest(31.5204m, 74.3587m))).IsSuccess);
        Assert.True((await Service().UpdateBranchHoursAsync(branchId, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Thursday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(22, 0)) })
            }))).IsSuccess);
        Assert.True((await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(false, true, false))).IsSuccess);
        _delivery.Set(branchId, enabled: true, fee: 150m, radius: 5m);
        Assert.True((await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return branchId;
    }

    [Fact]
    public async Task PauseDelivery_RefusesDeliveryOnly_ExposesState_IdempotentWithAudit()
    {
        var branchId = await SetupOpenShopAsync();

        var before = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Delivery, _time.Now.UtcDateTime);
        Assert.True(before!.IsEligible);
        Assert.False(before.DeliveryPaused);

        var paused = await Service().PauseDeliveryAsync(branchId);
        Assert.True(paused.IsSuccess, paused.Failure?.Message);
        Assert.True(paused.Value!.DeliveryPaused);
        Assert.Equal(StoreBranchStatus.Active, paused.Value.Status);
        Assert.Null(paused.Value.PausedAtUtc);

        // Idempotent second pause: success, still one audit row.
        var pausedAgain = await Service().PauseDeliveryAsync(branchId);
        Assert.True(pausedAgain.IsSuccess, pausedAgain.Failure?.Message);
        Assert.True(pausedAgain.Value!.DeliveryPaused);

        var delivery = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Delivery, _time.Now.UtcDateTime);
        Assert.True(delivery!.IsEntitled);
        Assert.True(delivery.IsConfigured);
        Assert.True(delivery.IsOpen);
        Assert.False(delivery.IsEligible);
        Assert.True(delivery.DeliveryPaused);

        var pickup = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Takeaway, _time.Now.UtcDateTime);
        Assert.True(pickup!.IsEligible);
        Assert.True(pickup.DeliveryPaused);

        var summaries = await Service().ListBranchSummariesAsync();
        Assert.True(summaries.IsSuccess, summaries.Failure?.Message);
        Assert.True(Assert.Single(summaries.Value!).DeliveryPaused);

        var profile = await Resolver().GetPublicProfileAsync("pause-kitchen", _time.Now.UtcDateTime);
        var publicBranch = Assert.Single(profile!.Branches);
        Assert.True(publicBranch.DeliveryPaused);
        Assert.False(publicBranch.Channels.Delivery);
        Assert.True(publicBranch.Channels.Takeaway);
        Assert.True(publicBranch.Availability.IsOpen);

        var resumed = await Service().ResumeDeliveryAsync(branchId);
        Assert.True(resumed.IsSuccess, resumed.Failure?.Message);
        Assert.False(resumed.Value!.DeliveryPaused);
        var resumedAgain = await Service().ResumeDeliveryAsync(branchId);
        Assert.True(resumedAgain.IsSuccess, resumedAgain.Failure?.Message);

        var after = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Delivery, _time.Now.UtcDateTime);
        Assert.True(after!.IsEligible);
        Assert.False(after.DeliveryPaused);

        var operations = await _db.AuditLogs.AsNoTracking()
            .Where(x => x.BranchId == branchId).Select(x => x.Operation).ToListAsync();
        Assert.Equal(1, operations.Count(x => x == "branch.delivery_paused"));
        Assert.Equal(1, operations.Count(x => x == "branch.delivery_resumed"));
    }

    [Fact]
    public async Task PauseDelivery_BranchManagerReachesAssignedBranchOnly()
    {
        var branchId = await SetupOpenShopAsync();
        var second = await Service().CreateBranchAsync(new CreateBranchRequest("Second Branch", null));
        Assert.True(second.IsSuccess, second.Failure?.Message);
        var secondId = second.Value!.Id;

        var manager = Service(
            new FakeStorePermissionChecker(false, StorePermissionNames.BranchManage),
            new AssignedBranchGuard(branchId));

        var own = await manager.PauseDeliveryAsync(branchId);
        Assert.True(own.IsSuccess, own.Failure?.Message);
        Assert.True(own.Value!.DeliveryPaused);

        var other = await manager.PauseDeliveryAsync(secondId);
        Assert.False(other.IsSuccess);
        Assert.Equal(403, other.Failure!.HttpStatus);

        // A draft branch cannot pause delivery even for the owner.
        var draft = await Service().PauseDeliveryAsync(secondId);
        Assert.False(draft.IsSuccess);
        Assert.Equal("store.invalid_transition", draft.Failure!.Code);
        Assert.Equal(409, draft.Failure.HttpStatus);
    }

    private sealed class AssignedBranchGuard : IBranchAccessGuard
    {
        private readonly Guid _branchId;
        public AssignedBranchGuard(Guid branchId) => _branchId = branchId;

        public Task<bool> HasPermissionForBranchAsync(
            Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(branchId == _branchId
                && permission == StorePermissionNames.BranchManage);

        public Task<bool> HasTenantPermissionAsync(
            string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
            string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(
                permission == StorePermissionNames.BranchManage
                    ? new[] { _branchId }
                    : Array.Empty<Guid>());
    }
}
