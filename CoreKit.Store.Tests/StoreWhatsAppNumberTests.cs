using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// WhatsApp number normalization at save (public-ordering program, audit
/// S7): a supplied store/branch WhatsApp number must be a Pakistani
/// mobile and is stored canonical (+92…), so the wa.me order handoff
/// (D-138) can always compose digits from it — a number saved as typed
/// ("0300 1234567") previously broke the handoff silently. Blank stays
/// valid everywhere: a branch without its own number inherits the
/// store's (D-048), and a store without one simply has no WhatsApp
/// handoff. The plain contact phone keeps the plausibility rule (it
/// may be a landline). Same harness shape as StoreBranchServiceTests.
/// </summary>
public sealed class StoreWhatsAppNumberTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;
    private int _setupCount;

    public StoreWhatsAppNumberTests()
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
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private async Task SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 3);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-wa-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
    }

    private static UpdateStoreProfileRequest Profile(string? whatsApp, string? phone = null) => new(
        "Karachi Kitchen", null, null, phone, whatsApp, null, null, "PKR", "en-PK", IsPublic: true);

    // -- The normalization rule itself ------------------------------------

    [Theory]
    [InlineData("03001234567", "+923001234567")]
    [InlineData("0300 1234567", "+923001234567")]
    [InlineData("0300-1234567", "+923001234567")]
    [InlineData("+92 300 1234567", "+923001234567")]
    [InlineData("+923001234567", "+923001234567")]
    [InlineData("923001234567", "+923001234567")]
    [InlineData("(+92) 300 1234567", "+923001234567")]
    public void Normalize_AcceptedSpellings_Canonicalize(string input, string expected)
        => Assert.Equal(expected, StoreWhatsAppNumber.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("call-me-maybe")]
    [InlineData("02134567890")] // landline: national number must start with 3
    [InlineData("+1 415 555 0132")] // foreign number
    [InlineData("0300123456")] // too short
    [InlineData("030012345678")] // too long
    public void Normalize_BlankOrUnusable_IsNull(string? input)
        => Assert.Null(StoreWhatsAppNumber.Normalize(input));

    // -- Store profile save ------------------------------------------------

    [Theory]
    [InlineData("0300 1234567")]
    [InlineData("03001234567")]
    [InlineData("+92 300 1234567")]
    public async Task Profile_WhatsApp_IsStoredCanonical(string supplied)
    {
        await SetupAsync();
        var updated = await Service().UpdateProfileAsync(Profile(supplied));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        // '+' followed by digits only — exactly what the wa.me composer
        // accepts, so the handoff can never break on a saved number.
        Assert.Equal("+923001234567", updated.Value!.WhatsAppNumber);
    }

    [Fact]
    public async Task Profile_WhatsApp_Garbage_RefusedWithClearMessage()
    {
        await SetupAsync();
        var updated = await Service().UpdateProfileAsync(Profile("not-a-number"));
        Assert.False(updated.IsSuccess);
        Assert.Equal("store.validation", updated.Failure!.Code);
        Assert.Equal(
            "The WhatsApp number must be a valid Pakistani mobile number (for example 0300 1234567).",
            updated.Failure.Message);
    }

    [Fact]
    public async Task Profile_WhatsApp_Blank_StaysAllowed_AndPhoneMayBeLandline()
    {
        await SetupAsync();
        var updated = await Service().UpdateProfileAsync(Profile(whatsApp: "  ", phone: "021 34567890"));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Null(updated.Value!.WhatsAppNumber);
        Assert.Equal("021 34567890", updated.Value.Phone);
    }

    // -- Branch save --------------------------------------------------------

    [Fact]
    public async Task Branch_WhatsApp_IsStoredCanonical_OnCreateAndUpdate()
    {
        await SetupAsync();
        var created = await Service().CreateBranchAsync(
            new CreateBranchRequest("Main Branch", WhatsAppNumber: "0321 7778888"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal("+923217778888", created.Value!.WhatsAppNumber);
        Assert.Equal("+923217778888", created.Value.ResolvedWhatsAppNumber);

        var updated = await Service().UpdateBranchAsync(created.Value.Id,
            new UpdateBranchRequest("Main Branch", null, "0300-9998888", null, null));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal("+923009998888", updated.Value!.WhatsAppNumber);
    }

    [Fact]
    public async Task Branch_WhatsApp_Garbage_RefusedWithClearMessage()
    {
        await SetupAsync();
        var created = await Service().CreateBranchAsync(
            new CreateBranchRequest("Main Branch", WhatsAppNumber: "12345"));
        Assert.False(created.IsSuccess);
        Assert.Equal("store.validation", created.Failure!.Code);
        Assert.Equal(
            "The branch WhatsApp number must be a valid Pakistani mobile number (for example 0300 1234567).",
            created.Failure.Message);
    }

    [Fact]
    public async Task Branch_WhatsApp_Empty_StaysUnset_NoStoreFallback_C_A07()
    {
        await SetupAsync();
        Assert.True((await Service().UpdateProfileAsync(Profile("0300 1234567"))).IsSuccess);

        var created = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Null(created.Value!.WhatsAppNumber);
        Assert.Null(created.Value.ResolvedWhatsAppNumber); // C-A07
    }
}
