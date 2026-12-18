using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Store.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// OB-04 (permissive activation, truthful readiness), OB-07 (channel
/// orderability legs + keep-complete guards) and OB-14 (manual branch
/// pause). Activation carries NO entitlement/menu leg — an expired or
/// absent plan never blocks opening — but eligibility/readiness must
/// tell the truth, every shown channel must be orderable, and a pause
/// stops trading immediately without touching lifecycle or setup.
/// </summary>
public sealed class ChannelOrderabilityAndPauseTests : IDisposable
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

    public ChannelOrderabilityAndPauseTests()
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

    private StoreResolver Resolver() => new(
        _db, _tenantStatus, new StoreEntitlementGate(_entitlements), delivery: _delivery);

    /// <summary>A complete takeaway branch (Draft) + store with contact.</summary>
    private async Task<Guid> SetupCompleteBranchAsync()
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
        var contact = await Service().UpdateBranchAsync(branchId, new UpdateBranchRequest(
            "Main Branch", "+92 300 1234567", null, null, "Asia/Karachi"));
        Assert.True(contact.IsSuccess, contact.Failure?.Message);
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
        return branchId;
    }

    private async Task<Guid> SetupOpenShopAsync()
    {
        var branchId = await SetupCompleteBranchAsync();
        Assert.True((await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest())).IsSuccess);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return branchId;
    }

    // ---- OB-04: permissive activation, truthful eligibility ----

    [Fact]
    public async Task Activation_HasNoEntitlementLeg_ButEligibilityStaysTruthful()
    {
        var branchId = await SetupCompleteBranchAsync();
        // Plan lapses after configuration (trial-enable -> expire ->
        // activate): opening still succeeds, trading does not.
        _entitlements.ScriptBoolean("ordering.takeaway", false);

        var branchOpen = await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest());
        Assert.True(branchOpen.IsSuccess, branchOpen.Failure?.Message);
        var storeOpen = await Service().ActivateAsync(new ChangeStoreStatusRequest());
        Assert.True(storeOpen.IsSuccess, storeOpen.Failure?.Message);

        var eligibility = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Takeaway, _time.Now.UtcDateTime);
        Assert.NotNull(eligibility);
        Assert.False(eligibility!.IsEntitled);
        Assert.True(eligibility.IsConfigured);
        Assert.False(eligibility.IsEligible);
    }

    // ---- OB-07: activation legs ----

    [Fact]
    public async Task DineInWithoutTable_CannotOpen_AndReadinessNamesTheLeg()
    {
        var branchId = await SetupCompleteBranchAsync();
        // Configure dine-in while Draft (unrestricted), no tables.
        Assert.True((await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(true, true, false))).IsSuccess);

        var open = await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest());
        Assert.False(open.IsSuccess);
        Assert.Equal("store.incomplete", open.Failure!.Code);
        Assert.Contains("table", open.Failure.Message);

        var readiness = await Resolver().GetReadinessAsync(_tenantId, _time.Now.UtcDateTime);
        var main = Assert.Single(readiness!.Branches);
        Assert.Contains(main.Missing, m => m.Code == StoreMissingCodes.BranchDineInTables);
    }

    [Fact]
    public async Task WhatsAppWithoutNumber_AndDeliveryWithoutCod_NameTheirLegs()
    {
        var branchId = await SetupCompleteBranchAsync();
        Assert.True((await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(false, true, true))).IsSuccess);
        _delivery.Set(branchId, enabled: true, fee: 150m, radius: 5m);
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(
            branchId, new UpdateBranchPaymentMethodsRequest(true, false))).IsSuccess);

        var readiness = await Resolver().GetReadinessAsync(_tenantId, _time.Now.UtcDateTime);
        var codes = Assert.Single(readiness!.Branches).Missing.Select(m => m.Code).ToArray();
        Assert.Contains(StoreMissingCodes.BranchWhatsAppNumber, codes);
        Assert.Contains(StoreMissingCodes.BranchDeliveryPayment, codes);
        // The generic payment leg must not repeat a named remedy.
        Assert.DoesNotContain(StoreMissingCodes.BranchPaymentMethod, codes);
    }

    [Fact]
    public async Task TakeawayWithoutCounterCash_NamesCounterLeg()
    {
        var branchId = await SetupCompleteBranchAsync();
        Assert.True((await Service().UpdateBranchPaymentMethodsAsync(
            branchId, new UpdateBranchPaymentMethodsRequest(false, true))).IsSuccess);

        var open = await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest());
        Assert.False(open.IsSuccess);
        Assert.Contains("cash at the counter", open.Failure!.Message);
    }

    // ---- OB-07: keep-complete guards on an open branch ----

    [Fact]
    public async Task OpenBranch_ChannelPrerequisitesCannotBeRemoved()
    {
        var branchId = await SetupOpenShopAsync();

        // Counter cash off while takeaway is on.
        var payment = await Service().UpdateBranchPaymentMethodsAsync(
            branchId, new UpdateBranchPaymentMethodsRequest(false, true));
        Assert.False(payment.IsSuccess);
        Assert.Equal("store.incomplete", payment.Failure!.Code);

        // WhatsApp on without a branch WhatsApp number.
        var whatsapp = await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(false, true, true));
        Assert.False(whatsapp.IsSuccess);
        Assert.Contains("WhatsApp number", whatsapp.Failure!.Message);

        // Dine-in on without a table; with a table it succeeds, and
        // the last table then cannot be deactivated.
        var dineIn = await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(true, true, false));
        Assert.False(dineIn.IsSuccess);
        Assert.Contains("table", dineIn.Failure!.Message);
        var table = await Service().CreateTableAsync(branchId, new CreateBranchTableRequest("T1"));
        Assert.True(table.IsSuccess, table.Failure?.Message);
        Assert.True((await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(true, true, false))).IsSuccess);
        var deactivate = await Service().DeactivateTableAsync(branchId, table.Value!.Id);
        Assert.False(deactivate.IsSuccess);
        Assert.Equal("store.incomplete", deactivate.Failure!.Code);
    }

    [Fact]
    public async Task OpenBranch_WhatsAppNumberCannotBeClearedWhileChannelOn()
    {
        var branchId = await SetupOpenShopAsync();
        var withNumber = await Service().UpdateBranchAsync(branchId, new UpdateBranchRequest(
            "Main Branch", "+92 300 1234567", "+92 300 1234567", null, "Asia/Karachi"));
        Assert.True(withNumber.IsSuccess, withNumber.Failure?.Message);
        Assert.True((await Service().UpdateBranchChannelsAsync(
            branchId, new UpdateBranchChannelsRequest(false, true, true))).IsSuccess);

        var cleared = await Service().UpdateBranchAsync(branchId, new UpdateBranchRequest(
            "Main Branch", "+92 300 1234567", null, null, "Asia/Karachi"));
        Assert.False(cleared.IsSuccess);
        Assert.Equal("store.incomplete", cleared.Failure!.Code);
    }

    // ---- OB-14: manual pause ----

    [Fact]
    public async Task Pause_StopsEligibilityImmediately_ResumeRestores_AuditWritten()
    {
        var branchId = await SetupOpenShopAsync();
        var until = _time.Now.UtcDateTime.AddHours(2);

        var paused = await Service().PauseBranchAsync(branchId, new PauseBranchRequest(until));
        Assert.True(paused.IsSuccess, paused.Failure?.Message);
        Assert.Equal(StoreBranchStatus.Active, paused.Value!.Status);
        Assert.Equal(until, paused.Value.PausedUntilUtc);

        var verdict = await Resolver().GetBranchAvailabilityAsync(_tenantId, branchId, _time.Now.UtcDateTime);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsOpen);
        Assert.True(verdict.IsPaused);
        Assert.Equal(until, verdict.PausedUntilUtc);
        Assert.Equal(until, verdict.NextOpeningUtc);

        var eligibility = await Resolver().GetBranchChannelEligibilityAsync(
            _tenantId, branchId, BranchChannel.Takeaway, _time.Now.UtcDateTime);
        Assert.False(eligibility!.IsEligible);
        Assert.False(eligibility.IsOpen);

        // Setup-complete is unaffected; readiness reports the pause.
        var readiness = await Resolver().GetReadinessAsync(_tenantId, _time.Now.UtcDateTime);
        var main = Assert.Single(readiness!.Branches);
        Assert.Empty(main.Missing);
        Assert.True(main.IsPaused);
        Assert.Equal(until, main.PausedUntilUtc);

        // Public projection says paused, channels off.
        var profile = await Resolver().GetPublicProfileAsync("pause-kitchen", _time.Now.UtcDateTime);
        var publicBranch = Assert.Single(profile!.Branches);
        Assert.True(publicBranch.Availability.IsPaused);
        Assert.False(publicBranch.Availability.IsOpen);
        Assert.False(publicBranch.Channels.Takeaway);

        var resumed = await Service().ResumeBranchAsync(branchId, new ChangeBranchStatusRequest());
        Assert.True(resumed.IsSuccess, resumed.Failure?.Message);
        Assert.Null(resumed.Value!.PausedAtUtc);
        var after = await Resolver().GetBranchAvailabilityAsync(_tenantId, branchId, _time.Now.UtcDateTime);
        Assert.True(after!.IsOpen);
        Assert.False(after.IsPaused);

        var operations = await _db.AuditLogs.AsNoTracking()
            .Where(x => x.BranchId == branchId).Select(x => x.Operation).ToListAsync();
        Assert.Contains("branch.paused", operations);
        Assert.Contains("branch.resumed", operations);
    }

    [Fact]
    public async Task Pause_AutoResumesAtUntil_AndIndefiniteNeedsManualResume()
    {
        var branchId = await SetupOpenShopAsync();
        var until = _time.Now.UtcDateTime.AddHours(1);
        Assert.True((await Service().PauseBranchAsync(branchId, new PauseBranchRequest(until))).IsSuccess);

        var during = await Resolver().GetBranchAvailabilityAsync(
            _tenantId, branchId, until.AddMinutes(-1));
        Assert.True(during!.IsPaused);
        var atResume = await Resolver().GetBranchAvailabilityAsync(_tenantId, branchId, until);
        Assert.False(atResume!.IsPaused);
        Assert.True(atResume.IsOpen);

        Assert.True((await Service().PauseBranchAsync(branchId, new PauseBranchRequest(null))).IsSuccess);
        var muchLater = await Resolver().GetBranchAvailabilityAsync(
            _tenantId, branchId, _time.Now.UtcDateTime.AddDays(3));
        Assert.True(muchLater!.IsPaused);
        Assert.Null(muchLater.PausedUntilUtc);
    }

    [Fact]
    public async Task Pause_OnlyOnOpenBranch_AndUntilMustBeFuture()
    {
        var branchId = await SetupCompleteBranchAsync();
        var draft = await Service().PauseBranchAsync(branchId, new PauseBranchRequest(null));
        Assert.False(draft.IsSuccess);
        Assert.Equal("store.invalid_transition", draft.Failure!.Code);

        Assert.True((await Service().ActivateBranchAsync(branchId, new ChangeBranchStatusRequest())).IsSuccess);
        var past = await Service().PauseBranchAsync(
            branchId, new PauseBranchRequest(_time.Now.UtcDateTime.AddMinutes(-5)));
        Assert.False(past.IsSuccess);
        Assert.Equal("store.validation", past.Failure!.Code);
    }

    [Fact]
    public async Task Pause_CutsOvernightSpill()
    {
        // Direct seed: Active store+branch, Wednesday 18:00-02:00
        // overnight; Thursday 00:30 PKT (= Wed 19:30 UTC) is inside
        // the spill — paused must still read closed.
        _tenantId = Guid.NewGuid();
        var store = new Domain.Store
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Night Kitchen",
            Slug = "night-kitchen", IsPublic = true, Status = StoreStatus.Active,
            Phone = "+92 300 1234567", CreatedAtUtc = _time.Now.UtcDateTime,
        };
        var branch = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, StoreId = store.Id,
            Name = "Main", Code = "main", IsMain = true,
            Status = StoreBranchStatus.Active, TakeawayEnabled = true,
            PausedAtUtc = new DateTime(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc),
            CreatedAtUtc = _time.Now.UtcDateTime,
        };
        _db.Stores.Add(store);
        _db.Branches.Add(branch);
        _db.BranchHours.Add(new BranchHours
        {
            Id = Guid.NewGuid(), BranchId = branch.Id, DayOfWeek = DayOfWeek.Wednesday,
            OpenTime = new TimeOnly(18, 0), CloseTime = new TimeOnly(2, 0),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var spillInstant = new DateTime(2026, 12, 16, 19, 30, 0, DateTimeKind.Utc);
        var verdict = await Resolver().GetBranchAvailabilityAsync(_tenantId, branch.Id, spillInstant);
        Assert.NotNull(verdict);
        Assert.False(verdict!.IsOpen);
        Assert.True(verdict.IsPaused);
    }
}
