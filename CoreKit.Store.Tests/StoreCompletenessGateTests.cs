using CoreKit.Delivery.Contracts;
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
/// Completeness-before-public gate (owner directive 2026-12-10): activation
/// is publishing (stores are created IsPublic), so a branch/store may enter
/// Active only when complete. These tests pin the refusal shape
/// (store.incomplete naming every missing piece) and the golden path:
/// incomplete open refused → complete (point + polygon) → open succeeds.
/// </summary>
public sealed class StoreCompletenessGateTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;
    private readonly FakeDeliveryService _delivery = new();

    public StoreCompletenessGateTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service() => new(
        _db, _tenant, _accessor ??= new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus, delivery: _delivery);

    private async Task<StoreBranchDto> SetupDraftBranchAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 3);
        _entitlements.ScriptBoolean("ordering.takeaway", true);
        _entitlements.ScriptBoolean("ordering.delivery", true);
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Gate Kitchen", "gate-kitchen"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch", null));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return branch.Value!;
    }

    private async Task CompleteStoreProfileAsync()
    {
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Gate Kitchen", null, null, "+92 300 1234567", "+92 300 1234567", null, null,
            "PKR", "en-PK", true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
    }

    private async Task CompleteBranchAsync(Guid branchId, bool polygon, bool withContact = true)
    {
        if (withContact)
        {
            // C-A07: branch contact is its own copy; store number never inherits.
            var branch = await Service().GetBranchAsync(branchId);
            var contact = await Service().UpdateBranchAsync(branchId, new UpdateBranchRequest(
                branch.Value!.Name, "+92 300 1234567", null, branch.Value.Email, branch.Value.Timezone));
            Assert.True(contact.IsSuccess, contact.Failure?.Message);
        }
        var address = await Service().UpdateBranchAddressAsync(branchId, new UpdateBranchAddressRequest(
            new StoreBranchAddressDto("PK", "Punjab", "Lahore", "Lahore", null, "Main Street", null, null, null)));
        Assert.True(address.IsSuccess, address.Failure?.Message);
        var location = await Service().UpdateBranchLocationAsync(
            branchId, new UpdateBranchLocationRequest(31.5204m, 74.3587m));
        Assert.True(location.IsSuccess, location.Failure?.Message);
        var hours = await Service().UpdateBranchHoursAsync(branchId, new UpdateBranchHoursRequest(
            new[]
            {
                new BranchDayHoursDto(DayOfWeek.Monday,
                    new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(22, 0)) })
            }));
        Assert.True(hours.IsSuccess, hours.Failure?.Message);
        var channels = await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(false, true, false));
        Assert.True(channels.IsSuccess, channels.Failure?.Message);
        var delivery = polygon
            ? await _delivery.UpdateSettingsAsync(branchId,
                new UpdateDeliverySettingsRequest(true, 150m, null, DeliveryAreaTypes.Polygon,
                    new[]
                    {
                        new GeoPointDto(31.50m, 74.33m), new GeoPointDto(31.55m, 74.33m),
                        new GeoPointDto(31.55m, 74.39m), new GeoPointDto(31.50m, 74.39m)
                    }))
            : await _delivery.UpdateSettingsAsync(branchId,
                new UpdateDeliverySettingsRequest(true, 150m, 5m, DeliveryAreaTypes.Radius, null));
        Assert.True(delivery.IsSuccess, delivery.Failure?.Message);
    }

    [Fact]
    public async Task Bare_draft_branch_cannot_open_and_the_refusal_names_what_is_missing()
    {
        var branch = await SetupDraftBranchAsync();

        var result = await Service().ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest());

        Assert.False(result.IsSuccess);
        Assert.Equal("store.incomplete", result.Failure!.Code);
        Assert.Contains("address", result.Failure.Message);
        Assert.Contains("pin", result.Failure.Message);
        Assert.Contains("opening hours", result.Failure.Message);
        Assert.Contains("way for customers to order", result.Failure.Message);
    }

    [Fact]
    public async Task Delivery_on_without_a_defined_area_cannot_open()
    {
        var branch = await SetupDraftBranchAsync();
        await CompleteStoreProfileAsync();
        await CompleteBranchAsync(branch.Id, polygon: false);
        // Back to radius mode with no radius: stored state is legal, opening is not.
        var cleared = await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 150m, null, DeliveryAreaTypes.Radius, null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);

        var result = await Service().ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest());

        Assert.False(result.IsSuccess);
        Assert.Equal("store.incomplete", result.Failure!.Code);
        Assert.Contains("how far you deliver", result.Failure.Message);
    }

    [Fact]
    public async Task Complete_branch_with_point_and_polygon_opens_then_store_opens()
    {
        var branch = await SetupDraftBranchAsync();
        await CompleteStoreProfileAsync();

        await CompleteBranchAsync(branch.Id, polygon: true);
        var branchOpen = await Service().ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest());
        Assert.True(branchOpen.IsSuccess, branchOpen.Failure?.Message);
        Assert.Equal(StoreBranchStatus.Active, branchOpen.Value!.Status);

        var storeOpen = await Service().ActivateAsync(new ChangeStoreStatusRequest());
        Assert.True(storeOpen.IsSuccess, storeOpen.Failure?.Message);
        Assert.Equal(StoreStatus.Active, storeOpen.Value!.Status);
    }

    [Fact]
    public async Task Store_without_contact_cannot_open_and_business_type_is_not_required()
    {
        var branch = await SetupDraftBranchAsync();
        await CompleteBranchAsync(branch.Id, polygon: false, withContact: false);
        // C-A07: branch has no own contact (store fallback does not exist):
        // the branch itself is incomplete until its own number exists.
        var branchOpen = await Service().ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest());
        Assert.False(branchOpen.IsSuccess);
        Assert.Contains("phone or WhatsApp", branchOpen.Failure!.Message);

        // Store completeness is the public contact only: business type is
        // optional (owner ruling 2026-12-13) and must not be named missing.
        var storeOpen = await Service().ActivateAsync(new ChangeStoreStatusRequest());
        Assert.False(storeOpen.IsSuccess);
        Assert.Equal("store.incomplete", storeOpen.Failure!.Code);
        Assert.Contains("phone or WhatsApp", storeOpen.Failure.Message);
        Assert.DoesNotContain("kind of business", storeOpen.Failure.Message);

        // Contact present, business type still unstated: the store opens.
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Gate Kitchen", null, null, "+92 300 1234567", null, null, null,
            "PKR", "en-PK", true, BusinessType: null));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        var opened = await Service().ActivateAsync(new ChangeStoreStatusRequest());
        Assert.True(opened.IsSuccess, opened.Failure?.Message);
        Assert.Equal(StoreStatus.Active, opened.Value!.Status);
        Assert.Null(opened.Value.BusinessType);
    }
}
