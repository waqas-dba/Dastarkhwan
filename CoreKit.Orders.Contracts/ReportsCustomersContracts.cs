namespace CoreKit.Orders.Contracts;

/// <summary>
/// Reports &amp; customers prototype (2026-12-31) read contracts: the
/// customer book's server-side search/filter/sort/pagination with chip
/// counts, and paged detailed reports (best-selling food search/sort,
/// branch search, staff work). Query-only additions — no schema change.
/// Every count/amount is computed in the database over genuine orders
/// (cancelled, rejected and staff-reviewed-as-fake excluded, the
/// MVP-09 honest-counts rule); clients never sum a bounded page.
/// </summary>
public sealed record CustomerBookItemDto(
    Guid Id, string DisplayName, string NormalizedPhone,
    int OrderCount, DateTime LastOrderAtUtc, bool HasNotes,
    string? LastBranchName, decimal TotalSpent);

/// <summary>Chip/hero counts for the customer book, scoped exactly like
/// the list (authorized branches, optional one branch).</summary>
public sealed record CustomerBookSummaryDto(
    int Total, int Repeat, int New, int HasNotes, int Away);

/// <summary>Detail facts beside CustomerDetailDto: lifetime spend on
/// finished genuine orders and where the latest genuine order was.</summary>
public sealed record CustomerSpendDto(decimal TotalSpent, string? LastBranchName);

public interface IReportsCustomersService
{
    /// <summary>filter: all|repeat|new|notes|away; sort: recent|most|name.
    /// Unknown values fall back to all/recent (never an error page).</summary>
    Task<OrdersPage<CustomerBookItemDto>> ListCustomerBookAsync(
        string? search, string? filter, string? sort,
        int page, int pageSize, Guid? branchId, CancellationToken ct = default);

    Task<CustomerBookSummaryDto> GetCustomerBookSummaryAsync(
        Guid? branchId, CancellationToken ct = default);

    Task<OrdersResult<CustomerSpendDto>> GetCustomerSpendAsync(
        Guid customerId, CancellationToken ct = default);

    /// <summary>sort: sold|money. Search matches the snapshot food name.</summary>
    Task<OrdersResult<OrdersPage<TopProductDto>>> GetTopProductsPageAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId,
        string? search, string? sort, int page, int pageSize,
        CancellationToken ct = default);

    Task<OrdersResult<OrdersPage<BranchSalesDto>>> GetBranchComparisonPageAsync(
        DateTime fromUtc, DateTime toUtc, string? search,
        int page, int pageSize, CancellationToken ct = default);

    /// <summary>Staff work, paged. A caller without tenants.members.read
    /// (the cashier leg of the gate) sees only their own row.</summary>
    Task<OrdersResult<OrdersPage<StaffActivityDto>>> GetStaffActivityPageAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId,
        int page, int pageSize, CancellationToken ct = default);
}
