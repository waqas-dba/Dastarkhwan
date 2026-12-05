using System.Security.Claims;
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
/// ST-07 channel-configuration coverage (spec §G acceptance list): the dedicated
/// capability operation (STR-FR-017) — entitlement-checked enables through the
/// ST-02 gate in every fail-closed shape, disables that never consult the gate,
/// transition-only checking (an already-on channel is not an enable, so a
/// downgrade can never freeze configuration management), whole-operation
/// atomicity on a partial denial, the check order against the Closed freezes,
/// the branch-write guard discipline (fresh store.manage, T-3, foreign ≡
/// missing), the concurrency 409 mapping, and the audit discipline (one row per
/// actual change, its reason recording each flip; none on a denial or a no-op).
/// Eligibility composition is covered in StoreHoursServiceTests, beside the
/// availability verdict it composes. Same provider-selectable harness per test (TestDb, D-062), mirroring
/// StoreBranchServiceTests.
/// </summary>
public sealed class StoreChannelServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreChannelServiceTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private IHttpContextAccessor Accessor()
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", _actor.ToString()) }, "test"))
            }
        };
        return accessor;
    }

    private StoreService Service(IStorePermissionChecker? checker = null, bool wireGate = true) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        wireGate ? new StoreEntitlementGate(_entitlements) : null, _tenantStatus);

    /// <summary>Registers a tenant, scripts the branch limit and creates its store
    /// with one Draft branch. Channel keys are left to each test. The ambient
    /// tenant is left on the new tenant.</summary>
    private async Task<(Guid TenantId, StoreBranchDto Branch)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return (tenantId, branch.Value!);
    }

    private static UpdateBranchChannelsRequest Channels(
        bool dineIn = false, bool takeaway = false, bool whatsApp = false, bool delivery = false)
        => new(dineIn, takeaway, whatsApp, delivery);

    private async Task<int> AuditCountAsync(Guid branchId)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => x.BranchId == branchId && x.Operation == "branch.channels_updated");

    private async Task EnableDineInAsync(Guid branchId)
    {
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        var result = await Service().UpdateBranchChannelsAsync(branchId, Channels(dineIn: true));
        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    // ------------------------------------------------------------- enable path

    [Fact]
    public async Task Enabling_an_entitled_channel_succeeds_and_persists()
    {
        var (_, branch) = await SetupAsync();
        Assert.Equal(StoreBranchStatus.Draft, branch.Status); // configurable pre-activation

        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.DineInEnabled);
        Assert.False(result.Value.TakeawayEnabled);
        Assert.False(result.Value.WhatsAppOrderingEnabled);
        Assert.False(result.Value.DeliveryEnabled);
        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.Value!.DineInEnabled); // persisted, not just echoed
    }

    [Fact]
    public async Task Each_channel_consults_only_its_own_ordering_key()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);

        var takeaway = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(takeaway: true));
        Assert.True(takeaway.IsSuccess, takeaway.Failure?.Message);
        var dineIn = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(takeaway: true, dineIn: true));
        Assert.False(dineIn.IsSuccess);
        Assert.Equal("store.channel_not_entitled", dineIn.Failure!.Code);

        _entitlements.ScriptBoolean(StoreFeatureKeys.WhatsAppOrdering, true);
        var whatsApp = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(takeaway: true, whatsApp: true));
        Assert.True(whatsApp.IsSuccess, whatsApp.Failure?.Message);
        var delivery = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(takeaway: true, whatsApp: true, delivery: true));
        Assert.False(delivery.IsSuccess);
        Assert.Equal("store.channel_not_entitled", delivery.Failure!.Code);

        // The channel→key mapping is pinned exactly, for all four channels: a
        // swapped constant or column wiring fails here and nowhere else.
        var asked = _entitlements.Calls
            .Select(call => call.FeatureKey)
            .Where(key => key.StartsWith("ordering.", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(new[]
        {
            StoreFeatureKeys.Takeaway, StoreFeatureKeys.DineIn,
            StoreFeatureKeys.WhatsAppOrdering, StoreFeatureKeys.Delivery
        }, asked);
    }

    [Fact]
    public async Task The_first_denied_channel_in_fixed_order_is_the_one_named()
    {
        var (_, branch) = await SetupAsync();
        // Nothing scripted: DineIn and Delivery are both unentitled enables in
        // one request. The fixed evaluation order (DineIn first) decides which
        // channel the denial names (D-051(e)).
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true, delivery: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        Assert.Contains("dine-in", result.Failure.Message);
        Assert.DoesNotContain("delivery", result.Failure.Message);
    }

    [Fact]
    public async Task Enabling_whatsapp_and_delivery_flips_only_their_own_flags()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();

        // Each key is scripted only when its own channel is enabled: if the two
        // channels' keys or columns were swapped, the first enable would consult
        // the unscripted delivery key and be denied.
        _entitlements.ScriptBoolean(StoreFeatureKeys.WhatsAppOrdering, true);
        var whatsApp = await service.UpdateBranchChannelsAsync(branch.Id, Channels(whatsApp: true));
        Assert.True(whatsApp.IsSuccess, whatsApp.Failure?.Message);
        Assert.True(whatsApp.Value!.WhatsAppOrderingEnabled);
        Assert.False(whatsApp.Value.DeliveryEnabled);

        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);
        var delivery = await service.UpdateBranchChannelsAsync(branch.Id, Channels(whatsApp: true, delivery: true));
        Assert.True(delivery.IsSuccess, delivery.Failure?.Message);
        Assert.True(delivery.Value!.DeliveryEnabled);
        Assert.False(delivery.Value.DineInEnabled);
        Assert.False(delivery.Value.TakeawayEnabled);
    }

    [Fact]
    public async Task Enable_with_unconfigured_key_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.False((await Service().GetBranchAsync(branch.Id)).Value!.DineInEnabled);
        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task Enable_with_boolean_false_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task Enable_with_mistyped_numeric_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptNumeric(StoreFeatureKeys.DineIn, 1m);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
    }

    [Fact]
    public async Task Enable_with_null_boolean_value_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, null);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
    }

    [Fact]
    public async Task Enable_with_reader_throwing_is_not_entitled_and_saves_nothing()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ThrowOnRead = true;
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        using var verify = new StoreDbContext(_options, _tenant);
        var row = await verify.Branches.FirstAsync(x => x.Id == branch.Id);
        Assert.False(row.DineInEnabled); // no partial state behind the failure
    }

    [Fact]
    public async Task Enable_with_gate_unwired_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true); // scripted but never read
        var result = await Service(wireGate: false).UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
    }

    // --------------------------------------------------------------- atomicity

    [Fact]
    public async Task One_denied_channel_blocks_the_whole_update_and_saves_nothing()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        // Delivery stays unconfigured: the entitled flip must not persist either.
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true, delivery: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.False(reread.Value!.DineInEnabled);
        Assert.False(reread.Value.DeliveryEnabled);
        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task A_denied_enable_blocks_even_unrelated_disables_in_the_same_request()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.Takeaway, true);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id, Channels(takeaway: true))).IsSuccess);

        // Takeaway off (a disable, never checked) riding with an unentitled
        // DineIn enable: the denial vetoes the WHOLE request, disable included.
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
        Assert.True((await Service().GetBranchAsync(branch.Id)).Value!.TakeawayEnabled);
    }

    // ------------------------------------------------------------ disable path

    [Fact]
    public async Task Disabling_a_channel_never_checks_entitlement()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.WhatsAppOrdering, true);
        Assert.True((await Service().UpdateBranchChannelsAsync(branch.Id, Channels(whatsApp: true))).IsSuccess);

        _entitlements.ThrowOnRead = true; // Subscription unreachable from here on
        var callsBefore = _entitlements.GetEntitlementCallCount;
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels());
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.False(result.Value!.WhatsAppOrderingEnabled);
        Assert.Equal(callsBefore, _entitlements.GetEntitlementCallCount); // no reader call attempted
    }

    [Fact]
    public async Task Disabling_an_already_disabled_channel_is_a_noop_success()
    {
        var (_, branch) = await SetupAsync();
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels());
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(0, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task Desired_equal_to_current_is_success_with_no_save_and_no_audit()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);
        Assert.Equal(1, await AuditCountAsync(branch.Id));

        // The entitlement is withdrawn, then the identical configuration is
        // re-stated: true→true is not an enable, so nothing is checked, nothing
        // is saved and no audit row is written — a downgrade never freezes
        // configuration management (STR-FR-017).
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.DineInEnabled);
        Assert.Equal(1, await AuditCountAsync(branch.Id));
    }

    [Fact]
    public async Task After_downgrade_the_stored_configuration_is_unchanged_and_still_manageable()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);

        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, false); // plan downgrade
        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.True(reread.Value!.DineInEnabled); // configuration survives; only function stops

        var disable = await Service().UpdateBranchChannelsAsync(branch.Id, Channels());
        Assert.True(disable.IsSuccess, disable.Failure?.Message);
        Assert.False(disable.Value!.DineInEnabled);
    }

    // ------------------------------------------------------- freezes and order

    [Fact]
    public async Task Enable_on_a_closed_branch_with_entitlement_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true, delivery: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Enable_on_a_closed_branch_without_entitlement_is_not_entitled()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        // STR-FR-017's order: the entitlement leg is evaluated BEFORE the
        // branch-status leg, so this answers 403, not 409.
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true, delivery: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.channel_not_entitled", result.Failure!.Code);
    }

    [Fact]
    public async Task Disable_only_on_a_closed_branch_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels());
        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
    }

    [Fact]
    public async Task Noop_request_on_a_closed_branch_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        await EnableDineInAsync(branch.Id);
        Assert.True((await Service().CloseBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        // The Closed freeze precedes the no-change shortcut (the ST-06 hours
        // precedent): re-stating the exact current configuration is a 409.
        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
    }

    [Fact]
    public async Task Channels_update_on_a_closed_store_is_invalid_transition()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        Assert.True((await service.CloseAsync(new ChangeStoreStatusRequest("done"))).IsSuccess);

        var result = await service.UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.invalid_transition", result.Failure!.Code);
        Assert.True((await service.GetBranchAsync(branch.Id)).IsSuccess); // reads still work
    }

    [Fact]
    public async Task Enable_on_a_suspended_branch_succeeds()
    {
        var (_, branch) = await SetupAsync();
        var service = Service();
        Assert.True((await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, null, null, null, null, "PKR", "en-PK", true,
            StoreBusinessType.Restaurant))).IsSuccess);
        Assert.True((await service.ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        Assert.True((await service.ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.True((await service.SuspendBranchAsync(branch.Id, new ChangeBranchStatusRequest())).IsSuccess);

        // Only Closed freezes: a Suspended branch's configuration is harmless
        // while its availability verdict stays closed.
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        var result = await service.UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.DineInEnabled);
    }

    // ----------------------------------------------------------------- guards

    [Fact]
    public async Task Channels_update_for_a_foreign_branch_is_not_found()
    {
        var (_, firstBranch) = await SetupAsync();
        await SetupAsync(); // a second tenant; the ambient tenant is now the second

        var foreign = await Service().UpdateBranchChannelsAsync(firstBranch.Id, Channels(dineIn: true));
        Assert.False(foreign.IsSuccess);
        Assert.Equal("store.not_found", foreign.Failure!.Code);
        var unknown = await Service().UpdateBranchChannelsAsync(Guid.NewGuid(), Channels(dineIn: true));
        Assert.Equal("store.not_found", unknown.Failure!.Code);
        Assert.Equal(unknown.Failure.HttpStatus, foreign.Failure.HttpStatus); // no existence oracle
    }

    [Fact]
    public async Task Channels_update_is_blocked_for_a_suspended_tenant()
    {
        var (tenantId, branch) = await SetupAsync();
        _tenantStatus.NonActive.Add(tenantId);
        var suspended = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(suspended.IsSuccess);
        Assert.Equal("store.tenant_suspended", suspended.Failure!.Code);
        Assert.Equal(403, suspended.Failure.HttpStatus);

        _tenantStatus.NonActive.Remove(tenantId);
        _tenantStatus.ThrowOnCheck = true; // checker failure fails closed identically
        var checkerDown = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.Equal("store.tenant_suspended", checkerDown.Failure!.Code);
    }

    [Fact]
    public async Task Channels_update_requires_the_fresh_manage_permission()
    {
        var (_, branch) = await SetupAsync();
        var stale = new FakeStorePermissionChecker(allowed: new[] { "store.view", "store.manage" });
        stale.FreshAllowed.Remove("store.manage"); // standard grants it, fresh does not

        var result = await Service(stale).UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Contains("store.manage", stale.FreshChecks); // the FRESH check gated the write
    }

    // ------------------------------------------------------------- concurrency

    [Fact]
    public async Task A_concurrent_channels_edit_surfaces_as_409()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);

        using (var other = new StoreDbContext(_options, _tenant))
        {
            var row = await other.Branches.FirstAsync(x => x.Id == branch.Id);
            row.Name = "Concurrent Winner";
            row.ConcurrencyStamp = Guid.NewGuid();
            await other.SaveChangesAsync();
        }

        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.concurrency_conflict", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        using var verify = new StoreDbContext(_options, _tenant);
        Assert.False((await verify.Branches.FirstAsync(x => x.Id == branch.Id)).DineInEnabled);
    }

    // ------------------------------------------------------------------- audit

    [Fact]
    public async Task A_channels_change_writes_exactly_one_audit_row_recording_each_flip()
    {
        var (_, branch) = await SetupAsync();
        _entitlements.ScriptBoolean(StoreFeatureKeys.DineIn, true);
        _entitlements.ScriptBoolean(StoreFeatureKeys.Delivery, true);

        var result = await Service().UpdateBranchChannelsAsync(branch.Id, Channels(dineIn: true, delivery: true));
        Assert.True(result.IsSuccess, result.Failure?.Message);

        var rows = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.BranchId == branch.Id && x.Operation == "branch.channels_updated")
            .ToListAsync();
        var row = Assert.Single(rows); // two flips, ONE row (single save)
        // Exact equality, not Contains: the reason must record each flip once,
        // in the fixed channel order, with nothing extra (D-051(f)).
        Assert.Equal("dine-in:off->on; delivery:off->on", row.Reason);
    }
}
