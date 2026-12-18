using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Must-fix round (2026-12-17): (4) erasure scrubs history reasons /
/// suspicious notes / notifications and customer export returns ALL
/// orders; (6) amendment validates before mutating, mirroring
/// placement; (10) saved-pin coordinate validation on the address book.
/// </summary>
public sealed class OrdersMustFixErasureAmendmentTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();

    public OrdersMustFixErasureAmendmentTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private async Task<OrderDetailDto> PlaceAsync(OrdersScenario s, string key,
        string phone = "03001234567", OrderType type = OrderType.Takeaway)
    {
        var request = OrdersSeed.StaffRequest(s, key, orderType: type) with
        {
            CustomerName = "Ahmad Raza",
            CustomerPhone = phone,
            DeliveryAddress = type == OrderType.Delivery ? "House 1, Street 2" : null,
        };
        var result = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    /// <summary>Plants the off-order-row personal traces erasure must
    /// scrub: a history reason naming the customer, a suspicious-check
    /// note, a staff notification (+ read row), a line note and a
    /// discount reason.</summary>
    private async Task PlantTracesAsync(OrdersScenario s, Guid orderId)
    {
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        order.DiscountReason = "Regular Ahmad, phone 03001234567";
        var item = await _db.OrderItems.FirstAsync(i => i.OrderId == orderId);
        item.Notes = "Call Ahmad on 03001234567";
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(), OrderId = orderId, Kind = OrderHistoryKind.Amendment,
            FromStatus = order.OrderStatus, ToStatus = order.OrderStatus,
            ActorUserId = _actor, ActorKind = OrderActorKind.Staff,
            Reason = "fix | phone +923001234567 -> +923219876543",
            CreatedAtUtc = _time.Now.UtcDateTime,
        });
        _db.SuspiciousReviews.Add(new OrderSuspiciousReview
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId, OrderId = orderId,
            Outcome = SuspiciousReviewOutcome.CustomerContacted,
            Note = "Spoke to Ahmad at House 1",
            ActorUserId = _actor, CreatedAtUtc = _time.Now.UtcDateTime,
        });
        var notification = new OrderNotification
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId,
            Kind = OrderNotificationKind.NewOrder, OrderId = orderId,
            OrderNumber = order.OrderNumber, BranchId = s.BranchId,
            Channel = order.Channel, OrderType = order.OrderType,
            Total = order.Total, Currency = order.Currency,
            CreatedAtUtc = _time.Now.UtcDateTime,
        };
        _db.OrderNotifications.Add(notification);
        _db.OrderNotificationReads.Add(new OrderNotificationRead
        {
            NotificationId = notification.Id, UserId = _actor,
            ReadAtUtc = _time.Now.UtcDateTime,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task AssertTracesScrubbedAsync(Guid orderId)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.Id == orderId);
        Assert.Equal(OrderService.ErasedCustomerName, order.CustomerName);
        Assert.Null(order.DiscountReason);
        Assert.All(await _db.OrderStatusHistory.AsNoTracking()
                .Where(h => h.OrderId == orderId).ToListAsync(),
            h => Assert.Null(h.Reason));
        Assert.All(await _db.OrderItems.AsNoTracking()
                .Where(i => i.OrderId == orderId).ToListAsync(),
            i => Assert.Null(i.Notes));
        Assert.All(await _db.SuspiciousReviews.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.OrderId == orderId).ToListAsync(),
            r => Assert.Null(r.Note));
        Assert.Empty(await _db.OrderNotifications.IgnoreQueryFilters().AsNoTracking()
            .Where(n => n.OrderId == orderId).ToListAsync());
    }

    [Fact]
    public async Task Tenant_erasure_scrubs_history_suspicious_notifications_and_saved_pin()
    {
        var s = Build();
        var placed = await PlaceAsync(s, "mf4-tenant", type: OrderType.Delivery);
        await PlantTracesAsync(s, placed.Id);
        // Saved pin on the captured customer address.
        var address = await _db.CustomerAddresses.FirstAsync();
        address.Latitude = 33.7m;
        address.Longitude = 73.0m;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var erased = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);

        await AssertTracesScrubbedAsync(placed.Id);
        var afterAddress = await _db.CustomerAddresses.AsNoTracking().SingleAsync();
        Assert.Null(afterAddress.Latitude);
        Assert.Null(afterAddress.Longitude);
        // Money untouched.
        var after = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.Id == placed.Id);
        Assert.Equal(placed.Total, after.Total);
    }

    [Fact]
    public async Task Customer_erasure_scrubs_traces_and_unlinked_phone_orders()
    {
        var s = Build();
        var placed = await PlaceAsync(s, "mf4-customer");
        await PlantTracesAsync(s, placed.Id);
        var customer = await _db.Customers.IgnoreQueryFilters().SingleAsync();
        // An unlinked order carrying the same phone (backfill miss).
        var unlinked = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.Id == placed.Id);
        _db.Orders.Add(new Order
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId, StoreId = s.StoreId,
            BranchId = s.BranchId, OrderNumber = unlinked.OrderNumber + "-U",
            Channel = unlinked.Channel, OrderType = unlinked.OrderType,
            CustomerName = "Ahmad Raza", CustomerPhone = customer.NormalizedPhone,
            Subtotal = 100m, Total = 100m, Currency = "PKR",
            IdempotencyKey = "mf4-unlinked-key-0001", IdempotencyFingerprint = "x",
            CreatedAtUtc = _time.Now.UtcDateTime,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var erased = await s.Service.EraseCustomerAsync(
            customer.Id, new EraseCustomerRequest(true));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);

        await AssertTracesScrubbedAsync(placed.Id);
        var unlinkedAfter = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.OrderNumber.EndsWith("-U"));
        Assert.Equal(OrderService.ErasedCustomerName, unlinkedAfter.CustomerName);
        Assert.Equal(string.Empty, unlinkedAfter.CustomerPhone);
    }

    [Fact]
    public async Task Customer_export_returns_all_orders_beyond_one_page()
    {
        var s = Build();
        var placed = await PlaceAsync(s, "mf4-export");
        var customer = await _db.Customers.IgnoreQueryFilters().SingleAsync();
        for (var i = 0; i < 104; i++)
        {
            _db.Orders.Add(new Order
            {
                Id = Guid.NewGuid(), TenantId = s.TenantId, StoreId = s.StoreId,
                BranchId = s.BranchId, OrderNumber = $"DK-MAIN-20261209-{1000 + i}",
                Channel = OrderChannel.Staff, OrderType = OrderType.Takeaway,
                CustomerName = "Ahmad Raza", CustomerPhone = customer.NormalizedPhone,
                CustomerId = customer.Id,
                Subtotal = 100m, Total = 100m, Currency = "PKR",
                IdempotencyKey = $"mf4-export-key-{i:D4}-pad", IdempotencyFingerprint = "x",
                CreatedAtUtc = _time.Now.UtcDateTime.AddMinutes(i + 1),
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _ = placed;

        var export = await s.Service.ExportCustomerAsync(customer.Id);
        Assert.True(export.IsSuccess, export.Failure?.Code);
        Assert.Equal(105, export.Value!.Orders.Count);
    }

    [Fact]
    public async Task Amendment_refusal_mutates_nothing_and_mirrors_placement_rules()
    {
        var s = Build();
        var placed = await PlaceAsync(s, "mf6-amend", type: OrderType.Delivery);
        var itemId = placed.Items[0].Id;

        // Bad phone + a good name change in the same request: refused,
        // and the name change must NOT be sitting in the change tracker.
        var badPhone = await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "correct contact", CustomerName: "New Name", CustomerPhone: "12345"));
        Assert.False(badPhone.IsSuccess);
        Assert.Equal("orders.validation", badPhone.Failure!.Code);

        // Unknown line after a contact change: same discipline.
        var badLine = await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "correct qty", CustomerName: "New Name",
            Lines: new[] { new AmendOrderLineRequest(Guid.NewGuid(), 3) }));
        Assert.False(badLine.IsSuccess);

        // Duplicate line, blank name, blank delivery address.
        Assert.False((await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "dup", Lines: new[]
            {
                new AmendOrderLineRequest(itemId, 3),
                new AmendOrderLineRequest(itemId, 4),
            }))).IsSuccess);
        Assert.False((await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "blank name", CustomerName: "   "))).IsSuccess);
        Assert.False((await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "blank address", DeliveryAddress: "  "))).IsSuccess);
        Assert.False((await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "long name", CustomerName: new string('x', 161)))).IsSuccess);

        // A later save on the same scoped context persists none of it.
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var after = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.Id == placed.Id);
        Assert.Equal("Ahmad Raza", after.CustomerName);
        Assert.Equal("+923001234567", after.CustomerPhone);
        Assert.Equal("House 1, Street 2", after.DeliveryAddress);
        Assert.Equal(placed.Total, after.Total);
    }

    [Fact]
    public async Task Amendment_stores_normalized_phone_and_recomputes_from_snapshot()
    {
        var s = Build();
        var placed = await PlaceAsync(s, "mf6-valid");
        var item = placed.Items[0];

        var amended = await s.Service.AmendOrderAsync(placed.Id, new AmendOrderRequest(
            "customer called", CustomerPhone: "0321 9876543",
            Lines: new[] { new AmendOrderLineRequest(item.Id, item.Quantity + 1) }));
        Assert.True(amended.IsSuccess, amended.Failure?.Code);
        Assert.Equal("+923219876543", amended.Value!.CustomerPhone);
        // One more unit at the frozen composed unit price.
        Assert.Equal(placed.Subtotal + item.UnitPrice, amended.Value.Subtotal);
    }

    [Theory]
    [InlineData("999", "73.0")]     // latitude out of range
    [InlineData("33.7", "-999")]    // longitude out of range
    [InlineData("0", "0")]          // placeholder pin
    [InlineData("33.7", null)]      // one-sided
    [InlineData(null, "73.0")]      // one-sided
    public async Task Saved_pin_must_be_a_valid_coordinate_pair(string? latText, string? lngText)
    {
        decimal? lat = latText is null ? null : decimal.Parse(latText);
        decimal? lng = lngText is null ? null : decimal.Parse(lngText);
        var s = Build();
        await PlaceAsync(s, "mf10-pin");
        var customer = await _db.Customers.IgnoreQueryFilters().SingleAsync();

        var refused = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("House 9", Latitude: lat, Longitude: lng));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.validation", refused.Failure!.Code);

        var accepted = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("House 9", Latitude: 33.7m, Longitude: 73.0m));
        Assert.True(accepted.IsSuccess, accepted.Failure?.Code);
    }
}
