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
/// Deals/bundles (owner directive 2026-12-15, superseding the no-deals
/// ruling): a deal is a bundle product — own price legs, discount may
/// apply, components are distinct standard products of the same store
/// (no nesting), composition frozen at publish with component
/// payable prices for an honest savings figure (FQA-016), live component
/// availability (deactivated component = Finished deal), order
/// validation charges the deal price and carries the components for
/// the kitchen, and the delete guards. COMPILE-VERIFIED ONLY in the
/// authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogDealTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogDealTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task<CatalogScenario> ScenarioAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        return scenario;
    }

    private static CatalogDealComponentRequest Component(Guid productId, int quantity)
        => new(productId, quantity);

    // --- Pure savings -------------------------------------------------------

    [Fact]
    public void DealSavings_OnlyWhenKnownAndPositive()
    {
        // 2x500 + 2x150 = 1300 separately, deal leg 810 -> save 490.
        Assert.Equal(490m, CatalogPricing.DealSavings(
            new (int, decimal?)[] { (2, 500m), (2, 150m) }, 810m));
        // Unknown component price -> unknown savings, never invented.
        Assert.Null(CatalogPricing.DealSavings(
            new (int, decimal?)[] { (2, 500m), (1, null) }, 810m));
        // No saving / negative saving -> no claim.
        Assert.Null(CatalogPricing.DealSavings(
            new (int, decimal?)[] { (2, 500m) }, 1000m));
        Assert.Null(CatalogPricing.DealSavings(
            new (int, decimal?)[] { (2, 500m) }, 1200m));
        // Unpriced deal leg -> null.
        Assert.Null(CatalogPricing.DealSavings(
            new (int, decimal?)[] { (2, 500m) }, null));
    }

    [Fact]
    public void PublishedSnapshot_OldShapeDeserializesAsStandardItem()
    {
        var old = CatalogPublishedContentSerializer.Deserialize(
            """{"sourceDraftVersion":1,"sections":[],"unsectionedItems":[{"menuItemId":"11111111-1111-1111-1111-111111111111","productId":"22222222-2222-2222-2222-222222222222","name":"Karahi","description":null,"imageUrl":null,"itemPrice":null,"productBasePrice":1000,"currency":"PKR","isAvailable":true,"dineIn":true,"takeaway":true,"whatsAppOrdering":true,"delivery":true,"variants":[],"modifierGroups":[],"branchOverrides":[]}],"branchIds":[]}""");
        Assert.NotNull(old);
        var item = Assert.Single(old!.UnsectionedItems);
        Assert.False(item.IsDeal);
        Assert.Null(item.Components);
    }

    // --- Validation ---------------------------------------------------------

    [Fact]
    public async Task DealCreate_ValidationRules()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Deal Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Deal Drink", BasePrice: 150m))).Value!;

        async Task<CatalogResult<CatalogProductDto>> CreateDeal(
            IReadOnlyList<CatalogDealComponentRequest>? components, bool isDeal = true)
            => await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
                "Family Deal", BasePrice: 900m, IsDeal: isDeal, DealComponents: components));

        // Shape rules (validator -> catalog.validation, plain words).
        var noComponents = await CreateDeal(null);
        Assert.False(noComponents.IsSuccess);
        Assert.Equal("catalog.validation", noComponents.Failure!.Code);
        Assert.Contains("at least 2 items", noComponents.Failure.Message);

        var tooSmall = await CreateDeal(new[] { Component(burger.Id, 1) });
        Assert.False(tooSmall.IsSuccess);
        Assert.Contains("at least 2 items in total", tooSmall.Failure!.Message);

        var zeroQty = await CreateDeal(new[] { Component(burger.Id, 0), Component(drink.Id, 2) });
        Assert.False(zeroQty.IsSuccess);
        Assert.Contains("quantity of 1 to 20", zeroQty.Failure!.Message);

        var hugeQty = await CreateDeal(new[] { Component(burger.Id, 21) });
        Assert.False(hugeQty.IsSuccess);
        Assert.Contains("quantity of 1 to 20", hugeQty.Failure!.Message);

        var duplicate = await CreateDeal(new[] { Component(burger.Id, 1), Component(burger.Id, 1) });
        Assert.False(duplicate.IsSuccess);
        Assert.Contains("appear once", duplicate.Failure!.Message);

        var standardWithComponents = await CreateDeal(
            new[] { Component(burger.Id, 2) }, isDeal: false);
        Assert.False(standardWithComponents.IsSuccess);
        Assert.Contains("Only a deal can contain", standardWithComponents.Failure!.Message);

        // Missing component: one plain message, no existence oracle.
        var missing = await CreateDeal(new[] { Component(Guid.NewGuid(), 2) });
        Assert.False(missing.IsSuccess);
        Assert.Equal("catalog.deal_invalid", missing.Failure!.Code);
        Assert.Contains("not found in this store", missing.Failure.Message);

        // Another tenant's product is indistinguishable from missing.
        var foreign = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), StoreId = Guid.NewGuid(),
            Name = "Foreign Burger", BasePrice = 100m, IsActive = true,
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime
        };
        _db.Products.Add(foreign);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var foreignComponent = await CreateDeal(new[] { Component(foreign.Id, 2) });
        Assert.False(foreignComponent.IsSuccess);
        Assert.Equal("catalog.deal_invalid", foreignComponent.Failure!.Code);
        Assert.Contains("not found in this store", foreignComponent.Failure.Message);

        // A valid deal, then nesting refused.
        var deal = await CreateDeal(new[] { Component(burger.Id, 2), Component(drink.Id, 2) });
        Assert.True(deal.IsSuccess, deal.Failure?.Message);
        Assert.True(deal.Value!.IsDeal);
        Assert.Equal(2, deal.Value.DealComponents!.Count);
        Assert.Equal("Deal Burger", deal.Value.DealComponents[0].ComponentName);
        Assert.Equal(2, deal.Value.DealComponents[0].Quantity);

        var nested = await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Mega Deal", BasePrice: 1500m, IsDeal: true,
            DealComponents: new[] { Component(deal.Value.Id, 2) }));
        Assert.False(nested.IsSuccess);
        Assert.Equal("catalog.deal_invalid", nested.Failure!.Code);
        Assert.Contains("itself a deal", nested.Failure.Message);

        // A deal cannot contain itself (update path names the product).
        var self = await service.UpdateProductAsync(deal.Value.Id,
            new UpdateCatalogProductRequest("Family Deal", null, null, 900m, "PKR",
                IsDeal: true, DealComponents: new[] { Component(deal.Value.Id, 2) }));
        Assert.False(self.IsSuccess);
        Assert.Equal("catalog.deal_invalid", self.Failure!.Code);
        Assert.Contains("cannot contain itself", self.Failure.Message);

        // No sizes / add-on groups on a deal.
        var variant = await service.CreateVariantAsync(deal.Value.Id,
            new CreateCatalogVariantRequest("Large", Price: 1200m));
        Assert.False(variant.IsSuccess);
        Assert.Equal("catalog.product_is_deal", variant.Failure!.Code);
        Assert.Equal(409, variant.Failure.HttpStatus);
        var group = await service.CreateModifierGroupAsync(deal.Value.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 1));
        Assert.False(group.IsSuccess);
        Assert.Equal("catalog.product_is_deal", group.Failure!.Code);

        // Converting a sized product into a deal is refused, nothing destroyed.
        var sized = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Sized Karahi", BasePrice: 1000m))).Value!;
        await service.CreateVariantAsync(sized.Id,
            new CreateCatalogVariantRequest("Large", Price: 1500m));
        var convert = await service.UpdateProductAsync(sized.Id,
            new UpdateCatalogProductRequest("Sized Karahi", null, null, 1000m, "PKR",
                IsDeal: true, DealComponents: new[] { Component(burger.Id, 2) }));
        Assert.False(convert.IsSuccess);
        Assert.Equal("catalog.deal_has_sizes_or_extras", convert.Failure!.Code);
        Assert.Equal(409, convert.Failure.HttpStatus);
        var sizedAfter = (await service.GetProductAsync(sized.Id)).Value!;
        Assert.False(sizedAfter.IsDeal);
    }

    [Fact]
    public async Task DealUpdate_FullReplaceClearsAndCopyCarries()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Copy Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Copy Drink", BasePrice: 150m))).Value!;
        var deal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Copy Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[] { Component(burger.Id, 1), Component(drink.Id, 1) }))).Value!;

        // Copy carries the deal + composition, starts inactive. F-01:
        // the deal sits in a group first, as a merchant's deal does.
        await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(deal.Id));
        var copy = await service.CopyProductAsync(deal.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.True(copy.Value!.Product.IsDeal);
        Assert.False(copy.Value.Product.IsActive);
        Assert.Equal(2, copy.Value.Product.DealComponents!.Count);

        // List/get carry the composition.
        var listed = (await service.ListProductsAsync(1, 50, "Copy Deal")).Value!;
        Assert.Contains(listed.Items, i => i.Id == deal.Id && i.IsDeal
            && i.DealComponents is { Count: 2 });

        // Full replace omitting IsDeal: back to a standard product,
        // composition cleared.
        var cleared = (await service.UpdateProductAsync(deal.Id,
            new UpdateCatalogProductRequest("Copy Deal", null, null, 900m, "PKR"))).Value!;
        Assert.False(cleared.IsDeal);
        Assert.Empty(cleared.DealComponents!);
        Assert.False(await _db.DealComponents.AnyAsync(x => x.DealProductId == deal.Id));
    }

    // --- Publish -> public/staff -> charged -> Finished ----------------------

    [Fact]
    public async Task Deal_PublishesProjectsChargesAndFinishesWithComponent()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Family Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Family Drink", BasePrice: 150m))).Value!;
        // 2x500 + 2x150 = 1300 separately; deal 900 with 10% product
        // discount -> charged 810, honest saving 490.
        var deal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m,
            DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
            DiscountValue: 10m,
            IsDeal: true,
            DealComponents: new[] { Component(burger.Id, 2), Component(drink.Id, 2) }))).Value!;
        var dealItem = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(deal.Id))).Value!;

        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(menu);
        var items = menu!.Sections.SelectMany(s => s.Items).ToArray();
        var projected = items.Single(i => i.Name == "Family Deal");
        Assert.True(projected.IsDeal);
        Assert.True(projected.IsAvailable);
        Assert.Equal(810m, projected.Price);
        Assert.Equal(810m, projected.DisplayPrice);
        Assert.Equal(900m, projected.OriginalPrice);
        Assert.Equal(490m, projected.SavingsAmount);
        Assert.Equal(2, projected.Components!.Count);
        Assert.Contains(projected.Components, c => c.Name == "Family Burger" && c.Quantity == 2);
        Assert.Contains(projected.Components, c => c.Name == "Family Drink" && c.Quantity == 2);
        Assert.Empty(projected.Variants);
        Assert.Empty(projected.ModifierGroups);
        var burgerCodeBefore = items.Single(i => i.Name == "Chicken Burger").OrderCode;
        var dealCodeBefore = projected.OrderCode;

        // Staff menu: same deal facts staff ring up.
        var staff = await service.GetStaffPublishedMenuAsync();
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        var staffItem = staff.Value!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Family Deal");
        Assert.True(staffItem.IsDeal);
        Assert.True(staffItem.IsAvailable);
        Assert.Equal(810m, staffItem.Price);
        Assert.Equal(490m, staffItem.SavingsAmount);
        Assert.Equal(2, staffItem.Components!.Count);

        // Order validation charges the discounted deal price and carries
        // the frozen components for the kitchen.
        var validated = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(dealItem.Id, null, Array.Empty<Guid>(), 2) }));
        Assert.True(validated.IsValid, validated.FailureCode);
        var line = Assert.Single(validated.Lines);
        Assert.Equal(810m, line.UnitPrice);
        Assert.Equal(1620m, line.LineTotal);
        Assert.True(line.IsDeal);
        // Q-03 (L12-05): price history rides the validated line —
        // undiscounted deal leg, frozen discount, genuine saving.
        Assert.Equal(900m, line.OriginalUnitPrice);
        Assert.Equal(CatalogDiscountType.Percentage, line.DiscountType);
        Assert.Equal(10m, line.DiscountValue);
        Assert.Equal(490m, line.SavingsAmount);
        Assert.Equal(2, line.DealComponents!.Count);
        Assert.Contains(line.DealComponents, c => c.Name == "Family Burger" && c.Quantity == 2);

        // Deactivate a component AFTER publish: the deal is Finished —
        // greyed on the public menu with an x-marked display code, staff
        // see it unavailable, ordering refuses, other codes do not shift.
        var deactivated = await service.DeactivateProductAsync(drink.Id);
        Assert.True(deactivated.IsSuccess, deactivated.Failure?.Message);

        var finishedMenu = await Resolver().GetPublicMenuAsync("al-noor");
        var finishedItems = finishedMenu!.Sections.SelectMany(s => s.Items).ToArray();
        var finished = finishedItems.Single(i => i.Name == "Family Deal");
        Assert.False(finished.IsAvailable);
        Assert.Contains("-x", finished.OrderCode);
        Assert.Equal(burgerCodeBefore,
            finishedItems.Single(i => i.Name == "Chicken Burger").OrderCode);

        var staffFinished = await service.GetStaffPublishedMenuAsync();
        Assert.False(staffFinished.Value!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Family Deal").IsAvailable);

        var refused = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(dealItem.Id, null, Array.Empty<Guid>(), 1) }));
        Assert.False(refused.IsValid);
        Assert.Equal("catalog.item_unavailable", refused.FailureCode);

        // The finished deal's display code never resolves to an order.
        var resolved = await Resolver().ResolveAsync(new CatalogPublicOrderResolutionRequest(
            scenario.TenantId, scenario.StoreId, null,
            new[] { new CatalogPublicOrderLineRequest(finished.OrderCode, null, Array.Empty<string>(), 1) }));
        Assert.False(resolved.IsResolved);
        Assert.Equal("catalog.order_code_invalid", resolved.FailureCode);

        // A code minted BEFORE the deactivation still resolves to the
        // deal itself (positions never shift inside a published
        // version) — validation above is what refuses it, so a stale
        // cart can never silently order a different dish.
        var staleResolved = await Resolver().ResolveAsync(new CatalogPublicOrderResolutionRequest(
            scenario.TenantId, scenario.StoreId, null,
            new[] { new CatalogPublicOrderLineRequest(dealCodeBefore, null, Array.Empty<string>(), 1) }));
        Assert.True(staleResolved.IsResolved, staleResolved.FailureCode);
        Assert.Equal(dealItem.Id, Assert.Single(staleResolved.Lines).MenuItemId);

        // Reactivating the component brings the deal back, no republish.
        await service.ActivateProductAsync(drink.Id);
        var backMenu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.True(backMenu!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Family Deal").IsAvailable);
    }

    [Fact]
    public async Task Deal_PublishRefusesInactiveComponent_AndSavingsUnknownWhenUnpriced()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Publish Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Publish Drink", BasePrice: 150m))).Value!;
        // Save allows an inactive component (draft); publish refuses.
        await service.DeactivateProductAsync(drink.Id);
        var deal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Publish Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[] { Component(burger.Id, 2), Component(drink.Id, 1) }))).Value!;
        await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(deal.Id));

        var refused = await service.PublishMenuAsync(scenario.MenuId);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.publish_validation_failed", refused.Failure!.Code);
        Assert.Contains(refused.Failure.Problems!,
            p => p.Code == "catalog.publish_deal_component_unavailable"
                && p.Message.Contains("Publish Drink"));

        // Reactivate, add an unpriced component deal: publishes, but the
        // savings figure is unknown (null), never invented.
        await service.ActivateProductAsync(drink.Id);
        var unpriced = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Mystery Side", BasePrice: null))).Value!;
        var mysteryDeal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Mystery Deal", BasePrice: 700m, IsDeal: true,
            DealComponents: new[] { Component(burger.Id, 1), Component(unpriced.Id, 1) }))).Value!;
        await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(mysteryDeal.Id));

        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var items = menu!.Sections.SelectMany(s => s.Items).ToArray();
        // 2x500 + 150 = 1150 separately, deal 900 -> save 250.
        Assert.Equal(250m, items.Single(i => i.Name == "Publish Deal").SavingsAmount);
        var mystery = items.Single(i => i.Name == "Mystery Deal");
        Assert.True(mystery.IsDeal);
        Assert.Null(mystery.SavingsAmount);
    }

    // FQA-016: the frozen component price is the PAYABLE price (admin
    // preview semantics) — lower of base price and cheapest active
    // variant, component discount applied — so "Save Rs X" can never
    // overstate. QA repro: Burger base 500 / Large 700 / 10% off +
    // Fries 200, deal 550 claimed Save 350; genuine saving is 100
    // (450 + 200 - 550). Charged total was always correct.
    [Fact]
    public async Task DealSavings_FrozenComponentPricesArePayable_Fqa016()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;

        async Task<CatalogProductDto> Product(string name, decimal? basePrice,
            CatalogDiscountType? discountType = null, decimal? discountValue = null)
            => (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
                name, BasePrice: basePrice,
                DiscountEnabled: discountType is not null,
                DiscountType: discountType, DiscountValue: discountValue))).Value!;

        async Task<CatalogMenuItemDto> Deal(string name, decimal price,
            params CatalogDealComponentRequest[] components)
        {
            var deal = (await CatalogSeed.CreateProductAsync(service,
                new CreateCatalogProductRequest(name, BasePrice: price, IsDeal: true,
                    DealComponents: components))).Value!;
            return (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
                new CreateCatalogMenuItemRequest(deal.Id))).Value!;
        }

        // QA repro exactly.
        var duoBurger = await Product("Duo Burger", 500m, CatalogDiscountType.Percentage, 10m);
        await service.CreateVariantAsync(duoBurger.Id,
            new CreateCatalogVariantRequest("Large", Price: 700m));
        var duoFries = await Product("Duo Fries", 200m);
        var duoItem = await Deal("Duo Deal", 550m,
            Component(duoBurger.Id, 1), Component(duoFries.Id, 1));

        // Variant-only component: no base, variants 700/600, 10% off
        // -> payable leg is the cheapest variant discounted: 540.
        var wrap = await Product("Variant Wrap", null, CatalogDiscountType.Percentage, 10m);
        await service.CreateVariantAsync(wrap.Id,
            new CreateCatalogVariantRequest("Large", Price: 700m));
        await service.CreateVariantAsync(wrap.Id,
            new CreateCatalogVariantRequest("Regular", Price: 600m));
        await Deal("Wrap Deal", 900m, Component(wrap.Id, 2));

        // Fixed-amount component discount, base beats the variant leg:
        // 500 - 75 = 425 payable, + 200 fries, deal 550 -> save 75.
        var fixedKarahi = await Product("Fixed Karahi", 500m,
            CatalogDiscountType.FixedAmount, 75m);
        await service.CreateVariantAsync(fixedKarahi.Id,
            new CreateCatalogVariantRequest("Large", Price: 700m));
        await Deal("Fixed Deal", 550m,
            Component(fixedKarahi.Id, 1), Component(duoFries.Id, 1));

        // No discount, base + variant: leg is the base (500), never the
        // variant (700): 500 + 200 - 550 = save 150.
        var plainBurger = await Product("Plain Burger", 500m);
        await service.CreateVariantAsync(plainBurger.Id,
            new CreateCatalogVariantRequest("Large", Price: 700m));
        await Deal("Plain Deal", 550m,
            Component(plainBurger.Id, 1), Component(duoFries.Id, 1));

        // Variant cheaper than base: a sized component charges the
        // variant leg, so the frozen leg is the LOWER price (500),
        // never the base (700): 500 + 200 - 550 = save 150.
        var smallBurger = await Product("Small Burger", 700m);
        await service.CreateVariantAsync(smallBurger.Id,
            new CreateCatalogVariantRequest("Small", Price: 500m));
        await Deal("Small Deal", 550m,
            Component(smallBurger.Id, 1), Component(duoFries.Id, 1));

        // Deal price equals the components separately: no claim.
        await Deal("No Save Deal", 700m,
            Component(plainBurger.Id, 1), Component(duoFries.Id, 1));

        // Unknown component price: savings unknown, never invented.
        var mystery = await Product("Unknown Side", null);
        await Deal("Unknown Deal", 300m,
            Component(mystery.Id, 1), Component(duoFries.Id, 1));

        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // Frozen snapshot: payable component prices + marker stamped by
        // this publish on every deal.
        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        var frozen = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
        Assert.NotNull(frozen);
        var frozenDeals = frozen!.Sections.SelectMany(s => s.Items)
            .Concat(frozen.UnsectionedItems).Where(i => i.IsDeal)
            .ToDictionary(i => i.Name);
        Assert.All(frozenDeals.Values, i => Assert.True(i.DealComponentPricesPayable));
        decimal? FrozenComponent(string deal, string component) => frozenDeals[deal]
            .Components!.Single(c => c.Name == component).UnitPrice;
        Assert.Equal(450m, FrozenComponent("Duo Deal", "Duo Burger"));
        Assert.Equal(200m, FrozenComponent("Duo Deal", "Duo Fries"));
        Assert.Equal(540m, FrozenComponent("Wrap Deal", "Variant Wrap"));
        Assert.Equal(425m, FrozenComponent("Fixed Deal", "Fixed Karahi"));
        Assert.Equal(500m, FrozenComponent("Plain Deal", "Plain Burger"));
        Assert.Equal(500m, FrozenComponent("Small Deal", "Small Burger"));
        Assert.Null(FrozenComponent("Unknown Deal", "Unknown Side"));

        // Public projection: genuine savings only.
        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var items = menu!.Sections.SelectMany(s => s.Items).ToDictionary(i => i.Name);
        Assert.Equal(550m, items["Duo Deal"].Price);
        Assert.Equal(100m, items["Duo Deal"].SavingsAmount);
        Assert.Equal(180m, items["Wrap Deal"].SavingsAmount);
        Assert.Equal(75m, items["Fixed Deal"].SavingsAmount);
        Assert.Equal(150m, items["Plain Deal"].SavingsAmount);
        Assert.Equal(150m, items["Small Deal"].SavingsAmount);
        Assert.Null(items["No Save Deal"].SavingsAmount);
        Assert.Null(items["Unknown Deal"].SavingsAmount);

        // Staff projection and order validation agree; charge unchanged.
        var staff = await service.GetStaffPublishedMenuAsync();
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        Assert.Equal(100m, staff.Value!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Duo Deal").SavingsAmount);
        var validated = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(duoItem.Id, null, Array.Empty<Guid>(), 1) }));
        Assert.True(validated.IsValid, validated.FailureCode);
        var line = Assert.Single(validated.Lines);
        Assert.Equal(550m, line.UnitPrice);
        Assert.Equal(100m, line.SavingsAmount);
    }

    // FQA-016 heal: a snapshot published before the fix froze overstated
    // component prices and carries no payable marker — every surface
    // suppresses the savings claim (charge untouched) until the owner
    // republishes, after which the genuine saving appears.
    [Fact]
    public async Task DealSavings_LegacySnapshotClaimSuppressedUntilRepublish_Fqa016()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Legacy Burger", BasePrice: 500m,
                DiscountEnabled: true, DiscountType: CatalogDiscountType.Percentage,
                DiscountValue: 10m))).Value!;
        await service.CreateVariantAsync(burger.Id,
            new CreateCatalogVariantRequest("Large", Price: 700m));
        var fries = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Legacy Fries", BasePrice: 200m))).Value!;
        var deal = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Legacy Duo", BasePrice: 550m, IsDeal: true,
                DealComponents: new[] { Component(burger.Id, 1), Component(fries.Id, 1) }))).Value!;
        var dealItem = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(deal.Id))).Value!;

        // The pre-fix frozen shape: component at the 700 variant leg,
        // discount ignored, and NO marker field in the JSON at all.
        var legacyItem = new CatalogPublishedItem(
            dealItem.Id, deal.Id, "Legacy Duo", null, null,
            ItemPrice: null, ProductBasePrice: 550m, Currency: "PKR",
            IsAvailable: true, DineIn: true, Takeaway: true,
            WhatsAppOrdering: true, Delivery: true,
            Variants: Array.Empty<CatalogPublishedVariant>(),
            ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
            BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>(),
            IsDeal: true,
            Components: new[]
            {
                new CatalogPublishedDealComponent(burger.Id, "Legacy Burger", 1, 700m),
                new CatalogPublishedDealComponent(fries.Id, "Legacy Fries", 1, 200m)
            });
        var content = new CatalogPublishedContent(1,
            Array.Empty<CatalogPublishedSection>(), new[] { legacyItem },
            Array.Empty<Guid>());
        var json = CatalogPublishedContentSerializer.Serialize(content);
        Assert.Contains("\"dealComponentPricesPayable\":false", json);
        var legacyJson = json.Replace(",\"dealComponentPricesPayable\":false", "");
        var reparsed = CatalogPublishedContentSerializer.Deserialize(legacyJson);
        Assert.NotNull(reparsed);
        var reparsedItem = Assert.Single(reparsed!.UnsectionedItems);
        Assert.False(reparsedItem.DealComponentPricesPayable);
        Assert.Equal(700m, reparsedItem.Components![0].UnitPrice);

        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, content, _time, _actor);
        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().SingleAsync();
        snapshot.Content = legacyJson;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // Public + staff: deal sells at 550, but no "Save Rs350" claim.
        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var projected = menu!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Legacy Duo");
        Assert.True(projected.IsAvailable);
        Assert.Equal(550m, projected.Price);
        Assert.Null(projected.SavingsAmount);
        var staff = await service.GetStaffPublishedMenuAsync();
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        Assert.Null(staff.Value!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Legacy Duo").SavingsAmount);

        // Order validation/receipt snapshot: charged 550, no claim.
        var validated = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(dealItem.Id, null, Array.Empty<Guid>(), 1) }));
        Assert.True(validated.IsValid, validated.FailureCode);
        var line = Assert.Single(validated.Lines);
        Assert.Equal(550m, line.UnitPrice);
        Assert.Null(line.SavingsAmount);

        // Owner republishes: the freeze stamps payable prices + marker,
        // and the genuine Rs100 saving appears.
        var republished = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(republished.IsSuccess, republished.Failure?.Message);
        var healed = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.Equal(100m, healed!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Legacy Duo").SavingsAmount);
    }

    [Fact]
    public async Task Deal_DeleteGuards()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Guard Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Guard Drink", BasePrice: 150m))).Value!;
        var deal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Guard Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[] { Component(burger.Id, 1), Component(drink.Id, 1) }))).Value!;

        // A component inside a deal cannot be deleted — and the
        // refusal names the blocking deal (2026-12-16) in plain words
        // plus its id, so the merchant knows exactly what to fix.
        var refused = await service.DeleteProductAsync(burger.Id);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.product_in_deal", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Contains("Guard Deal", refused.Failure.Message);
        Assert.Contains(deal.Id, refused.Failure.OffendingIds!);

        // Deleting the deal cascades its composition; then the component
        // deletes cleanly.
        var deletedDeal = await service.DeleteProductAsync(deal.Id);
        Assert.True(deletedDeal.IsSuccess, deletedDeal.Failure?.Message);
        Assert.False(await _db.DealComponents.AnyAsync(x => x.DealProductId == deal.Id));
        var deletedComponent = await service.DeleteProductAsync(burger.Id);
        Assert.True(deletedComponent.IsSuccess, deletedComponent.Failure?.Message);
    }
}
