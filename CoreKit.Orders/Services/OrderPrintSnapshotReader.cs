using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>Trusted print-snapshot read for Printing's order port
/// (D-173). Separate from OrderService on purpose (the
/// OrderDeliveryFactsReader discipline): explicit tenant, missing =
/// null, no permission leg — Printing enforces permission +
/// own-branch before mapping. Snapshot-first names exactly as
/// GetReceiptAsync composes them; the live branch/store names and
/// table name are only the pre-snapshot fallbacks. The discount
/// reason never leaves Orders through this seam.</summary>
public sealed class OrderPrintSnapshotReader : IOrderPrintSnapshotReader
{
    private readonly OrdersDbContext _db;
    private readonly IStoreResolver? _stores;
    private readonly IBranchResolver? _branches;
    private readonly IBranchTableResolver? _tableNames;

    public OrderPrintSnapshotReader(OrdersDbContext db,
        IStoreResolver? stores = null, IBranchResolver? branches = null,
        IBranchTableResolver? tableNames = null)
    {
        _db = db;
        _stores = stores;
        _branches = branches;
        _tableNames = tableNames;
    }

    public async Task<OrderPrintSnapshotDto?> GetPrintSnapshotAsync(
        Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.Items).ThenInclude(i => i.DealComponents)
            .AsSplitQuery()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == orderId, ct);
        if (order is null) return null;

        var branchName = order.BranchNameSnapshot
            ?? (_branches is null
                ? null
                : (await _branches.GetBranchAsync(tenantId, order.BranchId, ct))?.Name)
            ?? string.Empty;
        var storeName = order.StoreNameSnapshot
            ?? (_stores is null
                ? null
                : (await _stores.GetStoreByTenantAsync(tenantId, ct))?.Name);
        var tableName = order.TableNameSnapshot
            ?? (order.TableId is { } tableId && _tableNames is not null
                ? await _tableNames.GetTableNameAsync(tenantId, order.BranchId, tableId, ct)
                : null);

        return new OrderPrintSnapshotDto(
            order.Id, order.TenantId, order.BranchId, order.OrderNumber,
            storeName, branchName,
            order.OrderType, order.OrderStatus, order.PaymentStatus,
            order.PaymentIntent, tableName, order.SectionNameSnapshot,
            order.CustomerName, order.CustomerPhone, order.DeliveryAddress,
            order.DeliveryInstructions, order.Notes,
            order.Items.Select(i => new OrderItemDto(
                i.Id, i.MenuItemId, i.VariantId, i.ProductName, i.VariantName,
                i.Quantity, i.UnitPrice, i.LineTotal, i.Notes,
                i.Modifiers.Select(m => new OrderItemModifierDto(
                    m.ModifierId, m.ModifierName, m.PriceDelta)).ToArray(),
                i.PrepNotes,
                IsDeal: i.DealComponents.Count > 0,
                DealComponents: i.DealComponents
                    .OrderBy(c => c.DisplayOrder).ThenBy(c => c.Id)
                    .Select(c => new OrderItemDealComponentDto(c.ComponentName, c.Quantity))
                    .ToArray(),
                OriginalUnitPrice: i.OriginalUnitPrice,
                DiscountType: i.DiscountType,
                DiscountValue: i.DiscountValue,
                SavingsAmount: i.SavingsAmount)).ToArray(),
            order.Subtotal, order.DiscountAmount,
            order.TaxRatePercent, order.TaxAmount,
            order.ServiceChargeRatePercent, order.ServiceChargeAmount,
            order.DeliveryCharge, order.Total, order.Currency,
            order.AmountPaid, order.AmountRefunded,
            order.Total - (order.AmountPaid - order.AmountRefunded),
            order.CreatedAtUtc);
    }
}
