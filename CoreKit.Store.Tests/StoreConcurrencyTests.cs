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
/// Regression coverage for the optimistic-concurrency mapping: the Store row carries
/// a live ConcurrencyStamp token, so a write that loses a race against a concurrent
/// edit must return the module's 409 failure (store.concurrency_conflict) instead of
/// leaking DbUpdateConcurrencyException as an unhandled 500 — the Subscription
/// payment-review precedent. Same provider-selectable harness as StoreServiceTests (D-062); the conflict
/// is real, not stubbed: the service's context holds the store tracked with its
/// original stamp while a SECOND context over the same connection rotates the stamp
/// in the database, so the service's save updates zero rows and EF raises the
/// concurrency exception the mapping exists to catch.
/// </summary>
public sealed class StoreConcurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();

    public StoreConcurrencyTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service()
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"))
            }
        };
        return new StoreService(_db, _tenant, accessor, _time,
            new FakeTenantIdLookup(_knownTenants), new FakeStorePermissionChecker(allowAll: true),
            null, new FakeStoreTenantStatusChecker());
    }

    private async Task<Guid> CreateStoreAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var result = await Service().CreateStoreAsync(new CreateStoreRequest("Al Noor Restaurant", "al-noor"));
        Assert.True(result.IsSuccess);
        return tenantId;
    }

    /// <summary>Simulates the winning concurrent edit: a separate context loads the
    /// same store, changes it and rotates its concurrency stamp in the database. The
    /// service's context keeps its tracked copy with the now-stale original stamp.</summary>
    private async Task SimulateConcurrentEditAsync(Guid tenantId)
    {
        using var other = new StoreDbContext(_options, _tenant);
        var row = await other.Stores.FirstAsync(x => x.TenantId == tenantId);
        row.Name = "Concurrent Winner";
        row.ConcurrencyStamp = Guid.NewGuid();
        await other.SaveChangesAsync();
    }

    private static void AssertConcurrencyConflict(StoreResult<StoreDto> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal("store.concurrency_conflict", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Update_profile_returns_409_concurrency_conflict_instead_of_throwing()
    {
        var tenantId = await CreateStoreAsync();
        await SimulateConcurrentEditAsync(tenantId);

        var result = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Losing Edit", null, null, null, null, null, null, "PKR", "en-PK", true));

        AssertConcurrencyConflict(result);
        // The failed save wrote nothing: the winner's edit is what the database holds,
        // and because the service cleared its tracker the retry reloads and succeeds.
        var retry = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Retry Edit", null, null, null, null, null, null, "PKR", "en-PK", true));
        Assert.True(retry.IsSuccess);
        Assert.Equal("Retry Edit", retry.Value!.Name);
    }

    [Fact]
    public async Task Update_branding_returns_409_concurrency_conflict_instead_of_throwing()
    {
        var tenantId = await CreateStoreAsync();
        await SimulateConcurrentEditAsync(tenantId);

        var result = await Service().UpdateBrandingAsync(new UpdateStoreBrandingRequest(
            "https://cdn.example.com/logo.png", null));

        AssertConcurrencyConflict(result);
    }

    [Fact]
    public async Task Change_slug_returns_409_concurrency_conflict_instead_of_throwing()
    {
        var tenantId = await CreateStoreAsync();
        await SimulateConcurrentEditAsync(tenantId);

        var result = await Service().ChangeSlugAsync(new ChangeStoreSlugRequest("al-noor-revised"));

        AssertConcurrencyConflict(result);
        // The losing slug change persisted nothing: no alias was staged into the database.
        Assert.Equal(0, await _db.SlugAliases.CountAsync());
    }

    [Fact]
    public async Task Lifecycle_transition_returns_409_concurrency_conflict_instead_of_throwing()
    {
        var tenantId = await CreateStoreAsync();
        // The activation gate (STR-FR-001) runs before the save, so the store must
        // carry a business type for the concurrency outcome to be what is exercised.
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Al Noor Restaurant", null, null, null, null, null, null, "PKR", "en-PK", true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess);
        await SimulateConcurrentEditAsync(tenantId);

        var result = await Service().ActivateAsync(new ChangeStoreStatusRequest("go live"));

        AssertConcurrencyConflict(result);
    }
}
