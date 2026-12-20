using System.Reflection;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Trusted print snapshot for CoreKit.Printing (D-173): explicit
/// tenant, foreign ≡ missing (null), snapshot-first names/money, and
/// the discount reason structurally absent from the seam. No
/// permission leg here — Printing enforces permission + own-branch.
/// </summary>
public sealed class OrdersPrintSnapshotReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersPrintSnapshotReaderTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings);

    [Fact]
    public async Task Snapshot_reads_the_order_for_its_tenant_only()
    {
        var s = Build();
        var placed = await OrdersSeed.CreatePendingAsync(s, "print-snap-1");
        var reader = new OrderPrintSnapshotReader(_db, _stores, _stores);

        var snapshot = await reader.GetPrintSnapshotAsync(s.TenantId, placed.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(placed.Id, snapshot!.OrderId);
        Assert.Equal(s.TenantId, snapshot.TenantId);
        Assert.Equal(s.BranchId, snapshot.BranchId);
        Assert.Equal(placed.OrderNumber, snapshot.OrderNumber);
        Assert.Equal(placed.Total, snapshot.Total);
        Assert.Equal(snapshot.Total - (snapshot.AmountPaid - snapshot.AmountRefunded),
            snapshot.OutstandingAmount);
        Assert.NotEmpty(snapshot.Items);
        Assert.All(snapshot.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.ProductName)));

        // Foreign tenant and missing order are indistinguishable.
        Assert.Null(await reader.GetPrintSnapshotAsync(Guid.NewGuid(), placed.Id));
        Assert.Null(await reader.GetPrintSnapshotAsync(s.TenantId, Guid.NewGuid()));
    }

    [Fact]
    public void Snapshot_dto_structurally_has_no_discount_reason()
    {
        foreach (var property in typeof(OrderPrintSnapshotDto)
                     .GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.DoesNotContain("DiscountReason", property.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Reason", property.Name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
