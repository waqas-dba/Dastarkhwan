using System.Globalization;
using System.Text;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-127 (B-19): the orders CSV export. It runs over the SAME OrderListQuery
/// filters as the list (one shared filter application), is gated by
/// orders.view in-layer, follows the Catalog export's formula-injection
/// discipline, and refuses — exporting nothing — when the filter set
/// matches more than the 10,000-row cap.
/// </summary>
public sealed class OrdersExportTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersExportTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions,
        FakeBranchOrderingSettingsReader? settings = null) => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, permissions, _tenantStatus, settings);

    private static string CsvText(OrdersFileDto file)
        => Encoding.UTF8.GetString(file.Content, 3, file.Content.Length - 3);

    [Fact]
    public async Task Export_writes_the_header_and_one_row_per_matching_order()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var order = await OrdersSeed.CreateConfirmedAsync(s, "exp-1");

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery());

        Assert.True(export.IsSuccess, export.Failure?.Code);
        Assert.Equal("text/csv; charset=utf-8", export.Value!.ContentType);
        // UTF-8 BOM, the Catalog export construction (Excel/Urdu).
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, export.Value.Content.Take(3).ToArray());
        var lines = CsvText(export.Value).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("OrderNumber,CreatedAtUtc,BranchId,", lines[0]);
        var row = Assert.Single(lines, l => l.Contains(order.OrderNumber));
        Assert.Contains("Confirmed", row);
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public async Task Export_row_reconciles_with_a_service_charge_configured()
    {
        // D-133 site 7b (R4 review F-1): the export carries every money
        // breakout, so a row for an order with a service charge must
        // reconcile — Subtotal − DiscountAmount + TaxAmount
        // + ServiceChargeAmount + DeliveryCharge == Total. Without the
        // ServiceChargeAmount column this row is 45.00 short.
        var settings = new FakeBranchOrderingSettingsReader
        {
            ServiceChargeRatePercent = 5m,
            TaxRatePercent = 16m
        };
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true), settings);
        var request = OrdersSeed.StaffRequest(s, "exp-sc") with
        {
            DiscountType = OrderDiscountType.Percent,
            DiscountValue = 10m,
            DiscountReason = "Loyal customer"
        };
        var placed = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // Subtotal 1000 − 10% discount = base 900: tax 16% = 144.00,
        // service charge 5% = 45.00, total 900 + 144 + 45 = 1089.
        Assert.Equal(45.00m, placed.Value!.ServiceChargeAmount);
        Assert.Equal(1089m, placed.Value.Total);

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery());

        Assert.True(export.IsSuccess, export.Failure?.Code);
        var lines = CsvText(export.Value!).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var header = lines[0].Split(',');
        // ServiceChargeAmount sits with the other money breakouts, as a
        // sibling of TaxAmount — the pattern of every other A-05 site.
        Assert.Equal(Array.IndexOf(header, "TaxAmount") + 1,
            Array.IndexOf(header, "ServiceChargeAmount"));
        var row = Assert.Single(lines, l => l.Contains(placed.Value.OrderNumber)).Split(',');
        Assert.Equal(header.Length, row.Length);
        decimal Cell(string name) => decimal.Parse(
            row[Array.IndexOf(header, name)], CultureInfo.InvariantCulture);
        Assert.Equal(45.00m, Cell("ServiceChargeAmount"));
        Assert.Equal(
            Cell("Subtotal") - Cell("DiscountAmount") + Cell("TaxAmount")
                + Cell("ServiceChargeAmount") + Cell("DeliveryCharge"),
            Cell("Total"));
    }

    [Fact]
    public async Task Export_honours_the_list_filters()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "exp-2a");
        var pending = await OrdersSeed.CreatePendingAsync(s, "exp-2b");

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery(Status: OrderStatus.Confirmed));

        Assert.True(export.IsSuccess, export.Failure?.Code);
        var text = CsvText(export.Value!);
        Assert.Contains(confirmed.OrderNumber, text);
        Assert.DoesNotContain(pending.OrderNumber, text);
    }

    [Fact]
    public async Task Export_neutralizes_spreadsheet_formula_cells()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var request = OrdersSeed.StaffRequest(s, "exp-3") with { CustomerName = "=2+2" };
        var placed = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery());

        Assert.True(export.IsSuccess, export.Failure?.Code);
        var text = CsvText(export.Value!);
        // The Catalog discipline: a leading = is prefixed with a single
        // quote so the cell renders as text, never as a formula.
        Assert.Contains("'=2+2", text);
        Assert.DoesNotContain(",=2+2", text);
    }

    [Fact]
    public async Task Export_refuses_beyond_the_row_cap_and_exports_nothing()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var rows = Enumerable.Range(0, CoreKit.Orders.Services.OrderService.ExportRowCap + 1).Select(i => new Order
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId, StoreId = s.StoreId, BranchId = s.BranchId,
            OrderNumber = $"DK-CAP-{i:D5}", Channel = OrderChannel.Staff, OrderType = OrderType.Takeaway,
            OrderStatus = OrderStatus.Confirmed, CustomerName = "Cap", CustomerPhone = "+923001234567",
            Subtotal = 100m, Total = 100m, Currency = "PKR",
            IdempotencyKey = $"cap-{i}", IdempotencyFingerprint = new string('a', 64),
            CreatedAtUtc = _time.Now.UtcDateTime
        }).ToArray();
        _db.Orders.AddRange(rows);
        await _db.SaveChangesAsync();

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery());

        Assert.False(export.IsSuccess);
        Assert.Equal("orders.export_limit_exceeded", export.Failure!.Code);
        Assert.Equal(400, export.Failure.HttpStatus);
    }

    [Fact]
    public async Task Export_fails_closed_without_orders_view()
    {
        var noView = new FakeOrdersPermissionChecker(allowAll: false, OrdersPermissionNames.Create);
        var s = Build(noView);

        var export = await s.Service.ExportOrdersCsvAsync(new OrderListQuery());

        Assert.False(export.IsSuccess);
        Assert.Equal("orders.forbidden", export.Failure!.Code);
        Assert.Equal(403, export.Failure.HttpStatus);
    }
}
