using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// The shared Phase 4 scenario: a store with a burger (base price 450, a Large
/// variant at 650, an optional Extras group and a required Drink group), a fries
/// product priced only by its placement (200), both placed on the default menu,
/// and a published snapshot seeded directly (the publish OPERATION is Phase 5;
/// Phase 4 seeds the storage it reads, exactly as a Phase 5 publish will write
/// it). Branch B carries price overrides; branch C carries an availability-off
/// override for the fries.
/// </summary>
internal sealed record CatalogScenario(
    Guid TenantId, Guid StoreId, Guid MenuId, Guid BurgerItemId, Guid FriesItemId,
    Guid LargeVariantId, Guid CheeseId, Guid FriesModifierId, Guid ColaId,
    Guid BranchB, Guid BranchC, CatalogService Service);

internal static class CatalogSeed
{
    public static CatalogService Service(
        CatalogDbContext db, TestTenant tenant, TestTime time, Guid actor,
        FakeStoreGateway stores, FakeCatalogTenantStatusChecker tenantStatus)
    {
        return new CatalogService(db, tenant, new TestHttpContextAccessor(actor), time, stores,
            new FakeCatalogPermissionChecker(allowAll: true), tenantStatus, branches: stores, entitlements: new FakeEntitlementReader());
    }

    public static async Task<CatalogScenario> BuildAsync(
        CatalogDbContext db, TestTenant tenant, TestTime time, Guid actor,
        FakeStoreGateway stores, FakeStorePublicLookup lookup,
        FakeCatalogTenantStatusChecker tenantStatus, bool publish = true)
    {
        var tenantId = Guid.NewGuid();
        tenant.Id = tenantId;
        var store = stores.AddStore(tenantId);
        lookup.AddStore(tenantId, store.StoreId, "al-noor", "Al Noor");
        var branchB = Guid.NewGuid();
        var branchC = Guid.NewGuid();
        lookup.AddBranch("al-noor", branchB, "main", "Main Branch");
        lookup.AddBranch("al-noor", branchC, "second", "Second Branch", isMain: false);
        stores.AddBranchWithId(tenantId, store.StoreId, branchB, "main", "Main Branch");
        stores.AddBranchWithId(tenantId, store.StoreId, branchC, "second", "Second Branch", isMain: false);

        var service = Service(db, tenant, time, actor, stores, tenantStatus);

        // Scenario products are seeded directly (legacy rows): since
        // F-01 a service create categorises atomically, which would add
        // placements this scenario's shape does not carry. The burger is
        // placed in Burgers below; the fries keeps its legacy unsectioned
        // placement, exactly the pre-rule state under test.
        var burgerRow = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.StoreId,
            Name = "Chicken Burger", BasePrice = 450m, Currency = "PKR",
            IsActive = true, CreatedAtUtc = time.GetUtcNow().UtcDateTime, CreatedBy = actor
        };
        db.Products.Add(burgerRow);
        await db.SaveChangesAsync();
        var burger = new CatalogProductDto(burgerRow.Id, tenantId, store.StoreId,
            burgerRow.Name, null, null, burgerRow.BasePrice, "PKR", true,
            burgerRow.CreatedAtUtc, null, burgerRow.ConcurrencyStamp);
        var large = (await service.CreateVariantAsync(burger.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m))).Value!;
        var extras = (await service.CreateModifierGroupAsync(burger.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;
        var cheese = (await service.CreateModifierAsync(burger.Id, extras.Id,
            new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 80m))).Value!;
        var friesMod = (await service.CreateModifierAsync(burger.Id, extras.Id,
            new CreateCatalogModifierRequest("Fries", PriceDelta: 50m))).Value!;
        var drink = (await service.CreateModifierGroupAsync(burger.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", true, 1, 1))).Value!;
        var cola = (await service.CreateModifierAsync(burger.Id, drink.Id,
            new CreateCatalogModifierRequest("Cola", PriceDelta: 60m))).Value!;
        var friesRow0 = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.StoreId,
            Name = "Fries", BasePrice = null, Currency = "PKR",
            IsActive = true, CreatedAtUtc = time.GetUtcNow().UtcDateTime, CreatedBy = actor
        };
        db.Products.Add(friesRow0);
        await db.SaveChangesAsync();
        var fries = new CatalogProductDto(friesRow0.Id, tenantId, store.StoreId,
            friesRow0.Name, null, null, null, "PKR", true,
            friesRow0.CreatedAtUtc, null, friesRow0.ConcurrencyStamp);

        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var burgerItem = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id, section.Id))).Value!;
        // Legacy unsectioned placement, seeded directly: since 2026-12-16
        // AddMenuItemAsync refuses a missing group (owner rule), but foods
        // left without a group by a category delete must keep working.
        var friesRow = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menu.Id, SectionId = null, ProductId = fries.Id,
            Price = 200m, Delivery = false,
            CreatedAtUtc = time.GetUtcNow().UtcDateTime, CreatedBy = actor
        };
        db.MenuItems.Add(friesRow);
        await db.SaveChangesAsync();
        var friesItem = friesRow;

        if (publish)
        {
            var content = new CatalogPublishedContent(
                SourceDraftVersion: 1,
                Sections: new[]
                {
                    new CatalogPublishedSection(section.Id, "Burgers", 0, new[]
                    {
                        new CatalogPublishedItem(burgerItem.Id, burger.Id, "Chicken Burger", null, null, ItemPrice: null, ProductBasePrice: 450m, Currency: "PKR", IsAvailable: true, DineIn: true, Takeaway: true, WhatsAppOrdering: true, Delivery: true, Variants: new[] { new CatalogPublishedVariant(large.Id, "Large", 650m) }, ModifierGroups: new[]
                            {
                                new CatalogPublishedModifierGroup(extras.Id, "Extras", false, 0, 2, new[]
                                {
                                    new CatalogPublishedModifier(cheese.Id, "Extra Cheese", 80m),
                                    new CatalogPublishedModifier(friesMod.Id, "Fries", 50m)
                                }),
                                new CatalogPublishedModifierGroup(drink.Id, "Choose a drink", true, 1, 1, new[]
                                {
                                    new CatalogPublishedModifier(cola.Id, "Cola", 60m)
                                })
                            }, BranchOverrides: new[]
                            {
                                new CatalogPublishedBranchOverride(branchB, 500m, true)
                            })
                    })
                },
                UnsectionedItems: new[]
                {
                    new CatalogPublishedItem(friesItem.Id, fries.Id, "Fries", null, null, ItemPrice: 200m, ProductBasePrice: null, Currency: "PKR", IsAvailable: true, DineIn: true, Takeaway: true, WhatsAppOrdering: true, Delivery: false, Variants: Array.Empty<CatalogPublishedVariant>(), ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(), BranchOverrides: new[]
                        {
                            new CatalogPublishedBranchOverride(branchB, 500m, true),
                            new CatalogPublishedBranchOverride(branchC, null, false)
                        })
                },
                BranchIds: Array.Empty<Guid>());
            await SeedSnapshotAsync(db, tenantId, store.StoreId, menu.Id, content, time, actor);
        }

        return new CatalogScenario(tenantId, store.StoreId, menu.Id, burgerItem.Id, friesItem.Id,
            large.Id, cheese.Id, friesMod.Id, cola.Id, branchB, branchC, service);
    }


    /// <summary>Test fixture create: since F-01 a food cannot be created
    /// without a group (owner rule 2026-12-16), so fixtures create the
    /// food in a shared "Foods" group on the default menu, then remove
    /// that placement (and the group, when this call created it and it is
    /// empty again) to restore the legacy unplaced arrange state the
    /// behaviour tests start from. The categorised create itself is
    /// covered directly in CatalogGroupRequiredTests. A request that
    /// already names a group passes through unchanged; when the
    /// menu/group cannot be reached (permission/entitlement fixtures)
    /// the request also passes through unchanged, so the create answers
    /// with its own refusal exactly as before.</summary>
    public static async Task<CatalogResult<CatalogProductDto>> CreateProductAsync(
        CatalogService service, CreateCatalogProductRequest request)
    {
        if (request.SectionId is not null)
            return await service.CreateProductAsync(request);
        var menu = await service.GetDefaultMenuAsync();
        if (!menu.IsSuccess) return await service.CreateProductAsync(request);
        var detail = await service.GetMenuAsync(menu.Value!.Id);
        if (!detail.IsSuccess) return await service.CreateProductAsync(request);
        var existingSection = detail.Value!.Sections.FirstOrDefault(x => x.Name == "Foods");
        var section = existingSection
            ?? (await service.CreateSectionAsync(menu.Value.Id,
                new CreateCatalogMenuSectionRequest("Foods"))).Value;
        if (section is null) return await service.CreateProductAsync(request);
        var created = await service.CreateProductAsync(request with { SectionId = section.Id });
        if (!created.IsSuccess) return created;
        var after = await service.GetMenuAsync(menu.Value.Id);
        var placement = after.Value?.Items.FirstOrDefault(
            x => x.ProductId == created.Value!.Id && x.SectionId == section.Id);
        if (placement is not null)
            await service.RemoveMenuItemAsync(menu.Value.Id, placement.Id);
        if (existingSection is null)
        {
            var remaining = await service.GetMenuAsync(menu.Value.Id);
            if (remaining.Value is not null
                && remaining.Value.Items.All(x => x.SectionId != section.Id))
                await service.DeleteSectionAsync(menu.Value.Id, section.Id);
        }
        return created;
    }

    /// <summary>Test fixture add: since 2026-12-16 a food cannot be added
    /// to a menu without a group (owner rule), so fixtures that do not
    /// care about grouping place the food in a shared "Foods" group,
    /// created on first use. A request that already names a group, or a
    /// menu that cannot be read, passes through unchanged.</summary>
    public static async Task<CatalogResult<CatalogMenuItemDto>> AddItemAsync(
        CatalogService service, Guid menuId, CreateCatalogMenuItemRequest request)
    {
        if (request.SectionId is null)
        {
            var detail = await service.GetMenuAsync(menuId);
            if (detail.IsSuccess)
            {
                var section = detail.Value!.Sections.FirstOrDefault(x => x.Name == "Foods")
                    ?? (await service.CreateSectionAsync(menuId,
                        new CreateCatalogMenuSectionRequest("Foods"))).Value;
                if (section is not null)
                    request = request with { SectionId = section.Id };
            }
        }
        return await service.AddMenuItemAsync(menuId, request);
    }

    /// <summary>Inserts a snapshot row and flips the menu's pointer — the storage
    /// half of a publish, seeded directly until the Phase 5 operation lands.</summary>
    public static async Task SeedSnapshotAsync(
        CatalogDbContext db, Guid tenantId, Guid storeId, Guid menuId,
        CatalogPublishedContent content, TestTime time, Guid actor, int version = 1)
    {
        var snapshot = new CatalogPublishedMenu
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId, MenuId = menuId,
            PublishedVersion = version, SourceDraftVersion = content.SourceDraftVersion,
            Content = CatalogPublishedContentSerializer.Serialize(content),
            PublishedAtUtc = time.GetUtcNow().UtcDateTime, PublishedBy = actor
        };
        db.PublishedMenus.Add(snapshot);
        var menu = await db.Menus.IgnoreQueryFilters().SingleAsync(x => x.Id == menuId);
        menu.PublishedSnapshotId = snapshot.Id;
        menu.PublishedVersion = version;
        menu.PublishedAtUtc = snapshot.PublishedAtUtc;
        await db.SaveChangesAsync();
    }
}
