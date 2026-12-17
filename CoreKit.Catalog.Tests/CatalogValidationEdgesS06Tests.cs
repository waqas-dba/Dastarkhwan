using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Validation;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// S-06 (audit L1-14 + L4-05): CatalogResolver's entitlement reads fail
/// closed — a throwing reader answers the one generic null, never a 500
/// that signals the store lookup succeeded — and the resolver's own
/// modifier/code inputs are capped so a fuzzed line cannot demand
/// unbounded resolution/selection work. The reorder validator likewise
/// answers a plain failure, not a throw, on null entries.
/// </summary>
public sealed class CatalogValidationEdgesS06Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogValidationEdgesS06Tests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<CatalogScenario> BuildAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        return scenario;
    }

    /// <summary>An entitlement reader whose backing store is down.</summary>
    private sealed class ThrowingEntitlementReader : ISubscriptionEntitlementReader
    {
        public Task<EffectiveEntitlementDto> GetEntitlementAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new InvalidOperationException("subscription store unavailable");

        public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new InvalidOperationException("subscription store unavailable");

        public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
            => throw new InvalidOperationException("subscription store unavailable");

        public Task<bool> IsWithinLimitAsync(
            Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
            => throw new InvalidOperationException("subscription store unavailable");

        public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
            => throw new InvalidOperationException("subscription store unavailable");
    }

    [Fact]
    public async Task Entitlement_reader_failure_answers_null_not_500()
    {
        var s = await BuildAsync();
        var resolver = new CatalogResolver(_db, _lookup, new ThrowingEntitlementReader(), _stores);

        // Public menu: the identical null an unknown/unentitled store gets.
        Assert.Null(await resolver.GetPublicMenuAsync("al-noor"));
        Assert.Null(await resolver.GetPublicBranchMenuAsync("al-noor", "main"));

        // Table-token menu: same oracle-free null.
        Assert.Null(await resolver.GetTableTokenMenuAsync(
            s.TenantId, s.StoreId, "Al Noor", s.BranchB, "main", "Main Branch"));

        // And the healthy reader still serves — the guard changed nothing
        // for a working entitlement leg.
        Assert.NotNull(await new CatalogResolver(_db, _lookup, _entitlements, _stores)
            .GetPublicMenuAsync("al-noor"));
    }

    [Fact]
    public async Task Oversize_modifier_code_lists_and_codes_refuse_as_invalid()
    {
        var s = await BuildAsync();
        var resolver = new CatalogResolver(_db, _lookup, _entitlements, _stores);
        var menu = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var burger = Assert.Single(Assert.Single(menu!.Sections, x => x.Name == "Burgers").Items);

        async Task<CatalogPublicOrderResolution> Resolve(CatalogPublicOrderLineRequest line)
            => await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
                s.TenantId, s.StoreId, s.BranchB, new[] { line }));

        // 51 repeated modifier codes: capped before resolution work.
        var many = await Resolve(new CatalogPublicOrderLineRequest(
            burger.OrderCode, null,
            Enumerable.Range(0, 51).Select(_ => burger.ModifierGroups[0].Modifiers[0].OrderCode).ToArray(),
            Quantity: 1));
        Assert.False(many.IsResolved);
        Assert.Equal("catalog.order_code_invalid", many.FailureCode);

        // Oversize item / variant / modifier codes.
        var oversize = new string('1', 65);
        Assert.False((await Resolve(new CatalogPublicOrderLineRequest(
            oversize, null, Array.Empty<string>(), 1))).IsResolved);
        Assert.False((await Resolve(new CatalogPublicOrderLineRequest(
            burger.OrderCode, oversize, Array.Empty<string>(), 1))).IsResolved);
        Assert.False((await Resolve(new CatalogPublicOrderLineRequest(
            burger.OrderCode, null, new[] { oversize }, 1))).IsResolved);

        // Null line / null code entry stay plain refusals.
        var nullLine = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, s.BranchB, new CatalogPublicOrderLineRequest[] { null! }));
        Assert.False(nullLine.IsResolved);
        Assert.False((await Resolve(new CatalogPublicOrderLineRequest(
            burger.OrderCode, null, new string[] { null! }, 1))).IsResolved);
    }

    [Fact]
    public async Task Oversize_modifier_id_lists_refuse_as_modifier_invalid()
    {
        var s = await BuildAsync();
        var resolver = new CatalogResolver(_db, _lookup, _entitlements, _stores);

        var result = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            s.TenantId, s.StoreId, s.BranchB, CatalogChannel.Takeaway,
            new[]
            {
                new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                    Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray(), 1)
            }));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.modifier_invalid", result.FailureCode);
    }

    [Fact]
    public void Reorder_with_null_entries_fails_validation_not_throws()
    {
        var validator = new ReorderCatalogMenuRequestValidator();

        var nullEntry = validator.Validate(new ReorderCatalogMenuRequest(
            Array.Empty<Guid>(), new ReorderCatalogMenuSectionItems[] { null! }));
        Assert.False(nullEntry.IsValid);

        var nullItemIds = validator.Validate(new ReorderCatalogMenuRequest(
            Array.Empty<Guid>(),
            new[] { new ReorderCatalogMenuSectionItems(Guid.NewGuid(), null!) }));
        Assert.False(nullItemIds.IsValid);
    }
}
