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
/// OB-01: structured completeness codes + the Store readiness reader.
/// The reader must enumerate every gate leg with a stable code, agree
/// with the activation refusal (same evaluation), answer null for a
/// tenant with no store (foreign ≡ missing), and treat delivery coverage
/// as conditional on delivery being enabled.
/// </summary>
public sealed class StoreReadinessReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly FakeDeliveryService _delivery = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    public StoreReadinessReaderTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreResolver Reader() => new(
        _db, _tenantStatus, new StoreEntitlementGate(_entitlements), delivery: _delivery);

    private async Task<(Guid TenantId, Domain.Store Store, StoreBranch Branch)> SeedAsync(
        Action<Domain.Store>? store = null, Action<StoreBranch>? branch = null, bool hours = false)
    {
        var tenantId = Guid.NewGuid();
        var storeRow = new Domain.Store
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "Gate Kitchen",
            Slug = "gate-" + tenantId.ToString("N")[..8], IsPublic = true,
            Status = StoreStatus.Draft, CreatedAtUtc = Now,
        };
        store?.Invoke(storeRow);
        var branchRow = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeRow.Id,
            Name = "Main Branch", Code = "main", IsMain = true,
            Status = StoreBranchStatus.Draft, CreatedAtUtc = Now,
            CashAtCounterEnabled = true, CashOnDeliveryEnabled = true,
        };
        branch?.Invoke(branchRow);
        _db.Stores.Add(storeRow);
        _db.Branches.Add(branchRow);
        if (hours)
            _db.BranchHours.Add(new BranchHours
            {
                Id = Guid.NewGuid(), BranchId = branchRow.Id,
                DayOfWeek = DayOfWeek.Thursday, OpenTime = new TimeOnly(9, 0),
                CloseTime = new TimeOnly(22, 0),
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (tenantId, storeRow, branchRow);
    }

    private static void CompleteBranch(StoreBranch b)
    {
        b.Province = "Punjab"; b.District = "Lahore"; b.City = "Lahore"; b.Street = "Main Street";
        b.Latitude = 31.5204m; b.Longitude = 74.3587m;
        b.Phone = "+92 300 1234567";
        b.TakeawayEnabled = true;
    }

    [Fact]
    public async Task BareStoreAndBranch_EnumerateEveryMissingLegWithCodes()
    {
        var (tenantId, _, branch) = await SeedAsync(branch: b =>
        {
            b.CashAtCounterEnabled = false;
            b.CashOnDeliveryEnabled = false;
        });

        var readiness = await Reader().GetReadinessAsync(tenantId, Now);

        Assert.NotNull(readiness);
        Assert.Equal(new[] { StoreMissingCodes.StoreContact },
            readiness!.Missing.Select(m => m.Code));
        var main = Assert.Single(readiness.Branches);
        Assert.Equal(branch.Id, main.BranchId);
        Assert.Equal(new[]
            {
                StoreMissingCodes.BranchAddress, StoreMissingCodes.BranchPin,
                StoreMissingCodes.BranchContact, StoreMissingCodes.BranchHours,
                StoreMissingCodes.BranchChannel, StoreMissingCodes.BranchPaymentMethod,
            },
            main.Missing.Select(m => m.Code));
        Assert.False(main.IsComplete);
        Assert.False(main.DeliveryEnabled);
        Assert.Equal(branch.Id, readiness.MainBranchId);
        Assert.NotNull(readiness.MainBranchAvailability);
        Assert.False(readiness.MainBranchAvailability!.IsOpen);
        Assert.Equal(4, readiness.MainBranchChannels.Count);
        Assert.All(readiness.MainBranchChannels, c => Assert.False(c.IsEligible));
    }

    [Fact]
    public async Task CompleteBranch_NoMissingLegs_AndDeliveryOffNeedsNoCoverage()
    {
        var (tenantId, _, _) = await SeedAsync(
            store: s => s.Phone = "+92 300 1234567",
            branch: CompleteBranch, hours: true);

        var readiness = await Reader().GetReadinessAsync(tenantId, Now);

        Assert.NotNull(readiness);
        Assert.Empty(readiness!.Missing);
        var main = Assert.Single(readiness.Branches);
        Assert.Empty(main.Missing);
        Assert.True(main.IsComplete);
    }

    [Fact]
    public async Task DeliveryEnabledWithoutArea_AddsCoverageLeg_ActiveZoneClearsIt()
    {
        var (tenantId, _, branch) = await SeedAsync(
            store: s => s.Phone = "+92 300 1234567",
            branch: CompleteBranch, hours: true);
        _delivery.Set(branch.Id, enabled: true, radius: null);

        var missing = await Reader().GetReadinessAsync(tenantId, Now);
        Assert.Equal(new[] { StoreMissingCodes.BranchDeliveryCoverage },
            Assert.Single(missing!.Branches).Missing.Select(m => m.Code));
        Assert.True(Assert.Single(missing.Branches).DeliveryEnabled);

        _delivery.Set(branch.Id, enabled: true, radius: 5m);
        var covered = await Reader().GetReadinessAsync(tenantId, Now);
        Assert.Empty(Assert.Single(covered!.Branches).Missing);
    }

    [Fact]
    public async Task NoStore_AnswersNull_ForeignTenantIndistinguishable()
    {
        var (tenantId, _, _) = await SeedAsync();
        Assert.Null(await Reader().GetReadinessAsync(Guid.NewGuid(), Now));
        Assert.NotNull(await Reader().GetReadinessAsync(tenantId, Now));
    }

    [Fact]
    public async Task ReaderCodes_AgreeWithActivationRefusalWording()
    {
        // Gate/readiness agreement: every phrase the reader names appears
        // verbatim in the store.incomplete refusal for the same branch.
        var (tenantId, _, branch) = await SeedAsync();
        _tenant.Id = tenantId;
        var readiness = await Reader().GetReadinessAsync(tenantId, Now);
        var phrases = Assert.Single(readiness!.Branches).Missing.Select(m => m.Message).ToArray();
        Assert.NotEmpty(phrases);

        var service = new StoreService(
            _db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()),
            new TestTime { Now = new DateTimeOffset(Now) },
            new FakeTenantIdLookup(new HashSet<Guid> { tenantId }),
            new FakeStorePermissionChecker(allowAll: true),
            new StoreEntitlementGate(_entitlements), _tenantStatus, delivery: _delivery);
        var refused = await service.ActivateBranchAsync(branch.Id, new ChangeBranchStatusRequest());

        Assert.False(refused.IsSuccess);
        Assert.Equal("store.incomplete", refused.Failure!.Code);
        foreach (var phrase in phrases)
            Assert.Contains(phrase, refused.Failure.Message);
    }
}
