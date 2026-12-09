using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// D-115 (N-17): the order-size caps on the validator path. Without them an
/// int.MaxValue quantity flowed into unit × quantity multiplication and
/// overflowed decimal into a 500. Unreasonable quantity / line count now
/// fail validation (catalog.invalid_quantity / catalog.too_many_lines),
/// which Orders surfaces as a 400-class failure. The caps themselves —
/// 100 lines, 1,000 per line — stay valid.
/// </summary>
public sealed class CatalogOrderValidatorCapTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogOrderValidatorCapTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, new FakeSubscriptionEntitlementReader(), _stores);

    private Task<CatalogScenario> BuildAsync()
        => CatalogSeed.BuildAsync(_db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: true);

    private static CatalogOrderValidationRequest Request(CatalogScenario s, params CatalogOrderLineRequest[] lines)
        => new(s.TenantId, s.StoreId, null, CatalogChannel.Takeaway, lines);

    [Fact]
    public async Task A_quantity_above_the_cap_is_invalid_quantity()
    {
        var s = await BuildAsync();

        var result = await Resolver().ValidateAsync(Request(s,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), CatalogResolver.MaxLineQuantity + 1)));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.invalid_quantity", result.FailureCode);
    }

    [Fact]
    public async Task An_int_max_quantity_is_invalid_quantity_not_an_overflow()
    {
        var s = await BuildAsync();

        var result = await Resolver().ValidateAsync(Request(s,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), int.MaxValue)));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.invalid_quantity", result.FailureCode);
    }

    [Fact]
    public async Task More_lines_than_the_cap_is_too_many_lines()
    {
        var s = await BuildAsync();
        var lines = Enumerable.Range(0, CatalogResolver.MaxOrderLines + 1)
            .Select(_ => new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1))
            .ToArray();

        var result = await Resolver().ValidateAsync(Request(s, lines));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.too_many_lines", result.FailureCode);
    }

    [Fact]
    public async Task Quantities_and_line_counts_at_the_caps_still_validate()
    {
        var s = await BuildAsync();

        var result = await Resolver().ValidateAsync(Request(s,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), CatalogResolver.MaxLineQuantity)));

        Assert.True(result.IsValid);
        Assert.Equal(CatalogResolver.MaxLineQuantity, Assert.Single(result.Lines).Quantity);
    }
}
