using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Owner rule 2026-12-16: "without category do not create/add a food
/// product". Adding a food to a menu requires a group; a grouped food
/// cannot be moved to no group; a food already without a group (legacy,
/// e.g. after a category delete) stays editable; an import row must
/// name its group.
/// </summary>
public sealed class CatalogGroupRequiredTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogGroupRequiredTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _tenant.Id = Guid.NewGuid();
        _stores.AddStore(_tenant.Id!.Value);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(_db, _tenant, new TestHttpContextAccessor(_actor),
        _time, _stores, new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        entitlements: new FakeEntitlementReader());

    private async Task<(CatalogService Service, Guid MenuId, Guid ProductId)> SetupAsync()
    {
        var service = Service();
        var product = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        return (service, menu.Id, product.Id);
    }

    [Fact]
    public async Task Add_item_without_a_group_is_refused()
    {
        var (service, menuId, productId) = await SetupAsync();

        var result = await service.AddMenuItemAsync(menuId,
            new CreateCatalogMenuItemRequest(productId));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure.Message);
    }

    [Fact]
    public async Task Grouped_food_cannot_be_moved_to_no_group()
    {
        var (service, menuId, productId) = await SetupAsync();
        var item = (await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId))).Value!;
        Assert.NotNull(item.SectionId);

        var result = await service.UpdateMenuItemAsync(menuId, item.Id,
            new UpdateCatalogMenuItemRequest(null, null, null, item.DisplayOrder,
                true, true, true, true, true));

        Assert.False(result.IsSuccess);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure!.Message);
    }

    [Fact]
    public async Task Legacy_food_without_a_group_stays_editable()
    {
        var (service, menuId, productId) = await SetupAsync();
        var row = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null, ProductId = productId,
            Price = 400m, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.MenuItems.Add(row);
        await _db.SaveChangesAsync();

        var result = await service.UpdateMenuItemAsync(menuId, row.Id,
            new UpdateCatalogMenuItemRequest(null, 425m, null, 0, true, true, true, true, true));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(425m, result.Value!.Price);
        Assert.Null(result.Value.SectionId);
    }

    [Fact]
    public async Task Import_row_without_a_group_is_a_row_error()
    {
        var (service, _, _) = await SetupAsync();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("name,price\nFries,100\n"));

        var staged = await service.StageImportAsync(stream, "menu.csv");

        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The group is missing. Write a group for this food.", row.Error);
    }

    [Fact]
    public async Task Reorder_cannot_unsection_a_grouped_food_but_legacy_unsectioned_reorders()
    {
        var (service, menuId, productId) = await SetupAsync();
        var item = (await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId))).Value!;
        var sectionId = item.SectionId!.Value;

        // FA-BE-02: grouped -> sectionId:null via reorder is refused with
        // the update path's message, and nothing moves.
        var refused = await service.ReorderMenuAsync(menuId, new ReorderCatalogMenuRequest(
            new[] { sectionId },
            new[]
            {
                new ReorderCatalogMenuSectionItems(sectionId, Array.Empty<Guid>()),
                new ReorderCatalogMenuSectionItems(null, new[] { item.Id }),
            }));
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.validation", refused.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", refused.Failure.Message);
        var detail = (await service.GetMenuAsync(menuId)).Value!;
        Assert.Equal(sectionId, Assert.Single(detail.Items).SectionId);

        // Pure reorder inside the group still works.
        var pure = await service.ReorderMenuAsync(menuId, new ReorderCatalogMenuRequest(
            new[] { sectionId },
            new[] { new ReorderCatalogMenuSectionItems(sectionId, new[] { item.Id }) }));
        Assert.True(pure.IsSuccess, pure.Failure?.Message);
    }

    [Fact]
    public async Task Reorder_legacy_unsectioned_food_staying_unsectioned_is_allowed()
    {
        var (service, menuId, productId) = await SetupAsync();
        var row = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null, ProductId = productId,
            Price = 400m, DisplayOrder = 5, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.MenuItems.Add(row);
        await _db.SaveChangesAsync();
        var detail = (await service.GetMenuAsync(menuId)).Value!;
        var sectionIds = detail.Sections.Select(s => s.Id).ToArray();
        var entries = sectionIds
            .Select(id => new ReorderCatalogMenuSectionItems(id, Array.Empty<Guid>()))
            .Append(new ReorderCatalogMenuSectionItems(null, new[] { row.Id })).ToArray();

        var result = await service.ReorderMenuAsync(menuId,
            new ReorderCatalogMenuRequest(sectionIds, entries));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Null(Assert.Single(result.Value!.Items).SectionId);
    }
}
