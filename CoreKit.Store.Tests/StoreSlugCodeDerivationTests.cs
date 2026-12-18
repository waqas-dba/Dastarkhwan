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
/// OB-11 slug/code derivation fallback: a DERIVED store slug / branch code
/// never blocks creation (long names truncate at a hyphen boundary to 80,
/// short/non-Latin names fall back, reserved derived words suffix, derived
/// branch-code collisions suffix), while EXPLICIT slugs/codes stay strict
/// (invalid/reserved/taken refused with their dedicated codes) and a
/// slug_taken refusal names a suggested available slug.
/// </summary>
public sealed class StoreSlugCodeDerivationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private TestHttpContextAccessor? _accessor;

    public StoreSlugCodeDerivationTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _entitlements.ScriptNumeric("store.max_branches", 10);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service() => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), new FakeStoreTenantStatusChecker());

    private Guid NewTenant()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        return tenantId;
    }

    private async Task<StoreDto> CreateStoreAsync(string name, string? slug = null)
    {
        NewTenant();
        var result = await Service().CreateStoreAsync(new CreateStoreRequest(name, slug));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    [Fact]
    public async Task Long_store_name_truncates_derived_slug_at_a_hyphen_boundary()
    {
        var name = string.Join(' ', Enumerable.Repeat("restaurant", 12)); // 131 chars
        var store = await CreateStoreAsync(name);
        Assert.True(store.Slug.Length <= 80, store.Slug);
        Assert.False(store.Slug.EndsWith('-'));
        // Whole words only: every segment is the full word, never a cut one.
        Assert.All(store.Slug.Split('-'), part => Assert.Equal("restaurant", part));
    }

    [Fact]
    public async Task Non_latin_and_short_store_names_fall_back_instead_of_refusing()
    {
        var urdu = await CreateStoreAsync("دسترخوان ہوٹل");
        Assert.Equal("shop", urdu.Slug);

        var shortName = await CreateStoreAsync("AB");
        Assert.Equal("shop-ab", shortName.Slug);
    }

    [Fact]
    public async Task Reserved_derived_store_slug_is_suffixed_not_refused()
    {
        var store = await CreateStoreAsync("Admin");
        Assert.Equal("admin-shop", store.Slug);
    }

    [Fact]
    public async Task Explicit_invalid_and_reserved_slugs_stay_refused()
    {
        NewTenant();
        var invalid = await Service().CreateStoreAsync(new CreateStoreRequest("Good Name", "ab"));
        Assert.False(invalid.IsSuccess);
        Assert.Equal("store.slug_invalid", invalid.Failure!.Code);

        NewTenant();
        var reserved = await Service().CreateStoreAsync(new CreateStoreRequest("Good Name", "admin"));
        Assert.False(reserved.IsSuccess);
        Assert.Equal("store.slug_reserved", reserved.Failure!.Code);
    }

    [Fact]
    public async Task Slug_taken_refusal_suggests_an_available_slug()
    {
        await CreateStoreAsync("Al Noor", "al-noor");
        await CreateStoreAsync("Al Noor Two", "al-noor-2");

        NewTenant();
        var taken = await Service().CreateStoreAsync(new CreateStoreRequest("Al Noor"));
        Assert.False(taken.IsSuccess);
        Assert.Equal("store.slug_taken", taken.Failure!.Code);
        Assert.Contains("al-noor-3", taken.Failure.Message);

        // The suggestion really is available.
        var accepted = await Service().CreateStoreAsync(new CreateStoreRequest("Al Noor", "al-noor-3"));
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
    }

    [Fact]
    public async Task Branch_derived_code_falls_back_and_suffixes_on_collision()
    {
        await CreateStoreAsync("Branch Fallback Kitchen", "branch-fallback-kitchen");

        var urdu = await Service().CreateBranchAsync(new CreateBranchRequest("شاخ"));
        Assert.True(urdu.IsSuccess, urdu.Failure?.Message);
        Assert.Equal("branch", urdu.Value!.Code);

        var urduAgain = await Service().CreateBranchAsync(new CreateBranchRequest("دوسری شاخ"));
        Assert.True(urduAgain.IsSuccess, urduAgain.Failure?.Message);
        Assert.Equal("branch-2", urduAgain.Value!.Code);

        var first = await Service().CreateBranchAsync(new CreateBranchRequest("Clifton"));
        Assert.Equal("clifton", first.Value!.Code);
        var duplicateName = await Service().CreateBranchAsync(new CreateBranchRequest("Clifton"));
        Assert.True(duplicateName.IsSuccess, duplicateName.Failure?.Message);
        Assert.Equal("clifton-2", duplicateName.Value!.Code);
    }

    [Fact]
    public async Task Long_branch_name_truncates_derived_code()
    {
        await CreateStoreAsync("Long Branch Kitchen", "long-branch-kitchen");
        var name = string.Join(' ', Enumerable.Repeat("branch", 20));
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest(name));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        Assert.True(branch.Value!.Code.Length <= 80, branch.Value.Code);
        Assert.All(branch.Value.Code.Split('-'), part => Assert.Equal("branch", part));
    }

    [Fact]
    public async Task Explicit_branch_code_stays_strict()
    {
        await CreateStoreAsync("Strict Code Kitchen", "strict-code-kitchen");
        var created = await Service().CreateBranchAsync(new CreateBranchRequest("DHA", "dha"));
        Assert.True(created.IsSuccess, created.Failure?.Message);

        var taken = await Service().CreateBranchAsync(new CreateBranchRequest("Other", "dha"));
        Assert.False(taken.IsSuccess);
        Assert.Equal("store.branch_code_taken", taken.Failure!.Code);

        var reserved = await Service().CreateBranchAsync(new CreateBranchRequest("Other", "admin"));
        Assert.False(reserved.IsSuccess);
        Assert.Equal("store.branch_code_reserved", reserved.Failure!.Code);

        var invalid = await Service().CreateBranchAsync(new CreateBranchRequest("Other", "ab"));
        Assert.False(invalid.IsSuccess);
        Assert.Equal("store.validation", invalid.Failure!.Code);
    }
}
