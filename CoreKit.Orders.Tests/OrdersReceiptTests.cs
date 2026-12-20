using System.Collections;
using System.Reflection;
using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using Microsoft.EntityFrameworkCore;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Order receipt / itemized bill (D-119, F2 — PRD §8): a pure read model
/// over the order's frozen F1 snapshots — no new table, no recomputation.
/// The fake validator prices the scenario's line at 500 per unit, so the
/// standard StaffRequest (quantity 2) has a subtotal of exactly 1000.
/// Same harness shape as OrdersMoneyCompositionTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersReceiptTests : IDisposable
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

    public OrdersReceiptTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus, _settings);

    /// <summary>The F1-composed order used across this class: subtotal 1000,
    /// 10% percent discount (100 off), 10% tax on the discounted base (90),
    /// 150 delivery fee — total 1140, every figure a placement snapshot.</summary>
    private async Task<OrderDetailDto> PlaceDiscountedTaxedDeliveryOrderAsync(OrdersScenario s, string key)
    {
        _settings.DeliveryFeeAmount = 150m;
        _settings.TaxRatePercent = 10m;
        var placed = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, key, orderType: OrderType.Delivery) with
            {
                DeliveryAddress = "House 1, Street 2",
                DiscountType = OrderDiscountType.Percent,
                DiscountValue = 10m,
                DiscountReason = "Loyal customer"
            });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(1140m, placed.Value!.Total);
        return placed.Value;
    }

    [Fact]
    public async Task Staff_receipt_reconciles_with_the_F1_snapshots()
    {
        var s = Build();
        var placed = await PlaceDiscountedTaxedDeliveryOrderAsync(s, "rcpt-1");

        var receipt = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        var r = receipt.Value!;
        Assert.Equal(placed.Id, r.OrderId);
        Assert.Equal(placed.OrderNumber, r.OrderNumber);
        Assert.Equal(s.BranchId, r.BranchId);
        Assert.Equal("Main Branch", r.BranchName);
        Assert.Equal(OrdersSeed.Slug, r.StoreSlug);
        Assert.Equal(OrderChannel.Staff, r.Channel);
        Assert.Equal(OrderType.Delivery, r.OrderType);
        Assert.Equal("House 1, Street 2", r.DeliveryAddress);
        // The §8 invoice shape, exactly the placement snapshots:
        // (1000 − 100) + 90 tax + 150 delivery = 1140.
        Assert.Equal(1000m, r.Subtotal);
        Assert.Equal(OrderDiscountType.Percent, r.DiscountType);
        Assert.Equal(10m, r.DiscountValue);
        Assert.Equal(100m, r.DiscountAmount);
        Assert.Equal("Loyal customer", r.DiscountReason);
        Assert.Equal(10m, r.TaxRatePercent);
        Assert.Equal(90m, r.TaxAmount);
        Assert.Equal(150m, r.DeliveryCharge);
        Assert.Equal(1140m, r.Total);
        Assert.Equal(r.Total, (r.Subtotal - r.DiscountAmount) + r.TaxAmount + r.DeliveryCharge);
        Assert.Equal("PKR", r.Currency);
        // The line snapshots ride along, priced as sold.
        var item = Assert.Single(r.Items);
        Assert.Equal("Chicken Burger", item.ProductName);
        Assert.Equal(2, item.Quantity);
        // Nothing collected yet: the full total is outstanding, no payments.
        Assert.Equal(0m, r.AmountPaid);
        Assert.Equal(0m, r.AmountRefunded);
        Assert.Equal(1140m, r.OutstandingAmount);
        Assert.Empty(r.Payments);
    }

    [Fact]
    public async Task Receipt_shows_the_balance_across_payment_and_partial_refund()
    {
        var s = Build();
        var placed = await PlaceDiscountedTaxedDeliveryOrderAsync(s, "rcpt-pay");

        // Unpaid: the whole total is the balance due.
        var unpaid = await s.Service.GetReceiptAsync(placed.Id);
        Assert.Equal(1140m, unpaid.Value!.OutstandingAmount);
        Assert.Equal(PaymentStatus.Unpaid, unpaid.Value.PaymentStatus);

        // D-149: delivery cash is collected through the COD path.
        await OrdersSeed.CollectCodAsync(s, placed);

        var settled = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(settled.IsSuccess, settled.Failure?.Code);
        Assert.Equal(1140m, settled.Value!.AmountPaid);
        Assert.Equal(0m, settled.Value.OutstandingAmount);
        var collection = Assert.Single(settled.Value.Payments);
        Assert.Equal(PaymentStatus.Paid, collection.Status);
        Assert.Equal(1140m, collection.Amount);

        // A partial refund re-opens exactly the refunded amount as the
        // balance: outstanding is NET of refunds, never the raw total.
        var refunded = await s.Service.RefundPaymentAsync(placed.Id,
            new RefundOrderPaymentRequest(200m, OrderPaymentMethod.Cash, "rcpt-refund-1"));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);

        var afterRefund = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(afterRefund.IsSuccess, afterRefund.Failure?.Code);
        Assert.Equal(1140m, afterRefund.Value!.AmountPaid);
        Assert.Equal(200m, afterRefund.Value.AmountRefunded);
        Assert.Equal(200m, afterRefund.Value.OutstandingAmount);
        Assert.Equal(2, afterRefund.Value.Payments.Count);
        Assert.Contains(afterRefund.Value.Payments,
            p => p.Status == PaymentStatus.Refunded && p.Amount == 200m);
    }

    [Fact]
    public async Task A_foreign_tenants_order_has_no_receipt()
    {
        var s = Build();
        var placed = await OrdersSeed.CreatePendingAsync(s, "rcpt-foreign");

        // The same order id under another tenant's context: the tenant
        // query filter makes it invisible — orders.not_found, not a leak.
        _tenant.Id = Guid.NewGuid();
        var receipt = await s.Service.GetReceiptAsync(placed.Id);
        Assert.False(receipt.IsSuccess);
        Assert.Equal("orders.not_found", receipt.Failure!.Code);
        Assert.Equal(404, receipt.Failure.HttpStatus);
    }

    [Fact]
    public async Task The_receipt_requires_orders_view()
    {
        var s = Build();
        var placed = await OrdersSeed.CreatePendingAsync(s, "rcpt-guard");
        var denied = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup, _validator,
            _availability, _menuReader, new FakeOrdersPermissionChecker(allowAll: false), _tenantStatus, _settings);

        var receipt = await denied.GetReceiptAsync(placed.Id);
        Assert.False(receipt.IsSuccess);
        Assert.Equal("orders.forbidden", receipt.Failure!.Code);
        Assert.Equal(403, receipt.Failure.HttpStatus);
    }

    [Fact]
    public async Task Public_receipt_happy_path_carries_the_snapshot_figures()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-pub-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        var r = receipt.Value!;
        Assert.Equal(placed.Value.OrderNumber, r.OrderNumber);
        Assert.Equal("Main Branch", r.BranchName);
        // B9: StoreName comes from the receipt identity; BranchCode is the
        // stable public branch identity consumers match on.
        Assert.Equal("Al Noor", r.StoreName);
        Assert.Equal(OrdersSeed.BranchCode, r.BranchCode);
        Assert.Equal(OrderType.Takeaway, r.OrderType);
        Assert.Equal(OrderStatus.PendingConfirmation, r.Status);
        Assert.Equal(1000m, r.Subtotal);
        Assert.Equal(0m, r.DiscountAmount);
        Assert.Equal(1000m, r.Total);
        Assert.Equal(0m, r.AmountPaid);
        Assert.Equal(1000m, r.OutstandingAmount);
        Assert.Single(r.Items);
    }

    [Fact]
    public async Task E07_public_receipt_and_status_carry_type_deal_components_and_rejection_reason()
    {
        var s = Build();
        _validator.DealComponents[s.BurgerItemId] = new[]
        {
            new CatalogDealComponentSnapshotDto("Chicken Burger", 1),
            new CatalogDealComponentSnapshotDto("Fries", 1),
        };
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-e07-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var number = placed.Value!.OrderNumber;
        var token = placed.Value.AccessToken;

        // Live order: type present, no reason invented.
        var live = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, number, "03007654321", token);
        Assert.True(live.IsSuccess, live.Failure?.Code);
        Assert.Equal(OrderType.Takeaway, live.Value!.OrderType);
        Assert.Null(live.Value.StatusReason);

        // Staff reject with a reason: status + receipt tell the
        // customer why, and the deal line shows its composition.
        var orderId = _db.Orders.IgnoreQueryFilters()
            .Where(o => o.OrderNumber == number).Select(o => o.Id).First();
        var detail = await s.Service.GetOrderAsync(orderId);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        // Round-4 P1-1: staff tap a plain reason and add an internal
        // note (ReasonPicker composeReason: "<tapped> \u2014 <note>").
        await OrdersSeed.TransitionAsync(s, detail.Value!, OrderStatus.Rejected,
            reason: "We are closing now \u2014 staff note: gas leak, do not tell customer");

        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, number, "03007654321", token);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal(OrderStatus.Rejected, status.Value!.Status);
        // Only the tapped plain reason reaches the customer.
        Assert.Equal("We are closing now", status.Value.StatusReason);
        Assert.DoesNotContain("gas leak", status.Value.StatusReason);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, number, "03007654321", token);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal("We are closing now", receipt.Value!.StatusReason);
        Assert.DoesNotContain("gas leak", receipt.Value.StatusReason);
        var line = Assert.Single(receipt.Value.Items);
        Assert.True(line.IsDeal);
        Assert.Equal(2, line.Components!.Count);
        Assert.Contains(line.Components, c => c.Name == "Fries" && c.Quantity == 1);
    }

    [Fact]
    public async Task Q03_receipt_snapshots_price_history_and_identity_survive_rename_and_reprice()
    {
        var s = Build();
        _validator.DealComponents[s.BurgerItemId] = new[]
        {
            new CatalogDealComponentSnapshotDto("Chicken Burger", 1),
            new CatalogDealComponentSnapshotDto("Fries", 1),
        };
        // Deal leg 900, 10% off -> unit 500 in this fake's price book is
        // the charged leg; history says original 900 / save 250 a unit.
        _validator.PriceHistory[s.BurgerItemId] =
            (900m, CatalogDiscountType.Percentage, 10m, 250m);
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-q03-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // Rename store + branch and reprice the deal AFTER placement:
        // the receipt must keep the as-sold identity and figures.
        _lookup.AddStore(s.TenantId, s.StoreId, OrdersSeed.Slug, "Renamed Shop");
        _lookup.AddBranch(OrdersSeed.Slug, s.BranchId, OrdersSeed.BranchCode, "Renamed Branch");
        _stores.AddBranchWithId(s.TenantId, s.StoreId, s.BranchId, OrdersSeed.BranchCode, "Renamed Branch");
        _validator.UnitPrices[s.BurgerItemId] = 9999m;
        _validator.PriceHistory[s.BurgerItemId] = (9999m, null, null, null);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal("Al Noor", receipt.Value!.StoreName);
        Assert.Equal("Main Branch", receipt.Value.BranchName);
        var line = Assert.Single(receipt.Value.Items);
        Assert.Equal(900m, line.OriginalUnitPrice);
        Assert.Equal(ProductDiscountType.Percentage, line.DiscountType);
        Assert.Equal(10m, line.DiscountValue);
        Assert.Equal(250m, line.SavingsAmount);
        Assert.Equal(500m, line.UnitPrice);

        // Staff detail carries the same frozen history.
        var orderId = _db.Orders.IgnoreQueryFilters()
            .Where(o => o.OrderNumber == placed.Value.OrderNumber).Select(o => o.Id).First();
        var detail = await s.Service.GetOrderAsync(orderId);
        var staffLine = Assert.Single(detail.Value!.Items);
        Assert.Equal(900m, staffLine.OriginalUnitPrice);
        Assert.Equal(250m, staffLine.SavingsAmount);
    }

    [Fact]
    public async Task P1_1_free_text_other_reason_is_never_projected_verbatim()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-p11-other"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var number = placed.Value!.OrderNumber;
        var token = placed.Value.AccessToken;
        var orderId = _db.Orders.IgnoreQueryFilters()
            .Where(o => o.OrderNumber == number).Select(o => o.Id).First();
        var detail = await s.Service.GetOrderAsync(orderId);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        // "Other \u2014 write the reason": entirely free text, internal.
        await OrdersSeed.TransitionAsync(s, detail.Value!, OrderStatus.Rejected,
            reason: "Internal: customer is on the no-serve list, manager decision");

        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, number, "03007654321", token);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal("The shop could not take this order right now", status.Value!.StatusReason);
        Assert.DoesNotContain("no-serve", status.Value.StatusReason);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, number, "03007654321", token);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal("The shop could not take this order right now", receipt.Value!.StatusReason);
        Assert.DoesNotContain("no-serve", receipt.Value.StatusReason);
    }

    [Fact]
    public async Task B9_receipt_survives_store_going_unpublic_but_wrong_phone_still_collapses()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-b9-unpublic"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        _lookup.MakeUnpublic(OrdersSeed.Slug);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal("Al Noor", receipt.Value!.StoreName);
        Assert.Equal(OrdersSeed.BranchCode, receipt.Value.BranchCode);

        var wrongPhone = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value.OrderNumber, "03009999999", placed.Value.AccessToken);
        Assert.False(wrongPhone.IsSuccess);
        Assert.Equal("orders.not_found", wrongPhone.Failure!.Code);
        // Status keeps the public-visibility gate (browsing plane).
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.Value.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.False(status.IsSuccess);
    }

    [Fact]
    public async Task Public_receipt_failures_are_one_identical_not_found()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "rcpt-pub-oracle"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var number = placed.Value!.OrderNumber;

        var token = placed.Value.AccessToken;
        var wrongPhone = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, number, "03009999999", token);
        var unknownNumber = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, "DK-main-20261209-9999", "03007654321", token);
        var unknownStore = await s.Service.GetPublicReceiptAsync("no-such-store", number, "03007654321", token);
        var malformedPhone = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, number, "not-a-phone", token);
        var nullPhone = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, number, null, token);
        // S-01 legs: correct number+phone with NO token (the L4-01
        // credential) and with a malformed token collapse identically.
        var noToken = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, number, "03007654321", null);
        var malformedToken = await s.Service.GetPublicReceiptAsync(OrdersSeed.Slug, number, "03007654321", "not-a-token");

        foreach (var failure in new[] { wrongPhone, unknownNumber, unknownStore, malformedPhone, nullPhone, noToken, malformedToken })
        {
            Assert.False(failure.IsSuccess);
            Assert.Equal("orders.not_found", failure.Failure!.Code);
            Assert.Equal("The order was not found.", failure.Failure.Message);
            Assert.Equal(404, failure.Failure.HttpStatus);
        }
    }

    [Fact]
    public async Task Staff_receipt_is_immune_to_later_fee_and_tax_changes()
    {
        var s = Build();
        var placed = await PlaceDiscountedTaxedDeliveryOrderAsync(s, "rcpt-snap");

        var before = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(before.IsSuccess, before.Failure?.Code);
        var b = before.Value!;

        // The branch delivery fee and the store tax rate change afterwards...
        _settings.DeliveryFeeAmount = 999m;
        _settings.TaxRatePercent = 50m;

        // ...and every money figure on the re-read receipt is the frozen
        // placement snapshot, unchanged (fee 150, tax 10% / 90, total 1140).
        var after = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(after.IsSuccess, after.Failure?.Code);
        var a = after.Value!;
        Assert.Equal(b.Subtotal, a.Subtotal);
        Assert.Equal(b.DiscountType, a.DiscountType);
        Assert.Equal(b.DiscountValue, a.DiscountValue);
        Assert.Equal(b.DiscountAmount, a.DiscountAmount);
        Assert.Equal(b.DiscountReason, a.DiscountReason);
        Assert.Equal(b.TaxRatePercent, a.TaxRatePercent);
        Assert.Equal(b.TaxAmount, a.TaxAmount);
        Assert.Equal(b.DeliveryCharge, a.DeliveryCharge);
        Assert.Equal(b.Total, a.Total);
        Assert.Equal(b.Currency, a.Currency);
        Assert.Equal(b.AmountPaid, a.AmountPaid);
        Assert.Equal(b.AmountRefunded, a.AmountRefunded);
        Assert.Equal(b.OutstandingAmount, a.OutstandingAmount);
        // The expected snapshot values themselves, not just self-consistency:
        Assert.Equal(1000m, a.Subtotal);
        Assert.Equal(100m, a.DiscountAmount);
        Assert.Equal(10m, a.TaxRatePercent);
        Assert.Equal(90m, a.TaxAmount);
        Assert.Equal(150m, a.DeliveryCharge);
        Assert.Equal(1140m, a.Total);
        Assert.Equal(1140m, a.OutstandingAmount);
        // Line money is frozen too.
        var beforeItem = Assert.Single(b.Items);
        var afterItem = Assert.Single(a.Items);
        Assert.Equal(beforeItem.UnitPrice, afterItem.UnitPrice);
        Assert.Equal(beforeItem.LineTotal, afterItem.LineTotal);
        Assert.Equal(beforeItem.Quantity, afterItem.Quantity);
    }

    [Fact]
    public void The_public_receipt_dto_carries_no_internal_ids_or_phone()
    {
        // The public projection is a need-to-know surface: no internal Guid
        // and no customer phone can ride it, by construction — anywhere in
        // its type graph. This walks the graph RECURSIVELY (nested DTOs and
        // collection element types included), so reusing a staff DTO with
        // Guid properties on any nested line/modifier fails here, not in
        // production (D-119 review fix-up: the original flat check missed
        // exactly that leak through OrderItemDto).
        var visited = new HashSet<Type>();
        var pending = new Queue<Type>();
        pending.Enqueue(typeof(PublicOrderReceiptDto));
        while (pending.Count > 0)
        {
            var type = pending.Dequeue();
            if (!visited.Add(type)) continue;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(
                    property.PropertyType == typeof(Guid) || property.PropertyType == typeof(Guid?),
                    $"{type.Name}.{property.Name} is a Guid — internal ids must not ride the public receipt.");
                Assert.False(
                    property.Name.Contains("Phone", StringComparison.Ordinal),
                    $"{type.Name}.{property.Name} names a phone — the customer's phone must not ride the public receipt.");
                EnqueueGraphTypes(property.PropertyType, pending);
            }
        }

        // The walk must actually have reached the nested line/modifier DTOs,
        // otherwise the recursion above proves nothing.
        Assert.Contains(typeof(PublicOrderReceiptItemDto), visited);
        Assert.Contains(typeof(PublicOrderReceiptModifierDto), visited);
    }

    // -------------------------------------------------------------------
    // Printer module MVP (2026-12-19): the additive print projection —
    // snapshot-first store/branch names, section + delivery
    // instructions from the order snapshots, and the branch display
    // identity (logo/phones/address/timezone) through Store's
    // staff-scoped resolver, so the printed receipt/kitchen ticket
    // render from this one authorised payload.
    // -------------------------------------------------------------------

    [Fact]
    public async Task Receipt_print_fields_are_snapshot_first_with_branch_identity()
    {
        var s = Build();
        var placed = await PlaceDiscountedTaxedDeliveryOrderAsync(s, "rcpt-print");

        // The placement snapshots as sold, plus the kitchen-only facts
        // that must never ride the new print fields.
        var order = await _db.Orders.Include(o => o.Items).FirstAsync(o => o.Id == placed.Id);
        order.StoreNameSnapshot = "Snapshot Store";
        order.BranchNameSnapshot = "Snapshot Branch";
        order.SectionNameSnapshot = "Family Hall";
        order.TableNameSnapshot = "T-7";
        order.DeliveryInstructions = "Ring the bell twice";
        order.Items.First().PrepNotes = "SECRET PREP NOTE";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // The live store/branch are renamed after placement; the
        // identity resolver answers the current display facts.
        _stores.RenameLive(s.TenantId, s.BranchId, "Renamed Store", "Renamed Branch");
        _stores.ReceiptIdentity = new BranchReceiptIdentity(
            "https://example.test/logo.png", "02134567890", "03009998888",
            "Shop 4, Main Road, Karachi", "Asia/Karachi");

        var receipt = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        var r = receipt.Value!;

        // Snapshot-first: a reprint after the rename matches the original.
        Assert.Equal("Snapshot Store", r.StoreName);
        Assert.Equal("Snapshot Branch", r.BranchName);
        Assert.Equal("Family Hall", r.SectionName);
        Assert.Equal("T-7", r.TableName);
        Assert.Equal("Ring the bell twice", r.DeliveryInstructions);
        Assert.Equal("https://example.test/logo.png", r.StoreLogoUrl);
        Assert.Equal("02134567890", r.StorePhone);
        Assert.Equal("03009998888", r.BranchPhone);
        Assert.Equal("Shop 4, Main Road, Karachi", r.BranchAddress);
        Assert.Equal("Asia/Karachi", r.BranchTimezone);

        // No leak onto the print fields: neither the kitchen prep note
        // nor the discount reason appears in any of them, and the
        // identity contract itself carries no Guid that could print.
        foreach (var field in new[]
                 {
                     r.StoreName, r.BranchName, r.SectionName, r.TableName,
                     r.DeliveryInstructions, r.StoreLogoUrl, r.StorePhone,
                     r.BranchPhone, r.BranchAddress, r.BranchTimezone
                 })
        {
            Assert.NotNull(field);
            Assert.DoesNotContain("SECRET PREP NOTE", field);
            Assert.DoesNotContain("Loyal customer", field);
            Assert.False(Guid.TryParse(field, out _));
        }
        Assert.DoesNotContain(typeof(BranchReceiptIdentity).GetProperties(),
            p => p.PropertyType == typeof(Guid) || p.PropertyType == typeof(Guid?));
    }

    [Fact]
    public async Task Receipt_print_fields_are_null_when_identity_is_unwired()
    {
        var s = Build();
        var placed = await PlaceDiscountedTaxedDeliveryOrderAsync(s, "rcpt-print-null");

        // No identity registered on the fake (the unwired-composition
        // shape): the print fields answer null — absent, never
        // invented — while the snapshot branch name still prints.
        var receipt = await s.Service.GetReceiptAsync(placed.Id);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        var r = receipt.Value!;
        Assert.Equal("Main Branch", r.BranchName);
        Assert.Null(r.StoreLogoUrl);
        Assert.Null(r.StorePhone);
        Assert.Null(r.BranchPhone);
        Assert.Null(r.BranchAddress);
        Assert.Null(r.BranchTimezone);
    }

    /// <summary>Queues the types reachable from <paramref name="type"/>:
    /// collection element types, generic arguments and nullable underlyings
    /// are unwrapped, and only non-System reference shapes are expanded
    /// (scalars, strings, dates and enums are leaves).</summary>
    private static void EnqueueGraphTypes(Type type, Queue<Type> pending)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            EnqueueGraphTypes(underlying, pending);
            return;
        }
        if (type.IsArray)
        {
            EnqueueGraphTypes(type.GetElementType()!, pending);
            return;
        }
        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
                EnqueueGraphTypes(argument, pending);
            // A generic non-collection DTO still has its own properties to
            // walk; collections themselves are leaves once unwrapped.
            if (!typeof(IEnumerable).IsAssignableFrom(type))
                pending.Enqueue(type);
            return;
        }
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
            || type == typeof(Guid))
            return;
        if (type.Namespace is not null && type.Namespace.StartsWith("System", StringComparison.Ordinal))
            return;
        pending.Enqueue(type);
    }
}
