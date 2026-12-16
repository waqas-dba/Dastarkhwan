using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Permanent product deletion vs order history (owner reversal
/// 2026-12-16), cross-module half: a product with MULTIPLE historical
/// orders — including a deal line with component snapshots and a
/// variant/modifier line — deletes cleanly through the real
/// CatalogService, and every order row (names, variant, modifiers,
/// deal components, line totals, header money) is byte-for-byte the
/// placement snapshot afterwards, even after the catalog product was
/// renamed/repriced before deletion. Order detail/receipt/kitchen
/// project only these rows (Orders suite), so unchanged rows are
/// unchanged surfaces. The two module contexts use separate
/// in-memory databases, mirroring the module boundary: there is no
/// FK from any order table to Catalog to cascade through.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed
/// verdict is CI.
/// </summary>
public sealed class ProductDeleteOrderHistoryTests : IDisposable
{
    private readonly SqliteConnection _catalogConnection = new("DataSource=:memory:");
    private readonly SqliteConnection _ordersConnection = new("DataSource=:memory:");
    private readonly CatalogDbContext _catalogDb;
    private readonly OrdersDbContext _ordersDb;
    private readonly FakeTenant _tenant = new();
    private readonly Guid _actor = Guid.NewGuid();

    public ProductDeleteOrderHistoryTests()
    {
        _catalogConnection.Open();
        _ordersConnection.Open();
        _catalogDb = new CatalogDbContext(
            new DbContextOptionsBuilder<CatalogDbContext>()
                .UseSqlite(_catalogConnection).Options, _tenant);
        _catalogDb.Database.EnsureCreated();
        _ordersDb = new OrdersDbContext(
            new DbContextOptionsBuilder<OrdersDbContext>()
                .UseSqlite(_ordersConnection).Options, _tenant);
        _ordersDb.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _catalogDb.Dispose();
        _ordersDb.Dispose();
        _catalogConnection.Dispose();
        _ordersConnection.Dispose();
    }

    [Fact]
    public async Task Deleting_an_ordered_product_leaves_every_order_snapshot_unchanged()
    {
        var tenantId = Guid.NewGuid();
        var storeId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var service = new CatalogService(_catalogDb, _tenant,
            new ActorAccessor(_actor), new FixedTime(),
            new FakeStoreResolver(tenantId, storeId),
            new AllowAllPermissions(), new ActiveTenant(),
            entitlements: new GrantedEntitlements());

        // The food, placed on the default menu (category-mandatory:
        // a section first, the merchant path).
        var product = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, section.Id))).Value!;

        // Two historical orders naming that placement, snapshots as
        // sold: order 1 a Large + Extra Cheese line, order 2 a deal
        // line whose components snapshot the same food.
        var variantId = Guid.NewGuid();
        var modifierId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        Order HistoricalOrder(string number, string key, decimal subtotal,
            decimal tax, decimal total, OrderItem line) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            BranchId = branchId, OrderNumber = number,
            Channel = OrderChannel.Staff, OrderType = OrderType.Takeaway,
            CustomerName = "Walk-in Customer", CustomerPhone = "+923001234567",
            Subtotal = subtotal, TaxRatePercent = 10m, TaxAmount = tax,
            Total = total, Currency = "PKR",
            IdempotencyKey = key,
            IdempotencyFingerprint = new string('a', 64),
            CreatedAtUtc = now, UpdatedAtUtc = now,
            Items = new List<OrderItem> { line }
        };
        var burgerLine = new OrderItem
        {
            Id = Guid.NewGuid(), MenuItemId = item.Id, VariantId = variantId,
            ProductName = "Chicken Burger", VariantName = "Large",
            Quantity = 2, UnitPrice = 730m, LineTotal = 1460m,
            PrepNotes = "Toast the bun",
            Modifiers = new List<OrderItemModifier>
            {
                new()
                {
                    Id = Guid.NewGuid(), ModifierId = modifierId,
                    ModifierName = "Extra Cheese", PriceDelta = 80m
                }
            }
        };
        var dealLine = new OrderItem
        {
            Id = Guid.NewGuid(), MenuItemId = Guid.NewGuid(),
            ProductName = "Family Deal", Quantity = 1,
            UnitPrice = 900m, LineTotal = 900m,
            DealComponents = new List<OrderItemDealComponent>
            {
                new()
                {
                    Id = Guid.NewGuid(), ComponentName = "Chicken Burger",
                    Quantity = 2, DisplayOrder = 0
                },
                new()
                {
                    Id = Guid.NewGuid(), ComponentName = "Deal Drink",
                    Quantity = 2, DisplayOrder = 1
                }
            }
        };
        var orderOne = HistoricalOrder(
            "DK-main-20261216-0001", "hist-1", 1460m, 146m, 1606m, burgerLine);
        var orderTwo = HistoricalOrder(
            "DK-main-20261216-0002", "hist-2", 900m, 90m, 990m, dealLine);
        _ordersDb.Orders.AddRange(orderOne, orderTwo);
        await _ordersDb.SaveChangesAsync();
        _ordersDb.ChangeTracker.Clear();

        // The catalog moves on (rename + reprice), then the owner
        // permanently deletes the food.
        var edited = await service.UpdateProductAsync(product.Id,
            new UpdateCatalogProductRequest("Renamed Burger", null, null, 999m, "PKR"));
        Assert.True(edited.IsSuccess, edited.Failure?.Message);
        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        Assert.False((await service.GetProductAsync(product.Id)).IsSuccess);

        // Every historical row is exactly the placement snapshot.
        var orders = await _ordersDb.Orders.IgnoreQueryFilters().AsNoTracking()
            .Include(o => o.Items).ThenInclude(i => i.Modifiers)
            .Include(o => o.Items).ThenInclude(i => i.DealComponents)
            .OrderBy(o => o.OrderNumber).ToListAsync();
        Assert.Equal(2, orders.Count);

        var first = orders[0];
        Assert.Equal(1460m, first.Subtotal);
        Assert.Equal(146m, first.TaxAmount);
        Assert.Equal(1606m, first.Total);
        var firstLine = Assert.Single(first.Items);
        Assert.Equal(item.Id, firstLine.MenuItemId);
        Assert.Equal("Chicken Burger", firstLine.ProductName);
        Assert.Equal("Large", firstLine.VariantName);
        Assert.Equal(2, firstLine.Quantity);
        Assert.Equal(730m, firstLine.UnitPrice);
        Assert.Equal(1460m, firstLine.LineTotal);
        Assert.Equal("Toast the bun", firstLine.PrepNotes);
        var modifier = Assert.Single(firstLine.Modifiers);
        Assert.Equal("Extra Cheese", modifier.ModifierName);
        Assert.Equal(80m, modifier.PriceDelta);

        var second = orders[1];
        Assert.Equal(900m, second.Subtotal);
        Assert.Equal(990m, second.Total);
        var secondLine = Assert.Single(second.Items);
        Assert.Equal("Family Deal", secondLine.ProductName);
        Assert.Equal(900m, secondLine.LineTotal);
        Assert.Equal(2, secondLine.DealComponents.Count);
        Assert.Contains(secondLine.DealComponents,
            c => c.ComponentName == "Chicken Burger" && c.Quantity == 2);
        Assert.Contains(secondLine.DealComponents,
            c => c.ComponentName == "Deal Drink" && c.Quantity == 2);
    }

    // -- Minimal port fakes (the Catalog.Tests shapes, local copies) --

    private sealed class FakeTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id;
            Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(FakeTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class ActorAccessor : IHttpContextAccessor
    {
        public ActorAccessor(Guid actorId) => HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", actorId.ToString()) }, "test"))
        };
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
            => new(2026, 12, 16, 13, 0, 0, TimeSpan.Zero);
    }

    private sealed class FakeStoreResolver(Guid tenantId, Guid storeId) : IStoreResolver
    {
        public Task<StoreSummary?> GetStoreByTenantAsync(
            Guid tenant, CancellationToken ct = default)
            => Task.FromResult<StoreSummary?>(tenant == tenantId
                ? new StoreSummary(storeId, tenantId, "al-noor", StoreStatus.Active, true)
                : null);
        public Task<StoreStatus?> GetStoreStatusAsync(
            Guid tenant, CancellationToken ct = default)
            => Task.FromResult<StoreStatus?>(
                tenant == tenantId ? StoreStatus.Active : null);
    }

    private sealed class AllowAllPermissions : ICatalogPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class ActiveTenant : ICatalogTenantStatusChecker
    {
        public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class GrantedEntitlements : ISubscriptionEntitlementReader
    {
        public Task<EffectiveEntitlementDto> GetEntitlementAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult(new EffectiveEntitlementDto(featureKey,
                EntitlementType.Boolean, Configured: true, Unlimited: false,
                BooleanValue: true, NumericValue: null));
        public Task<bool> HasFeatureAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<decimal?> GetNumericLimitAsync(
            Guid tenantId, string featureKey, CancellationToken ct = default)
            => Task.FromResult<decimal?>(null);
        public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey,
            decimal currentUsage, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<SubscriptionStatus?> GetStatusAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionStatus?>(SubscriptionStatus.Active);
    }
}
