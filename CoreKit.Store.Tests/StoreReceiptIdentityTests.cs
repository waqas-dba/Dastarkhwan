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
/// The staff-receipt identity seam that STAYS in Store after the
/// D-173 Printing extraction: IBranchResolver.
/// GetBranchReceiptIdentityAsync (logo/phones/formatted address/
/// timezone), composed by the Orders bill page and, through
/// Integration, by Printing's receipt document. The branch print
/// POLICY tests moved to CoreKit.Printing.Tests with the policy.
/// </summary>
public sealed class StoreReceiptIdentityTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreReceiptIdentityTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;

    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service() => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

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

    [Fact]
    public async Task The_receipt_identity_resolver_formats_the_branch_address()
    {
        var (tenantId, branch) = await SetupAsync();
        // Store identity + branch contacts/address through the real
        // operations where they exist; logo/phone are profile fields
        // set on the row directly (no dedicated test operation).
        var storeRow = await _db.Stores.IgnoreQueryFilters().FirstAsync(x => x.TenantId == tenantId);
        storeRow.LogoUrl = "https://example.test/logo.png";
        storeRow.Phone = "02134567890";
        await _db.SaveChangesAsync();
        Assert.True((await Service().UpdateBranchAsync(branch.Id,
            new UpdateBranchRequest("Main Branch", "03009998888", null, null, null))).IsSuccess);
        Assert.True((await Service().UpdateBranchAddressAsync(branch.Id,
            new UpdateBranchAddressRequest(new StoreBranchAddressDto(
                "PK", "Sindh", "Karachi East", "Karachi", "Gulshan-e-Iqbal",
                "Main University Road", "Shop 4", "Near the old bus adda", "75300")))).IsSuccess);

        var resolver = new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
        var identity = await ((IBranchResolver)resolver)
            .GetBranchReceiptIdentityAsync(tenantId, branch.Id);

        Assert.NotNull(identity);
        Assert.Equal("https://example.test/logo.png", identity!.StoreLogoUrl);
        Assert.Equal("02134567890", identity.StorePhone);
        Assert.Equal("03009998888", identity.BranchPhone);
        Assert.Equal(
            "Shop 4, Main University Road, Gulshan-e-Iqbal, Near the old bus adda, " +
            "Karachi, Karachi East, Sindh, 75300",
            identity.BranchAddress);
        Assert.Equal("Asia/Karachi", identity.BranchTimezone);

        // A foreign tenant answers null, exactly like a missing branch.
        Assert.Null(await ((IBranchResolver)resolver)
            .GetBranchReceiptIdentityAsync(Guid.NewGuid(), branch.Id));
    }
}
