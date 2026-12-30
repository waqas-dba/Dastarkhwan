using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Owner report 2026-12-30: after updating a product image the picture
/// did not show on the frontend. This pins the whole backend leg of
/// that journey: an image-only product update on a published menu must
/// mark the menu as having unpublished changes (so the editor's
/// republish sweep actually republishes), the publish check must name
/// the photo change, and the republished snapshot — the only thing
/// the storefront DTO is projected from — must carry the new image
/// URL. An identical replay of the same update afterwards is a no-op
/// and must not manufacture a false unpublished-changes state.
/// </summary>
public sealed class CatalogImageUpdatePublishTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogImageUpdatePublishTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service()
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
            branches: _stores, entitlements: new FakeEntitlementReader());

    [Fact]
    public async Task Image_only_update_marks_unpublished_and_republish_freezes_new_image()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id, section.Id));

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.False(published.Value!.HasUnpublishedChanges);

        // The copied/uploaded picture: this tenant's own media URL,
        // exactly what POST /media/upload and /media/import-url return.
        var imageUrl = $"/media/files/{tenantId:N}/{Guid.NewGuid():N}.jpg";
        var update = new UpdateCatalogProductRequest(
            "Chicken Burger", null, imageUrl, 450m, "PKR",
            ConcurrencyStamp: burger.ConcurrencyStamp);
        var updated = await service.UpdateProductAsync(burger.Id, update);
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal(imageUrl, updated.Value!.ImageUrl);

        // The editor's republish sweep keys off this flag: an
        // image-only change must flip it, or the live snapshot keeps
        // serving the old (or no) picture while the save reads done.
        var containing = await service.ListMenusContainingProductAsync(burger.Id);
        Assert.True(containing.IsSuccess, containing.Failure?.Message);
        var liveMenu = Assert.Single(containing.Value!);
        Assert.True(liveMenu.IsPublished);
        Assert.True(liveMenu.HasUnpublishedChanges);

        var check = await service.GetPublishCheckAsync(menu.Id);
        Assert.True(check.IsSuccess, check.Failure?.Message);
        var change = Assert.Single(check.Value!.Changes!,
            c => c.Name == "Chicken Burger");
        Assert.Contains("Photo changed", change.Details!);

        var republished = await service.PublishMenuAsync(menu.Id);
        Assert.True(republished.IsSuccess, republished.Failure?.Message);
        Assert.False(republished.Value!.HasUnpublishedChanges);

        // The storefront DTO is projected from this frozen snapshot.
        var snapshot = await _db.PublishedMenus.AsNoTracking()
            .OrderByDescending(x => x.PublishedVersion).FirstAsync();
        var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
        Assert.NotNull(content);
        var item = Assert.Single(content!.Sections.SelectMany(s => s.Items));
        Assert.Equal(imageUrl, item.ImageUrl);

        // Idempotent replay of the identical update: a no-op success
        // that must not re-mark the menu unpublished.
        var replay = await service.UpdateProductAsync(burger.Id,
            update with { ConcurrencyStamp = updated.Value.ConcurrencyStamp });
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(imageUrl, replay.Value!.ImageUrl);
        var afterReplay = await service.ListMenusContainingProductAsync(burger.Id);
        Assert.False(Assert.Single(afterReplay.Value!).HasUnpublishedChanges);
    }
}
