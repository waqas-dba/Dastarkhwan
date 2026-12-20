using System.Text.Json;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Validation;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Product-wise discount (owner directive 2026-12-15): percentage/fixed
/// discount on the variant-or-base leg, modifiers never discounted,
/// frozen into the published snapshot, projected discounted with
/// undiscounted originals on the public and staff menus, and charged by
/// order validation at the displayed number. COMPILE-VERIFIED ONLY in
/// the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogProductDiscountTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogProductDiscountTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    // --- Pure pricing -------------------------------------------------------

    [Fact]
    public void ApplyDiscount_PercentageFixedClampAndDisabled()
    {
        (decimal Price, bool Enabled, CatalogDiscountType? Type, decimal? Value, decimal Expected)[] cases =
        {
            (1000m, true, CatalogDiscountType.Percentage, 20m, 800m),
            (1000m, true, CatalogDiscountType.Percentage, 100m, 0m),
            (1000m, true, CatalogDiscountType.FixedAmount, 150m, 850m),
            // A fixed discount may exceed the leg: pricing clamps at zero.
            (200m, true, CatalogDiscountType.FixedAmount, 250m, 0m),
            // Disabled / incomplete / non-positive discounts never move the price.
            (1000m, false, CatalogDiscountType.Percentage, 20m, 1000m),
            (1000m, true, null, 20m, 1000m),
            (1000m, true, CatalogDiscountType.Percentage, null, 1000m),
            (1000m, true, CatalogDiscountType.Percentage, 0m, 1000m),
            (1000m, true, CatalogDiscountType.FixedAmount, -50m, 1000m),
        };
        foreach (var (price, enabled, type, value, expected) in cases)
            Assert.Equal(expected, CatalogPricing.ApplyDiscount(price, enabled, type, value));
    }

    [Fact]
    public void ApplyDiscount_RoundsToTwoPlacesAwayFromZero()
    {
        // 99.99 at 15% off = 84.9915 -> 84.99; 10.05 at 50% off = 5.025
        // -> 5.03 (AwayFromZero, not banker's 5.02).
        Assert.Equal(84.99m, CatalogPricing.ApplyDiscount(
            99.99m, true, CatalogDiscountType.Percentage, 15m));
        Assert.Equal(5.03m, CatalogPricing.ApplyDiscount(
            10.05m, true, CatalogDiscountType.Percentage, 50m));
    }

    [Fact]
    public void ComposeUnitPrice_DiscountsTheLegBeforeModifierDeltas()
    {
        // Sized: variant 1500 at 20% off = 1200, then the 100 modifier
        // adds undiscounted.
        Assert.Equal(1300m, CatalogPricing.ComposeUnitPrice(
            1000m, 1500m, new[] { 100m },
            true, CatalogDiscountType.Percentage, 20m));
        // Unsized: base leg 1000 - 150 fixed = 850, plus deltas.
        Assert.Equal(930m, CatalogPricing.ComposeUnitPrice(
            1000m, null, new[] { 80m },
            true, CatalogDiscountType.FixedAmount, 150m));
        // No price leg stays not-orderable, discount or not.
        Assert.Null(CatalogPricing.ComposeUnitPrice(
            null, null, new[] { 80m },
            true, CatalogDiscountType.Percentage, 20m));
        // The pre-discount signature is unchanged.
        Assert.Equal(1600m, CatalogPricing.ComposeUnitPrice(1000m, 1500m, new[] { 100m }));
    }

    // --- Validation ---------------------------------------------------------

    [Fact]
    public void ProductValidators_DiscountBounds()
    {
        var create = new CreateCatalogProductRequestValidator();
        var update = new UpdateCatalogProductRequestValidator();

        Assert.True(create.Validate(new CreateCatalogProductRequest("Karahi",
            DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
            DiscountValue: 100m)).IsValid);
        Assert.True(create.Validate(new CreateCatalogProductRequest("Karahi",
            DiscountEnabled: true, DiscountType: CatalogDiscountType.FixedAmount,
            DiscountValue: 99999m)).IsValid);
        // Disabled with no pair, and disabled with a remembered valid pair.
        Assert.True(create.Validate(new CreateCatalogProductRequest("Karahi")).IsValid);
        Assert.True(create.Validate(new CreateCatalogProductRequest("Karahi",
            DiscountType: CatalogDiscountType.Percentage, DiscountValue: 20m)).IsValid);

        Assert.Equal("Choose a discount type: Percentage or FixedAmount.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountValue: 20m)).Errors[0].ErrorMessage);
        Assert.Equal("Enter a discount value above zero.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage))
                .Errors[0].ErrorMessage);
        Assert.Equal("Enter a discount value above zero.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                DiscountValue: 0m)).Errors[0].ErrorMessage);
        Assert.Equal("A percentage discount cannot be more than 100.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                DiscountValue: 100.01m)).Errors[0].ErrorMessage);
        // A remembered pair is bound-checked even while disabled.
        Assert.Equal("A percentage discount cannot be more than 100.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountType: CatalogDiscountType.Percentage,
                DiscountValue: 150m)).Errors[0].ErrorMessage);
        Assert.Equal("The discount value must be between zero and the supported maximum.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: CatalogDiscountType.FixedAmount,
                DiscountValue: -1m)).Errors[0].ErrorMessage);
        Assert.Equal("The discount value must have at most two decimal places.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                DiscountValue: 12.345m)).Errors[0].ErrorMessage);
        // An undefined enum value (numeric JSON) is refused, never stored.
        Assert.Equal("The discount type must be Percentage or FixedAmount.",
            create.Validate(new CreateCatalogProductRequest("Karahi",
                DiscountEnabled: true, DiscountType: (CatalogDiscountType)99,
                DiscountValue: 20m)).Errors[0].ErrorMessage);

        Assert.False(update.Validate(new UpdateCatalogProductRequest(
            "Karahi", null, null, 1000m, "PKR",
            DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
            DiscountValue: 101m)).IsValid);
    }

    [Fact]
    public void DiscountType_SerializesAsItsName()
    {
        var request = JsonSerializer.Deserialize<CreateCatalogProductRequest>(
            """{"name":"Karahi","discountEnabled":true,"discountType":"FixedAmount","discountValue":150}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(request);
        Assert.True(request!.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.FixedAmount, request.DiscountType);
        Assert.Equal(150m, request.DiscountValue);

        var json = JsonSerializer.Serialize(new CreateCatalogProductRequest("Karahi",
            DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
            DiscountValue: 20m));
        Assert.Contains("\"DiscountType\":\"Percentage\"", json);
    }

    [Fact]
    public void PublishedSnapshot_OldShapeDeserializesAsNoDiscount_AndNewShapeRoundTrips()
    {
        var old = CatalogPublishedContentSerializer.Deserialize(
            """{"sourceDraftVersion":1,"sections":[],"unsectionedItems":[{"menuItemId":"11111111-1111-1111-1111-111111111111","productId":"22222222-2222-2222-2222-222222222222","name":"Karahi","description":null,"imageUrl":null,"itemPrice":null,"productBasePrice":1000,"currency":"PKR","isAvailable":true,"dineIn":true,"takeaway":true,"whatsAppOrdering":true,"delivery":true,"variants":[],"modifierGroups":[],"branchOverrides":[]}],"branchIds":[]}""");
        Assert.NotNull(old);
        var oldItem = Assert.Single(old!.UnsectionedItems);
        Assert.False(oldItem.DiscountEnabled);
        Assert.Null(oldItem.DiscountType);
        Assert.Null(oldItem.DiscountValue);

        var content = new CatalogPublishedContent(1,
            Array.Empty<CatalogPublishedSection>(),
            new[]
            {
                new CatalogPublishedItem(Guid.NewGuid(), Guid.NewGuid(), "Karahi", null, null,
                    null, 1000m, "PKR", true, true, true, true, true,
                    Array.Empty<CatalogPublishedVariant>(),
                    Array.Empty<CatalogPublishedModifierGroup>(),
                    Array.Empty<CatalogPublishedBranchOverride>(),
                    DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                    DiscountValue: 20m)
            },
            Array.Empty<Guid>());
        var json = CatalogPublishedContentSerializer.Serialize(content);
        Assert.Contains("\"discountType\":\"Percentage\"", json);
        var roundTripped = CatalogPublishedContentSerializer.Deserialize(json);
        Assert.NotNull(roundTripped);
        var item = Assert.Single(roundTripped!.UnsectionedItems);
        Assert.True(item.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.Percentage, item.DiscountType);
        Assert.Equal(20m, item.DiscountValue);
    }

    // --- End to end: create -> publish -> public/staff -> charged -----------

    [Fact]
    public async Task DiscountedProduct_PublishesProjectsAndChargesDiscounted()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        var service = scenario.Service;

        var karahi = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Discount Karahi", BasePrice: 1000m,
            DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
            DiscountValue: 20m))).Value!;
        Assert.True(karahi.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.Percentage, karahi.DiscountType);
        Assert.Equal(20m, karahi.DiscountValue);
        var large = (await service.CreateVariantAsync(karahi.Id,
            new CreateCatalogVariantRequest("Large", Price: 1500m))).Value!;
        // Group names are store-wide unique since reusable groups
        // (2026-12-16); the seed already owns an "Extras" group, so this
        // food's required group needs its own name.
        var extrasResult = await service.CreateModifierGroupAsync(karahi.Id,
            new CreateCatalogModifierGroupRequest("Karahi Extras", true, 1, 1));
        Assert.True(extrasResult.IsSuccess, extrasResult.Failure?.Message);
        var extras = extrasResult.Value!;
        var raita = (await service.CreateModifierAsync(karahi.Id, extras.Id,
            new CreateCatalogModifierRequest("Raita", PriceDelta: 100m))).Value!;
        var karahiItem = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(karahi.Id))).Value!;

        // A fixed discount larger than the price: free, clamped at zero.
        var free = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Free Fries", BasePrice: 200m,
            DiscountEnabled: true, DiscountType: CatalogDiscountType.FixedAmount,
            DiscountValue: 250m))).Value!;
        var freeItem = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(free.Id))).Value!;

        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // Public menu: discounted legs, undiscounted originals, the
        // mandatory modifier minimum added after the discount.
        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(menu);
        var items = menu!.Sections.SelectMany(s => s.Items).ToArray();
        var projected = items.Single(i => i.Name == "Discount Karahi");
        Assert.Equal(800m, projected.Price);
        Assert.Equal(1000m, projected.OriginalPrice);
        Assert.Equal(1300m, projected.DisplayPrice);
        Assert.Equal(1600m, projected.OriginalDisplayPrice);
        Assert.True(projected.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.Percentage, projected.DiscountType);
        Assert.Equal(20m, projected.DiscountValue);
        var variant = Assert.Single(projected.Variants);
        Assert.Equal(1200m, variant.Price);
        Assert.Equal(1500m, variant.OriginalPrice);

        var freeProjected = items.Single(i => i.Name == "Free Fries");
        Assert.Equal(0m, freeProjected.Price);
        Assert.Equal(200m, freeProjected.OriginalPrice);
        Assert.Equal(0m, freeProjected.DisplayPrice);
        Assert.Equal(200m, freeProjected.OriginalDisplayPrice);

        // An undiscounted item's originals equal its prices.
        var burger = items.Single(i => i.Name == "Chicken Burger");
        Assert.False(burger.DiscountEnabled);
        Assert.Equal(burger.Price, burger.OriginalPrice);
        Assert.Equal(burger.DisplayPrice, burger.OriginalDisplayPrice);

        // Staff menu: the same numbers staff ring up.
        var staff = await service.GetStaffPublishedMenuAsync();
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        var staffItem = staff.Value!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Discount Karahi");
        Assert.Equal(800m, staffItem.Price);
        Assert.Equal(1000m, staffItem.OriginalPrice);
        Assert.Equal(1300m, staffItem.DisplayPrice);
        Assert.Equal(1600m, staffItem.OriginalDisplayPrice);
        var staffVariant = Assert.Single(staffItem.Variants);
        Assert.Equal(1200m, staffVariant.Price);
        Assert.Equal(1500m, staffVariant.OriginalPrice);

        // Order validation charges the displayed discounted unit price.
        var validated = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[]
            {
                new CatalogOrderLineRequest(karahiItem.Id, large.Id, new[] { raita.Id }, 2),
                new CatalogOrderLineRequest(freeItem.Id, null, Array.Empty<Guid>(), 1)
            }));
        Assert.True(validated.IsValid, validated.FailureCode);
        Assert.Equal(1300m, validated.Lines[0].UnitPrice);
        Assert.Equal(2600m, validated.Lines[0].LineTotal);
        // Q-03 (L12-05): original = undiscounted variant leg + the
        // same modifier delta (1500 + 100); discount frozen as entered.
        Assert.Equal(1600m, validated.Lines[0].OriginalUnitPrice);
        Assert.Equal(CatalogDiscountType.Percentage, validated.Lines[0].DiscountType);
        Assert.Equal(20m, validated.Lines[0].DiscountValue);
        Assert.Null(validated.Lines[0].SavingsAmount);
        Assert.Equal(0m, validated.Lines[1].UnitPrice);
        Assert.Equal(200m, validated.Lines[1].OriginalUnitPrice);
        Assert.Equal(CatalogDiscountType.FixedAmount, validated.Lines[1].DiscountType);
        Assert.Equal(2600m, validated.Total);
    }

    [Fact]
    public async Task Discount_UpdateIsFullReplace_AndCopyCarriesIt()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        var service = scenario.Service;

        var product = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Karahi", BasePrice: 1000m,
            DiscountEnabled: true, DiscountType: CatalogDiscountType.FixedAmount,
            DiscountValue: 150m))).Value!;

        // Copy carries the discount (and still starts inactive). F-01:
        // the source sits in a group first, as a merchant's food does.
        await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(product.Id));
        var copy = await service.CopyProductAsync(product.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.False(copy.Value!.Product.IsActive);
        Assert.True(copy.Value.Product.DiscountEnabled);
        Assert.Equal(CatalogDiscountType.FixedAmount, copy.Value.Product.DiscountType);
        Assert.Equal(150m, copy.Value.Product.DiscountValue);

        // Full replace: disabling with the pair remembered keeps the pair.
        var disabled = (await service.UpdateProductAsync(product.Id,
            new UpdateCatalogProductRequest("Karahi", null, null, 1000m, "PKR",
                DiscountEnabled: false, DiscountType: CatalogDiscountType.FixedAmount,
                DiscountValue: 150m))).Value!;
        Assert.False(disabled.DiscountEnabled);
        Assert.Equal(150m, disabled.DiscountValue);

        // Full replace omitting the discount clears it entirely.
        var cleared = (await service.UpdateProductAsync(product.Id,
            new UpdateCatalogProductRequest("Karahi", null, null, 1000m, "PKR"))).Value!;
        Assert.False(cleared.DiscountEnabled);
        Assert.Null(cleared.DiscountType);
        Assert.Null(cleared.DiscountValue);

        // List/get projections carry the fields.
        var fetched = (await service.GetProductAsync(copy.Value.Product.Id)).Value!;
        Assert.True(fetched.DiscountEnabled);
        var listed = (await service.ListProductsAsync(1, 50, "Karahi")).Value!;
        Assert.Contains(listed.Items, i => i.Id == copy.Value.Product.Id && i.DiscountEnabled);
    }
}
