using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// The Order module's validation contract (CAT-11): existence, ownership,
/// published state, availability composition, variant/modifier validity,
/// selection rules, channel applicability and the server-computed price —
/// all against the published snapshot, never the draft. The client's price is
/// never an input. COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class CatalogOrderValidatorTests : IDisposable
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

    public CatalogOrderValidatorTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, new FakeSubscriptionEntitlementReader(), _stores);

    private Task<CatalogScenario> BuildAsync(bool publish = true)
        => CatalogSeed.BuildAsync(_db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish);

    private static CatalogOrderValidationRequest Request(
        CatalogScenario s, Guid? branchId, CatalogChannel channel, params CatalogOrderLineRequest[] lines)
        => new(s.TenantId, s.StoreId, branchId, channel, lines);

    [Fact]
    public async Task A_valid_order_is_priced_by_the_server_variant_replaces_deltas_add()
    {
        var s = await BuildAsync();
        var result = await Resolver().ValidateAsync(Request(s, null, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                new[] { s.CheeseId, s.ColaId }, 2)));

        Assert.True(result.IsValid);
        var line = Assert.Single(result.Lines);
        // Variant 650 replaces the base; cheese 80 + cola 60 add: 790 × 2.
        Assert.Equal(790m, line.UnitPrice);
        Assert.Equal(1580m, line.LineTotal);
        Assert.Equal(1580m, result.Total);
        Assert.Equal("PKR", result.Currency);
    }

    [Fact]
    public async Task Branch_context_prices_through_the_branch_override()
    {
        var s = await BuildAsync();
        var result = await Resolver().ValidateAsync(Request(s, s.BranchB, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)));

        Assert.True(result.IsValid);
        // Branch B's override (500) outranks the placement price (200).
        Assert.Equal(500m, Assert.Single(result.Lines).UnitPrice);
    }

    [Fact]
    public async Task A_branch_availability_override_makes_the_item_unavailable_there()
    {
        var s = await BuildAsync();
        var result = await Resolver().ValidateAsync(Request(s, s.BranchC, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.item_unavailable", result.FailureCode);
    }

    [Fact]
    public async Task Unknown_items_variants_and_modifiers_fail_with_their_codes()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        var item = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(Guid.NewGuid(), null, Array.Empty<Guid>(), 1)));
        Assert.Equal("catalog.item_not_found", item.FailureCode);

        var noVariant = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, null, new[] { s.ColaId }, 1)));
        Assert.Equal("catalog.variant_required", noVariant.FailureCode);

        var badVariant = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, Guid.NewGuid(), new[] { s.ColaId }, 1)));
        Assert.Equal("catalog.variant_invalid", badVariant.FailureCode);

        var badModifier = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                new[] { Guid.NewGuid(), s.ColaId }, 1)));
        Assert.Equal("catalog.modifier_invalid", badModifier.FailureCode);

        var duplicated = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                new[] { s.CheeseId, s.CheeseId, s.ColaId }, 1)));
        Assert.Equal("catalog.modifier_invalid", duplicated.FailureCode);
    }

    [Fact]
    public async Task Selection_rules_are_enforced_per_group()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        // The required Drink group (min 1) with no drink chosen.
        var missing = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                new[] { s.CheeseId }, 1)));
        Assert.Equal("catalog.selection_rules", missing.FailureCode);

        // Extras allows at most 2 — cheese + fries + (cola is another group, so
        // this is exactly 2 extras and 1 drink: valid)…
        var atMax = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, s.LargeVariantId,
                new[] { s.CheeseId, s.FriesModifierId, s.ColaId }, 1)));
        Assert.True(atMax.IsValid);
    }

    [Fact]
    public async Task Channel_applicability_is_a_distinct_failure()
    {
        var s = await BuildAsync();
        // The fries placement does not offer Delivery.
        var result = await Resolver().ValidateAsync(Request(s, null, CatalogChannel.Delivery,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.channel_not_offered", result.FailureCode);
    }

    [Fact]
    public async Task An_unpublished_store_fails_as_menu_not_published_and_a_foreign_store_owns_nothing()
    {
        var s = await BuildAsync(publish: false);
        var resolver = Resolver();

        var unpublished = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1)));
        Assert.Equal("catalog.menu_not_published", unpublished.FailureCode);

        // Ownership: the same line under another tenant/store validates nothing.
        var foreign = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            Guid.NewGuid(), Guid.NewGuid(), null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1) }));
        Assert.False(foreign.IsValid);
        Assert.Equal("catalog.menu_not_published", foreign.FailureCode);
    }

    [Fact]
    public async Task A_fabricated_branch_id_cannot_price_through_another_branchs_overrides()
    {
        var s = await BuildAsync();
        // A random branch id is not a branch of this store: ownership fails
        // closed before any menu or price is consulted.
        var result = await Resolver().ValidateAsync(Request(s, Guid.NewGuid(), CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)));

        Assert.False(result.IsValid);
        Assert.Equal("catalog.branch_not_found", result.FailureCode);
    }

    [Fact]
    public async Task An_empty_order_and_a_zero_quantity_fail_cleanly()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        var empty = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn));
        Assert.Equal("catalog.empty_order", empty.FailureCode);

        var zero = await resolver.ValidateAsync(Request(s, null, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 0)));
        Assert.Equal("catalog.invalid_quantity", zero.FailureCode);
    }
}
