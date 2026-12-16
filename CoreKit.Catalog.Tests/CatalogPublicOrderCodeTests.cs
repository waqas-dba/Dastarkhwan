using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Public order codes (D-123, B-01): the public menu's DTOs carry an opaque
/// OrderCode per item/variant/modifier — the position of the option in the
/// published version the menu was read from — and ICatalogPublicOrderResolver
/// turns those codes back into the Guid line set the existing validator
/// prices. Codes from a republished (stale) version refuse as
/// catalog.order_code_stale; malformed or cross-item codes refuse as
/// catalog.order_code_invalid; no Guid ever appears on the public DTOs.
/// </summary>
public sealed class CatalogPublicOrderCodeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogPublicOrderCodeTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task<CatalogScenario> BuildAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        return scenario;
    }

    [Fact]
    public async Task The_public_menu_carries_positional_order_codes_and_no_guids()
    {
        var s = await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");

        Assert.NotNull(menu);
        // The unsectioned fries lead the projection (section 0); the Burgers
        // section follows (section 1) — the codes name exactly those positions.
        var fries = Assert.Single(Assert.Single(menu!.Sections, x => x.Name is null).Items);
        Assert.Equal("1-0.0", fries.OrderCode);
        var burger = Assert.Single(Assert.Single(menu.Sections, x => x.Name == "Burgers").Items);
        Assert.Equal("1-1.0", burger.OrderCode);
        Assert.Equal("1-1.0/v0", Assert.Single(burger.Variants).OrderCode);
        var extras = burger.ModifierGroups[0];
        Assert.Equal("1-1.0/m0.0", extras.Modifiers[0].OrderCode);
        Assert.Equal("1-1.0/m0.1", extras.Modifiers[1].OrderCode);
        Assert.Equal("1-1.0/m1.0", Assert.Single(burger.ModifierGroups[1].Modifiers).OrderCode);

        // ST-09 discipline preserved: the serialized public menu contains no
        // internal Guid anywhere.
        var json = JsonSerializer.Serialize(menu);
        Assert.DoesNotContain(s.BurgerItemId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(s.LargeVariantId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(s.CheeseId.ToString(), json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Menu_codes_resolve_to_guid_lines_that_the_validator_prices()
    {
        var s = await BuildAsync();
        var resolver = Resolver();
        var menu = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var burger = Assert.Single(Assert.Single(menu!.Sections, x => x.Name == "Burgers").Items);

        // The customer echoes back exactly what the menu issued: the item
        // code, the Large variant code, and the cheese + cola modifier codes.
        var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, s.BranchB,
            new[]
            {
                new CatalogPublicOrderLineRequest(burger.OrderCode,
                    Assert.Single(burger.Variants).OrderCode,
                    new[]
                    {
                        burger.ModifierGroups[0].Modifiers[0].OrderCode,
                        burger.ModifierGroups[1].Modifiers[0].OrderCode
                    },
                    Quantity: 2)
            }));

        Assert.True(resolution.IsResolved, resolution.FailureCode);
        var line = Assert.Single(resolution.Lines);
        Assert.Equal(s.BurgerItemId, line.MenuItemId);
        Assert.Equal(s.LargeVariantId, line.VariantId);
        Assert.Equal(new[] { s.CheeseId, s.ColaId }, line.ModifierIds);
        Assert.Equal(2, line.Quantity);

        // The resolved line set feeds the EXISTING validator funnel unchanged:
        // variant price replaces (650) + cheese (80) + cola (60) = 790 a unit.
        var validation = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            s.TenantId, s.StoreId, s.BranchB, CatalogChannel.Takeaway, resolution.Lines));
        Assert.True(validation.IsValid, validation.FailureCode);
        Assert.Equal(790m, Assert.Single(validation.Lines).UnitPrice);
        Assert.Equal(1580m, validation.Total);
    }

    [Fact]
    public async Task Codes_minted_before_a_republish_refuse_as_stale()
    {
        var s = await BuildAsync();
        var resolver = Resolver();
        var menu = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var burger = Assert.Single(Assert.Single(menu!.Sections, x => x.Name == "Burgers").Items);
        var staleCode = burger.OrderCode;

        // Republish: the same fries-only content lands as version 2 and the
        // menu's pointer flips to it (the publish operation's storage half).
        // The item names the real fries product, as publish writes it:
        // since permanent deletion (2026-12-16) a snapshot item whose
        // product no longer exists reads as deleted.
        var friesProductId = await _db.MenuItems.IgnoreQueryFilters()
            .Where(x => x.Id == s.FriesItemId).Select(x => x.ProductId).SingleAsync();
        var republished = new CatalogPublishedContent(
            SourceDraftVersion: 2,
            Sections: Array.Empty<CatalogPublishedSection>(),
            UnsectionedItems: new[]
            {
                new CatalogPublishedItem(s.FriesItemId, friesProductId, "Fries", null, null, ItemPrice: 200m, ProductBasePrice: null, Currency: "PKR", IsAvailable: true, DineIn: true, Takeaway: true, WhatsAppOrdering: true, Delivery: false, Variants: Array.Empty<CatalogPublishedVariant>(), ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(), BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>())
            },
            BranchIds: Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, s.TenantId, s.StoreId, s.MenuId, republished, _time, _actor, version: 2);

        // The v1 burger code refuses as STALE — never re-interpreted against
        // the new menu (where position 1.0 no longer even exists).
        var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, s.BranchB,
            new[] { new CatalogPublicOrderLineRequest(staleCode, null, Array.Empty<string>(), 1) }));
        Assert.False(resolution.IsResolved);
        Assert.Equal("catalog.order_code_stale", resolution.FailureCode);

        // And the NEW menu's codes (version 2) resolve normally.
        var fresh = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, s.BranchB,
            new[] { new CatalogPublicOrderLineRequest("2-0.0", null, Array.Empty<string>(), 1) }));
        Assert.True(fresh.IsResolved, fresh.FailureCode);
        Assert.Equal(s.FriesItemId, Assert.Single(fresh.Lines).MenuItemId);
    }

    [Fact]
    public async Task Malformed_out_of_range_and_cross_item_codes_fail_invalid()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        async Task<string?> FailureOf(string itemCode, string? variantCode = null, params string[] modifierCodes)
        {
            var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
                s.TenantId, s.StoreId, s.BranchB,
                new[] { new CatalogPublicOrderLineRequest(itemCode, variantCode, modifierCodes, 1) }));
            Assert.False(resolution.IsResolved);
            return resolution.FailureCode;
        }

        Assert.Equal("catalog.order_code_invalid", await FailureOf("not-a-code"));
        Assert.Equal("catalog.order_code_invalid", await FailureOf("1-9.9"));
        // A variant code riding on an item that has no variants (the fries).
        Assert.Equal("catalog.order_code_invalid", await FailureOf("1-0.0", "1-0.0/v0"));
        // A burger modifier code presented against the fries item code.
        Assert.Equal("catalog.order_code_invalid", await FailureOf("1-0.0", null, "1-1.0/m0.0"));
        // A variant index beyond the item's variants.
        Assert.Equal("catalog.order_code_invalid", await FailureOf("1-1.0", "1-1.0/v7"));
    }

    [Fact]
    public async Task Store_wide_menu_codes_resolve_without_a_branch()
    {
        var s = await BuildAsync();
        var resolver = Resolver();
        var menu = await resolver.GetPublicMenuAsync("al-noor");
        var fries = Assert.Single(Assert.Single(menu!.Sections, x => x.Name is null).Items);

        var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, BranchId: null,
            new[] { new CatalogPublicOrderLineRequest(fries.OrderCode, null, Array.Empty<string>(), 3) }));

        Assert.True(resolution.IsResolved, resolution.FailureCode);
        var line = Assert.Single(resolution.Lines);
        Assert.Equal(s.FriesItemId, line.MenuItemId);
        Assert.Equal(3, line.Quantity);
    }
}
