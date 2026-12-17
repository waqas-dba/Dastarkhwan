using System.Globalization;
using System.Text;
using CoreKit.Orders.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// The platform-support reads and the CSV export (D-127, B-17/B-19), on the
/// same OrderService as every other plane: the platform reads take the
/// tenant id EXPLICITLY (the Subscription platform-surface precedent) and
/// re-check platform.support.read in-layer; the export stays on the tenant
/// plane under orders.view. Cross-tenant reads use IgnoreQueryFilters plus
/// an explicit TenantId predicate — the public plane's discipline — so the
/// ambient tenant filter can never silently widen or narrow them.
/// </summary>
public sealed partial class OrderService : IPlatformOrderReadService, IOrderExportService
{
    // ---------------------------------------------------------------------------
    // Platform-support reads (D-127, B-17) — read-only by construction: this
    // surface has no mutation operation and the endpoints map GET routes only.
    // ---------------------------------------------------------------------------

    private async Task<bool> GuardPlatformReadAsync(CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (ActorId is null) return false;
        return await _permissions.HasPlatformPermissionAsync(OrdersPermissionNames.PlatformSupportRead, ct);
    }

    public async Task<OrdersPage<OrderSummaryDto>> ListOrdersForTenantAsync(
        Guid tenantId, OrderListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await GuardPlatformReadAsync(ct))
            return new OrdersPage<OrderSummaryDto>(Array.Empty<OrderSummaryDto>(), 1, 0, 0);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var q = ApplyListFilters(
            _db.Orders.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == tenantId), query);
        var totalCount = await q.CountAsync(ct);
        var rows = await q
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OrderSummaryDto(x.Id, x.OrderNumber, x.BranchId, x.Channel, x.OrderType,
                x.OrderStatus, x.PaymentStatus, x.FulfillmentStatus, x.CustomerName,
                x.Total, x.Currency, x.AmountPaid, x.CreatedAtUtc, null,
                null, null, x.TableNameSnapshot))
            .ToListAsync(ct);
        return new OrdersPage<OrderSummaryDto>(await EnrichSummariesAsync(tenantId, rows, ct), page, pageSize, totalCount);
    }

    public async Task<OrdersResult<OrderDetailDto>> GetOrderForTenantAsync(
        Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        if (!await GuardPlatformReadAsync(ct))
            return Fail<OrderDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.History)
            .Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.Id == orderId && x.TenantId == tenantId, ct);
        return order is null
            ? Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404)
            : OrdersResult<OrderDetailDto>.Success(await ProjectDetailAsync(order, ct));
    }

    // ---------------------------------------------------------------------------
    // CSV export (D-127, B-19)
    // ---------------------------------------------------------------------------

    /// <summary>The export row cap (D-127): beyond this the export refuses
    /// with orders.export_limit_exceeded rather than emitting a truncated
    /// file. 10,000 order rows is far beyond a single shop's reporting
    /// window at this scale, and the cap bounds the response in memory
    /// exactly as the Catalog export's menu is bounded by its size.</summary>
    public const int ExportRowCap = 10_000;

    private const string CsvContentType = "text/csv; charset=utf-8";

    public async Task<OrdersResult<OrdersFileDto>> ExportOrdersCsvAsync(OrderListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null)
            return Fail<OrdersFileDto>(ForbiddenCode, ForbiddenMessage, 403);
        // The tenant plane's own filtered set (ambient tenant filter + the
        // shared predicates): the export can never see another tenant's row.
        var q = ApplyListFilters(_db.Orders.AsNoTracking().AsQueryable(), query);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        var totalCount = await q.CountAsync(ct);
        if (totalCount > ExportRowCap)
            return Fail<OrdersFileDto>("orders.export_limit_exceeded",
                $"The export matches {totalCount} orders, which exceeds the {ExportRowCap}-row export limit. Narrow the filters and export again.",
                StatusCodes.Status400BadRequest);
        var rows = await q
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Select(x => new
            {
                x.Id, x.TenantId, x.OrderNumber, x.CreatedAtUtc, x.BranchId, x.Channel, x.OrderType, x.OrderStatus,
                x.PaymentStatus, x.FulfillmentStatus, x.CustomerName, x.CustomerPhone,
                x.Subtotal, x.DiscountAmount, x.TaxAmount, x.ServiceChargeAmount, x.DeliveryCharge, x.Total, x.Currency,
                x.AmountPaid, x.AmountRefunded
            })
            .ToListAsync(ct);

        var columns = new[]
        {
            "OrderNumber", "CreatedAtUtc", "BranchId", "Channel", "OrderType", "Status",
            "PaymentStatus", "FulfillmentStatus", "CustomerName", "CustomerPhone",
            "Subtotal", "DiscountAmount", "TaxAmount", "ServiceChargeAmount", "DeliveryCharge", "Total", "Currency",
            "AmountPaid", "AmountRefunded"
        };
        // Delivery fulfilment names compose from Delivery jobs.
        var exportJobs = _delivery is null
            ? new Dictionary<Guid, CoreKit.Delivery.Contracts.DeliveryJobDto>()
            : await _delivery.GetJobsAsync(CurrentTenantId!.Value,
                rows.Where(r => r.OrderType == OrderType.Delivery).Select(r => r.Id).ToArray(), ct);
        string FulfillmentName(Guid id, OrderType type, FulfillmentStatus pickup) =>
            type == OrderType.Delivery
                ? (exportJobs.TryGetValue(id, out var job) ? job.Status.ToString() : "AwaitingDispatch")
                : pickup.ToString();
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", columns.Select(EscapeCsvCell)));
        foreach (var r in rows)
        {
            var cells = new string?[]
            {
                r.OrderNumber,
                r.CreatedAtUtc.ToString("o", CultureInfo.InvariantCulture),
                r.BranchId.ToString(),
                r.Channel.ToString(), r.OrderType.ToString(), r.OrderStatus.ToString(),
                r.PaymentStatus.ToString(), FulfillmentName(r.Id, r.OrderType, r.FulfillmentStatus),
                r.CustomerName, r.CustomerPhone,
                FormatCsvMoney(r.Subtotal), FormatCsvMoney(r.DiscountAmount),
                FormatCsvMoney(r.TaxAmount), FormatCsvMoney(r.ServiceChargeAmount),
                FormatCsvMoney(r.DeliveryCharge),
                FormatCsvMoney(r.Total), r.Currency,
                FormatCsvMoney(r.AmountPaid), FormatCsvMoney(r.AmountRefunded)
            };
            csv.AppendLine(string.Join(",", cells.Select(EscapeCsvCell)));
        }
        // UTF-8 BOM so Excel renders non-ASCII content correctly (the Catalog
        // export's exact construction).
        var text = csv.ToString();
        var bytes = new byte[3 + Encoding.UTF8.GetByteCount(text)];
        bytes[0] = 0xEF; bytes[1] = 0xBB; bytes[2] = 0xBF;
        Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 3);
        return OrdersResult<OrdersFileDto>.Success(new OrdersFileDto(bytes, CsvContentType, "orders-export.csv"));
    }

    private static string FormatCsvMoney(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Spreadsheet formula-injection defense, the Catalog export's
    /// algorithm verbatim (CAT-13/14): a cell whose first non-whitespace/
    /// control character is =, +, - or @ is prefixed with a single quote so
    /// spreadsheet applications render it as text, never as a formula; the
    /// (possibly prefixed) cell is then CSV-quoted when it contains a comma,
    /// a quote or a line break.</summary>
    private static string EscapeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var v = NeutralizeSpreadsheetFormula(value);
        if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
            v = "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    private static string NeutralizeSpreadsheetFormula(string value)
    {
        var probeStart = 0;
        while (probeStart < value.Length && (char.IsWhiteSpace(value[probeStart]) || char.IsControl(value[probeStart])))
            probeStart++;
        var probe = value[probeStart..];
        return probe.Length > 0 && probe[0] is '=' or '+' or '-' or '@'
            ? "'" + value
            : value;
    }
}
