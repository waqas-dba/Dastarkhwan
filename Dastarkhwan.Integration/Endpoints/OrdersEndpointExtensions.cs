using System.Text.Json;
using CoreKit.Access.Endpoints;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Composes Orders use cases with the host's Access permissions; the module never depends on Access.</summary>
public static class OrdersEndpointExtensions
{
    public static IEndpointRouteBuilder MapOrders(this IEndpointRouteBuilder app, string prefix = "/orders")
    {
        var group = app.MapGroup(prefix).WithTags("Orders");

        // Tenant plane (design §10/§18): reads require orders.view, order writes
        // require orders.create / orders.update plus the tenant.write rate limit,
        // payment recording requires payments.confirm, and the service layer
        // re-checks every permission in-layer (fresh on writes) — the Catalog /
        // Store endpoint discipline verbatim. Tenant identity comes from the
        // trusted context inside the service, never from the request body.
        group.MapPost("/", async (CreateStaffOrderRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.CreateStaffOrderAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.create").RequireRateLimiting("tenant.write");
        group.MapGet("/", async (int? page, int? pageSize, OrderStatus? status, OrderChannel? channel,
                OrderType? orderType, Guid? branchId, DateTime? fromUtc, DateTime? toUtc, string? search,
                PaymentStatus? paymentStatus, bool? needsCheck, bool? oldestFirst,
                IOrderService service, CancellationToken ct) =>
            Results.Ok(await service.ListOrdersAsync(
                new OrderListQuery(Status: status, Channel: channel, OrderType: orderType, BranchId: branchId,
                    FromUtc: fromUtc, ToUtc: toUtc, Search: search, Page: page ?? 1, PageSize: pageSize ?? 20,
                    PaymentStatus: paymentStatus, NeedsCheck: needsCheck,
                    OldestFirst: oldestFirst == true), ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapGet("/summary", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetOrderSummaryAsync(fromUtc, toUtc, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        // Hourly income (Today dashboard): the summary's measures in 24
        // shop-local hour buckets for one day (date defaults to today in
        // the reporting timezone). Basic reporting beside /summary —
        // same permission gate, and deliberately NOT under /reports/*
        // nor behind RequireAdvancedReportsEntitlement, exactly like
        // the summary it reconciles with.
        group.MapGet("/hourly-income", async (DateOnly? date, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetHourlyIncomeAsync(date, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        // Today live summary (2027-01-02): the Today screen's money +
        // live-work aggregate. Same gate as hourly income; branchId
        // omitted = all assigned branches, an unassigned branchId
        // answers 403 in the service.
        group.MapGet("/today-live-summary", async (Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetTodayLiveSummaryAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        // Reporting (A-04, D-130): the five grouped reads beside the
        // summary — orders.view AND (billing.view OR
        // tenants.members.read), the Customers/Reports gate (02 §4.8):
        // waiter/kitchen hold orders.view alone and must not read sales
        // reports. Two chained filters = AND of orders.view with the
        // any-of leg; the service re-checks both in-layer. Literal
        // /reports/* routes, mapped with the other literals above
        // /{orderId:guid}.
        // reports.advanced (owner 2026-12-20): these five detailed
        // reports additionally require the plan's advanced-reports
        // entitlement, fail closed. The basic /summary above and the
        // orders /export.csv below are NEVER gated by it — summary is
        // basic reporting and export is the owner's own data.
        group.MapGet("/reports/daily", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetDailySalesAsync(fromUtc, toUtc, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/branches", async (DateTime fromUtc, DateTime toUtc,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchComparisonAsync(fromUtc, toUtc, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/payment-methods", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetPaymentMethodTotalsAsync(fromUtc, toUtc, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/top-products", async (DateTime fromUtc, DateTime toUtc, Guid? branchId, int? limit,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetTopProductsAsync(fromUtc, toUtc, branchId, limit ?? 10, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/staff-activity", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetStaffActivityAsync(fromUtc, toUtc, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        // Reports & customers prototype (2026-12-31): paged detailed
        // reports with server-side search/sort — same gate and same
        // reports.advanced entitlement as the unpaged reads above.
        group.MapGet("/reports/top-products-page", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                string? search, string? sort, int? page, int? pageSize,
                IReportsCustomersService service, CancellationToken ct) =>
            ToHttp(await service.GetTopProductsPageAsync(fromUtc, toUtc, branchId, search, sort, page ?? 1, pageSize ?? 5, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/branches-page", async (DateTime fromUtc, DateTime toUtc,
                string? search, int? page, int? pageSize,
                IReportsCustomersService service, CancellationToken ct) =>
            ToHttp(await service.GetBranchComparisonPageAsync(fromUtc, toUtc, search, page ?? 1, pageSize ?? 5, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        group.MapGet("/reports/staff-activity-page", async (DateTime fromUtc, DateTime toUtc, Guid? branchId,
                int? page, int? pageSize,
                IReportsCustomersService service, CancellationToken ct) =>
            ToHttp(await service.GetStaffActivityPageAsync(fromUtc, toUtc, branchId, page ?? 1, pageSize ?? 5, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read")
            .RequireAdvancedReportsEntitlement();
        // Orders CSV export (D-127, B-19; gate closed by MVP-06): the list
        // query's own filters, exported under the REPORTS gate —
        // orders.view AND (billing.view OR tenants.members.read) — because
        // the file bulk-carries customer names, phones and amounts;
        // waiter/kitchen (orders.view alone) are refused. The service
        // re-checks both legs in-layer and enforces the 366-day stated
        // range cap, the 10,000-row cap (orders.export_limit_exceeded)
        // and the Catalog formula-injection discipline. "export.csv" cannot
        // collide with /{orderId:guid} (not a Guid), and it is mapped with
        // the other literal routes above it for readability.
        group.MapGet("/export.csv", async (OrderStatus? status, OrderChannel? channel,
                OrderType? orderType, Guid? branchId, DateTime? fromUtc, DateTime? toUtc, string? search,
                PaymentStatus? paymentStatus,
                IOrderExportService service, CancellationToken ct) =>
            ToFile(await service.ExportOrdersCsvAsync(
                new OrderListQuery(Status: status, Channel: channel, OrderType: orderType, BranchId: branchId,
                    FromUtc: fromUtc, ToUtc: toUtc, Search: search, Page: 1, PageSize: 1,
                    PaymentStatus: paymentStatus), ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        // Staff order-notification inbox (D-119, F3): the Orders mirror of
        // the Subscription alert inbox routes — list and unread count are
        // orders.view reads; mark-read and mark-all-read are orders.view
        // operations riding the tenant.write rate limit, exactly like
        // POST /subscription/alerts/{id}/read. The literal /notifications
        // routes are mapped before /{orderId:guid} for readability (the
        // :guid constraint already prevents any collision).
        // PERF-04: one grouped counts query for dashboard badges.
        // Incremental polling feed (~5s): changes since an opaque cursor,
        // branch-scoped like the list. Literal route, orders.view.
        group.MapGet("/changes", async (string? cursor, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetOrderChangesAsync(cursor, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapGet("/counts", async (Guid? branchId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetOrderCountsAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapGet("/notifications", async (int? page, int? pageSize, Guid? branchId,
                IOrderService service, CancellationToken ct) =>
            Results.Ok(await service.ListOrderNotificationsAsync(page ?? 1, pageSize ?? 20, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapGet("/notifications/unread-count", async (Guid? branchId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetUnreadNotificationCountAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapPost("/notifications/read-all", async (Guid? branchId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.MarkAllOrderNotificationsReadAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view").RequireRateLimiting("tenant.write");
        group.MapPost("/notifications/{notificationId:guid}/read", async (Guid notificationId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.MarkOrderNotificationReadAsync(notificationId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view").RequireRateLimiting("tenant.write");
        // Dine-in table sessions (D-121, F5): staff-opened only (the PRD §6
        // waiter-activation control) — open and session-order adds are
        // orders.create writes; bill/close/cancel are orders.update writes;
        // reads are orders.view. The service re-checks every permission
        // in-layer (fresh on writes). The literal /table-sessions routes
        // are mapped before /{orderId:guid} for readability (the segment
        // cannot collide with the :guid constraint anyway).
        group.MapPost("/table-sessions", async (OpenTableSessionRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.OpenTableSessionAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.create").RequireRateLimiting("tenant.write");
        group.MapGet("/table-sessions", async (Guid branchId, TableSessionStatus? status, int? page, int? pageSize,
                ITableSessionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTableSessionsAsync(branchId, status, page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapGet("/table-sessions/{sessionId:guid}", async (Guid sessionId, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.GetTableSessionAsync(sessionId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        group.MapPost("/table-sessions/{sessionId:guid}/orders", async (Guid sessionId, CreateSessionOrderRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.AddSessionOrderAsync(sessionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.create").RequireRateLimiting("tenant.write");
        group.MapPost("/table-sessions/{sessionId:guid}/request-bill", async (Guid sessionId, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.RequestSessionBillAsync(sessionId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // Reopen (MVP-08): BillRequested → Open so guests can add another
        // round after asking for the bill; same orders.update write gate.
        group.MapPost("/table-sessions/{sessionId:guid}/reopen", async (Guid sessionId, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.ReopenTableSessionAsync(sessionId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // Waiter reassignment (D-126, B-13): assign / reassign / unassign
        // the session's waiter under orders.update (the service re-checks
        // fresh in-layer and validates tenant membership through the
        // membership port — the rider-assignment route's shape precedent).
        group.MapPost("/table-sessions/{sessionId:guid}/assign-waiter", async (Guid sessionId, AssignSessionWaiterRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.AssignSessionWaiterAsync(sessionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        group.MapPost("/table-sessions/{sessionId:guid}/close", async (Guid sessionId, CloseTableSessionRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.CloseTableSessionAsync(sessionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        group.MapPost("/table-sessions/{sessionId:guid}/cancel", async (Guid sessionId, CancelTableSessionRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.CancelTableSessionAsync(sessionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // Move bill (2027-01-02): live session to a free table in the
        // same branch; same orders.update write gate as request-bill.
        group.MapPost("/table-sessions/{sessionId:guid}/move", async (Guid sessionId, MoveTableSessionRequest request, ITableSessionService service, CancellationToken ct) =>
            ToHttp(await service.MoveTableSessionAsync(sessionId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // Customer management (A-01, D-131; PRD §7): the staff-side
        // customer book — reads under orders.view, staff edits under
        // orders.update plus the tenant.write rate limit, BOTH also
        // requiring billing.view OR tenants.members.read (the
        // Customers/Reports gate: waiter/kitchen denied, cashier via
        // billing.view, manager via members.read); the service
        // re-checks every permission in-layer (fresh on writes) and
        // keeps the surface tenant-scope only. The
        // literal /customers routes are mapped before /{orderId:guid}
        // for readability (the segment cannot collide with the :guid
        // constraint anyway). There is NO public-plane customer surface:
        // the record is staff-operational, never customer-facing.
        group.MapGet("/customers", async (string? search, int? page, int? pageSize, Guid? branchId,
                IOrderCustomerService service, CancellationToken ct) =>
            Results.Ok(await service.ListCustomersAsync(
                new CustomerListQuery(Search: search, Page: page ?? 1, PageSize: pageSize ?? 20, BranchId: branchId), ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        // Reports & customers prototype (2026-12-31): the customer
        // book with server-side filter/sort/pagination + chip counts.
        // Literal segments beside /customers/{id:guid} (no collision).
        group.MapGet("/customers/book", async (string? search, string? filter, string? sort,
                int? page, int? pageSize, Guid? branchId,
                IReportsCustomersService service, CancellationToken ct) =>
            Results.Ok(await service.ListCustomerBookAsync(
                search, filter, sort, page ?? 1, pageSize ?? 10, branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapGet("/customers/book-summary", async (Guid? branchId,
                IReportsCustomersService service, CancellationToken ct) =>
            Results.Ok(await service.GetCustomerBookSummaryAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapGet("/customers/{customerId:guid}/spend", async (Guid customerId,
                IReportsCustomersService service, CancellationToken ct) =>
            ToHttp(await service.GetCustomerSpendAsync(customerId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapGet("/customers/{customerId:guid}", async (Guid customerId, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.GetCustomerAsync(customerId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapGet("/customers/{customerId:guid}/orders", async (Guid customerId, int? page, int? pageSize,
                IOrderCustomerService service, CancellationToken ct) =>
            Results.Ok(await service.ListCustomerOrdersAsync(customerId, page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapPut("/customers/{customerId:guid}", async (Guid customerId, UpdateCustomerRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.UpdateCustomerAsync(customerId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapPost("/customers/{customerId:guid}/addresses", async (Guid customerId, SaveCustomerAddressRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.AddCustomerAddressAsync(customerId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapPut("/customers/{customerId:guid}/addresses/{addressId:guid}", async (Guid customerId, Guid addressId, SaveCustomerAddressRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.UpdateCustomerAddressAsync(customerId, addressId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapDelete("/customers/{customerId:guid}/addresses/{addressId:guid}", async (Guid customerId, Guid addressId, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.DeleteCustomerAddressAsync(customerId, addressId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        // MVP-09: merge / correct phone / delete / erase / export.
        // Writes are tenant-wide on the service (branch jobs read only).
        group.MapPost("/customers/{customerId:guid}/merge", async (Guid customerId, MergeCustomersRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.MergeCustomersAsync(customerId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapPost("/customers/{customerId:guid}/correct-phone", async (Guid customerId, CorrectCustomerPhoneRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.CorrectCustomerPhoneAsync(customerId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapDelete("/customers/{customerId:guid}", async (Guid customerId, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.DeleteCustomerAsync(customerId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapPost("/customers/{customerId:guid}/erase", async (Guid customerId, EraseCustomerRequest request, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.EraseCustomerAsync(customerId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read").RequireRateLimiting("tenant.write");
        group.MapGet("/customers/{customerId:guid}/export", async (Guid customerId, IOrderCustomerService service, CancellationToken ct) =>
            ToHttp(await service.ExportCustomerAsync(customerId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view")
            .RequireAccessPermissionAny("billing.view", "tenants.members.read");
        group.MapGet("/{orderId:guid}", async (Guid orderId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetOrderAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        // The itemized receipt (D-119, F2): a read model over the order's
        // frozen snapshots, under the same orders.view read permission.
        group.MapGet("/{orderId:guid}/receipt", async (Guid orderId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetReceiptAsync(orderId, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.view");
        // WhatsApp composition (D-1xx, completion A3): the staff-plane
        // wa.me link — same orders.view authorization and tenant isolation
        // as the order read above (the service re-checks in-layer through
        // GetOrderAsync). The message is composed server-side from the
        // order detail and addressed to the CUSTOMER's phone on the order;
        // staff open the link and press send themselves (D-044 manual
        // share — nothing is sent automatically). An order with no usable
        // customer phone answers one canonical error and no link.
        group.MapGet("/{orderId:guid}/whatsapp-link", async (Guid orderId, IOrderService service, CancellationToken ct) =>
        {
            var detail = await service.GetOrderAsync(orderId, ct);
            if (!detail.IsSuccess) return ToHttp(detail);
            var url = WhatsAppLinkComposer.BuildLink(detail.Value!.CustomerPhone,
                WhatsAppLinkComposer.ComposeOrderMessage(detail.Value));
            return url is null
                ? CanonicalProblem.Create("orders", "orders.whatsapp_unavailable",
                    "This order has no customer phone number to message.", StatusCodes.Status400BadRequest)
                : Results.Ok(new { url });
        }).RequireAuthorization().RequireAccessPermission("orders.view");
        // Status transitions (design §8/§10): the permission depends on the
        // target — confirm / reject / cancel / complete are orders.update,
        // start-preparing / mark-ready are kitchen.update. One endpoint filter
        // can name only one permission, so the two families are two routes
        // onto the SAME service operation; the service enforces the transition
        // table and the per-target permission again in-layer.
        // D-175 R-08 disposition: the Orders transition route is
        // NEVER kitchen-gated — Preparing/Ready from Orders is how
        // a shop without the kitchen board still cooks, and how
        // in-flight orders complete after board loss. Same for
        // /changes, /counts, /notifications, /export.csv, /summary,
        // /table-sessions, /{id}/fulfillment and the Delivery
        // module's transitions: core operations data/work, not the
        // board screen. Do not "fix" these into the gate.
        group.MapPost("/{orderId:guid}/transition", async (Guid orderId, OrderTransitionRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.TransitionAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // D-175: kitchen transitions to Preparing/Ready are the
        // board's write leg and require kitchen.display on top of
        // kitchen.update (permission filter first, entitlement
        // second — a caller with no kitchen job learns nothing
        // about the plan). Non-kitchen targets through this route
        // (cancel/complete by an orders.update holder) are NOT
        // board work and stay ungated, exactly as on the Orders
        // route; the service still enforces per-target permission
        // and branch scope in-layer.
        group.MapPost("/kitchen/{orderId:guid}/transition", async (Guid orderId, OrderTransitionRequest request,
                IOrderService service, ICurrentTenant tenant,
                ISubscriptionEntitlementReader entitlements, CancellationToken ct) =>
            request.TargetStatus is OrderStatus.Preparing or OrderStatus.Ready
                && !await KitchenBoardEntitlementGate.IsEntitledAsync(tenant, entitlements, ct)
                ? KitchenBoardNotEntitled()
                : ToHttp(await service.TransitionAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("kitchen.update").RequireRateLimiting("tenant.write");
        // Pickup fulfillment advance: HandedOver for Takeaway/WalkIn/DineIn,
        // legal only from Ready. Delivery fulfilment advances through the
        // Delivery module (/delivery/orders/{id}/transition).
        // MVP-04: record a suspicious-order check (genuine / cancelled as
        // duplicate / customer contacted). Never changes order status;
        // the normal transition routes above remain the only way an
        // order is accepted or cancelled.
        group.MapPost("/{orderId:guid}/amend", async (Guid orderId, AmendOrderRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.AmendOrderAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        group.MapPost("/{orderId:guid}/suspicious-review", async (Guid orderId, ReviewSuspiciousOrderRequest request, ISuspiciousOrderReviewService service, CancellationToken ct) =>
            ToHttp(await service.ReviewSuspiciousOrderAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        group.MapPost("/{orderId:guid}/fulfillment", async (Guid orderId, AdvanceFulfillmentRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.AdvanceFulfillmentAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("orders.update").RequireRateLimiting("tenant.write");
        // Payment recording (design §9/§10): append-only cash / manual
        // bank-transfer collection; the order stays Unpaid until an authorized
        // staff member records it — Paid is never client input.
        group.MapPost("/{orderId:guid}/payments", async (Guid orderId, RecordOrderPaymentRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.RecordPaymentAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("payments.confirm").RequireRateLimiting("tenant.write");
        // Refund recording (D-115, N-04): handing collected money back is a
        // money movement, so it sits under the same payments.confirm
        // permission as collection, on its own route onto the refund
        // operation; the service re-checks the permission in-layer.
        group.MapPost("/{orderId:guid}/payments/refund", async (Guid orderId, RefundOrderPaymentRequest request, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.RefundPaymentAsync(orderId, request, ct)))
            .RequireAuthorization().RequireAccessPermission("payments.confirm").RequireRateLimiting("tenant.write");
        // Kitchen queue (design §10): confirmed / preparing orders with item
        // snapshots only — the service projection carries no payment data and
        // no customer PII beyond what handover needs.
        group.MapGet("/kitchen/queue", async (Guid branchId, IOrderService service, CancellationToken ct) =>
            ToHttp(await service.GetKitchenQueueAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("kitchen.view")
            .RequireKitchenBoardEntitlement();
        return app;
    }

    /// <summary>Must be mapped inside the host-restricted PlatformBearer group.
    /// The tenant customer-data erasure (B-21(a), D-128): platform-triggered,
    /// irreversible-with-confirmation at the API level, audited in Orders.
    /// The service re-checks the platform permission in-layer (fail closed).</summary>
    public static IEndpointRouteBuilder MapPlatformOrdersDataErasure(this IEndpointRouteBuilder app, string prefix = "/orders")
    {
        var group = app.MapGroup(prefix).WithTags("Platform.Orders");
        group.MapPost("/data-erasure", async (EraseTenantCustomerDataRequest request, IOrderDataErasureService service, CancellationToken ct) =>
            ToHttp(await service.EraseTenantCustomerDataAsync(request, ct)))
            .RequirePlatformScopePermission("platform.orders.data_erasure");
        group.MapGet("/data-erasure/log", async (Guid? tenantId, IOrderDataErasureService service, CancellationToken ct) =>
            ToHttp(await service.ListDataErasureLogAsync(tenantId, ct)))
            .RequirePlatformScopePermission("platform.orders.data_erasure");
        return app;
    }

    /// <summary>
    /// The public ordering surface (design §10/§12): a SEPARATE mapping under
    /// <c>/s</c>, riding the same storefront discipline as ST-09 — anonymous
    /// opted into PER ENDPOINT, the shared "store.public" rate-limit policy
    /// (300/min per store+IP since FQA-018; no new policy), and no-store
    /// on every response. The handlers
    /// are handed only IOrderPublicService — never IOrderService (its guards
    /// need an authenticated tenant context). Store/branch resolution, channel
    /// eligibility and pricing all happen inside the service via
    /// IStorePublicLookup / the Store availability contract / the Catalog
    /// order validator, and
    /// every non-servable state (hidden store, unknown branch, ineligible
    /// channel) surfaces as the service's one identical orders.not_found
    /// failure — no existence oracle. The status/receipt/cancel lookups
    /// additionally require the customer's phone AND the per-order access
    /// token issued at placement (S-01, L4-01), enforced inside the
    /// service; both travel in POST bodies, never URLs, and are never
    /// logged. Credential attempts ride their own tighter rate-limit
    /// partition (StoreEndpointExtensions.AddStorePublicRateLimiting).
    /// </summary>
    public static IEndpointRouteBuilder MapOrdersPublic(this IEndpointRouteBuilder app)
    {
        app.MapPost("/s/{slug}/branches/{code}/orders", async (string slug, string code, HttpContext http,
            IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            // Request-size discipline mirroring the public QR validation
            // route (design §12): the body is read BY HAND, bounded — the
            // QR route's 4 KB cap fits a ~60-byte token; an order body
            // legitimately carries order lines, so the cap here is 512 KB (B9, see MaxPublicOrderRequestBytes),
            // still a few orders of magnitude below anything abusive. A body
            // that cannot be read, parsed or shaped as a PublicOrderRequest
            // is one generic orders.invalid_request failure; framework model
            // binding never gets to answer with its own 400 shape.
            if (http.Request.ContentLength is > MaxPublicOrderRequestBytes) return InvalidPublicOrder();
            PublicOrderRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicOrderRequestBytes) return InvalidPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return InvalidPublicOrder();
            }
            if (request is null) return InvalidPublicOrder();
            return ToHttp(await service.PlacePublicOrderAsync(slug, code, request, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // D-125 (B-10): the default-branch route — POST /s/{slug}/orders
        // places at the store's MAIN branch, delegating to the identical
        // placement funnel (the service resolves the main branch through
        // Store's public lookup). Single-branch businesses (the MVP norm)
        // no longer force the customer client to resolve the main branch
        // code first. Same discipline as the canonical route above: the
        // body is read BY HAND under the same 16 KB cap with the same
        // generic malformed-body failure, and a store with no Active main
        // branch answers the service's one identical orders.not_found.
        app.MapPost("/s/{slug}/orders", async (string slug, HttpContext http,
            IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicOrderRequestBytes) return InvalidPublicOrder();
            PublicOrderRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicOrderRequestBytes) return InvalidPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return InvalidPublicOrder();
            }
            if (request is null) return InvalidPublicOrder();
            return ToHttp(await service.PlacePublicOrderAtMainBranchAsync(slug, request, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // D-115 (N-20) + S-01: the status lookup is a POST with the phone
        // and the per-order access token in the
        // BODY — the previous GET took it as a query parameter, and URLs
        // (with query strings) are written into proxy, server and browser
        // logs, leaking customer phone numbers. The old GET route is gone
        // (pre-production, no external consumers). Oracle-free behaviour is
        // unchanged: the service answers the one identical orders.not_found
        // for unknown store, unknown number, phone mismatch and token
        // mismatch alike — number+phone alone finds nothing (S-01).
        app.MapPost("/s/{slug}/orders/{orderNumber}/status", async (string slug, string orderNumber,
            HttpContext http, IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            // Body read BY HAND like the placement route (review follow-up,
            // D-115): framework model binding would answer a missing or
            // malformed body with its own 400 shape, which is distinguishable
            // from the service's one identical orders.not_found — a (trivial)
            // oracle-shape leak and an inconsistency with the placement
            // route's discipline. A body that cannot be read, parsed or
            // shaped as a PublicOrderStatusRequest IS an unknown order here.
            if (http.Request.ContentLength is > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
            PublicOrderStatusRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderStatusRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundPublicOrder();
            }
            if (request is null) return NotFoundPublicOrder();
            return ToHttp(await service.GetPublicOrderStatusAsync(slug, orderNumber,
                request.Phone ?? string.Empty, request.AccessToken, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // A-11 (D-129): the customer self-cancel — a clone of the
        // status-lookup handler above, discipline for discipline:
        // anonymous, the store.public rate limit, no-store, the body
        // read BY HAND under the same 4 KB cap into
        // PublicOrderCancelRequest, and a malformed/oversized/null body
        // IS an unknown order (the one identical orders.not_found).
        // The service owns every other answer (invalid_transition for a
        // found-but-no-longer-pending order, refund_required for a paid
        // one) — neither is an existence signal beyond what the status
        // lookup already shows the number+phone+token credential holder.
        app.MapPost("/s/{slug}/orders/{orderNumber}/cancel", async (string slug, string orderNumber,
            HttpContext http, IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
            PublicOrderCancelRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderCancelRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundPublicOrder();
            }
            if (request is null) return NotFoundPublicOrder();
            return ToHttp(await service.CancelPublicOrderAsync(slug, orderNumber,
                request with { Phone = request.Phone ?? string.Empty }, ct));
            // S-01: the access token rides the cancel body DTO itself.
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // D-119 (F2) + S-01: the public receipt — a clone of the status-lookup
        // handler above, same discipline: POST with phone + access token in the body,
        // read BY HAND under the same 4 KB cap, and a malformed/oversized
        // body IS an unknown order (the one identical orders.not_found).
        // The Orders projection carries no store display name (no
        // cross-module contract exposes one), so the handler composes the
        // final DTO with the name from Store's public profile — the ST-09
        // composition-above-the-module pattern; a store that no longer
        // resolves publicly collapses to the same not-found.
        app.MapPost("/s/{slug}/orders/{orderNumber}/receipt", async (string slug, string orderNumber,
            HttpContext http, IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
            PublicOrderReceiptRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderReceiptRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundPublicOrder();
            }
            if (request is null) return NotFoundPublicOrder();
            // B9: no public-profile gate here — the service resolves the
            // receipt identity so a placed order's receipt survives the
            // store going unpublic (number+phone+token proof, S-01).
            // Browsing stays gated.
            return ToHttp(await service.GetPublicReceiptAsync(slug, orderNumber,
                request.Phone ?? string.Empty, request.AccessToken, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // WhatsApp composition (D-1xx, completion A3): the customer-plane
        // wa.me link — a clone of the receipt handler above, discipline for
        // discipline: anonymous, the store.public rate limit, no-store, the
        // body read BY HAND under the same 4 KB cap into
        // PublicOrderStatusRequest, and a malformed/oversized/null body IS
        // an unknown order. The credential gate is the receipt's own
        // (GetPublicReceiptAsync — order number + matching phone + access
        // token (S-01), every
        // failure the one identical orders.not_found, no oracle). The
        // composed message is addressed to the STORE's WhatsApp number:
        // the order branch's resolved number on the public profile (branch
        // override → store fallback, the D-048 contact model), falling back
        // to the store-level number when the branch cannot be matched; a
        // store with NO usable WhatsApp number answers the SAME generic
        // orders.not_found, so the surface never distinguishes "order not
        // found" from "store unreachable on WhatsApp". The customer opens
        // the link and presses send themselves (D-044 manual share).
        app.MapPost("/s/{slug}/orders/{orderNumber}/whatsapp-link", async (string slug, string orderNumber,
            HttpContext http, IOrderPublicService service, IStorePublicLookup lookup,
            ISubscriptionEntitlementReader entitlements, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
            PublicOrderStatusRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicStatusRequestBytes) return NotFoundPublicOrder();
                }
                request = JsonSerializer.Deserialize<PublicOrderStatusRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundPublicOrder();
            }
            if (request is null) return NotFoundPublicOrder();
            var receipt = await service.GetPublicReceiptAsync(slug, orderNumber,
                request.Phone ?? string.Empty, request.AccessToken, ct);
            if (!receipt.IsSuccess) return ToHttp(receipt);
            // B9: branch matched by its public CODE (stable identity), never
            // by display name; name is only a fallback for a receipt minted
            // before BranchCode existed. Receipt identity (not the public
            // profile) so the link also survives unpublishing, after proof.
            var identity = await lookup.GetStoreForReceiptAsync(slug, ct);
            if (identity is null) return NotFoundPublicOrder();
            var branch = receipt.Value!.BranchCode is { } code
                ? identity.Branches.FirstOrDefault(b => string.Equals(b.Code, code, StringComparison.Ordinal))
                : identity.Branches.FirstOrDefault(b => string.Equals(b.Name, receipt.Value.BranchName, StringComparison.Ordinal));
            // Q-02 (L1-15, D-171): the handoff IS WhatsApp ordering —
            // gated on the ordering.whatsapp entitlement AND the order
            // branch's configured toggle, exactly the legs the public
            // branch projection composes into whatsAppHandoffEnabled
            // (minus open: a placed order's handoff survives closing).
            // Contact discovery (profile phone/WhatsApp) stays public;
            // only the order-carrying handoff is plan-gated. Every
            // refusal is the same generic orders.not_found, so the
            // surface never distinguishes plan/config from no number.
            // An unmatched branch cannot prove its configured leg and
            // fails closed the same way.
            if (branch is null || !branch.WhatsAppOrderingEnabled
                || !await entitlements.HasFeatureAsync(
                    identity.TenantId, KnownEntitlementKeys.OrderingWhatsApp, ct))
                return NotFoundPublicOrder();
            var storeWhatsApp = branch.WhatsAppNumber ?? identity.WhatsAppNumber;
            var url = WhatsAppLinkComposer.BuildLink(storeWhatsApp,
                WhatsAppLinkComposer.ComposeOrderMessage(receipt.Value!, identity.Name));
            return url is null ? NotFoundPublicOrder() : Results.Ok(new { url });
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // D-121 (F5): the customer dine-in add — POST /qr/table/orders. The
        // QR token travels in the BODY (like /qr/table/validate), the body
        // is read BY HAND under the placement route's 512 KB cap (order
        // lines), and a malformed/oversized body IS the one identical
        // orders.not_found — on this plane a bad token, an unknown table
        // and a table with no open session are indistinguishable BY DESIGN
        // (the service collapses every failure the same way). The /qr
        // prefix automatically lands the route in the /qr/table 120/min/IP
        // partition of the shared store.public policy
        // (StoreEndpointExtensions.AddStorePublicRateLimiting). Anonymous,
        // no-store, and the handler is handed only IOrderPublicService.
        app.MapPost("/qr/table/orders", async (HttpContext http, IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicOrderRequestBytes) return NotFoundDineIn();
            PublicDineInOrderRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicOrderRequestBytes) return NotFoundDineIn();
                }
                request = JsonSerializer.Deserialize<PublicDineInOrderRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundDineIn();
            }
            if (request is null) return NotFoundDineIn();
            return ToHttp(await service.PlacePublicDineInOrderAsync(request, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        // D-126 (B-12): the customer running bill — POST /qr/table/bill.
        // Same plane, same discipline as the dine-in add above: the token
        // travels in the BODY, read BY HAND under the 4 KB status-lookup
        // cap (a token envelope is tens of bytes), a malformed/oversized
        // body IS the one identical orders.not_found, and the /qr prefix
        // lands it in the /qr/table 120/min/IP partition. Read-only: the
        // service never changes session state from this plane beyond lazy
        // expiry of a dead session.
        app.MapPost("/qr/table/bill", async (HttpContext http, IOrderPublicService service, CancellationToken ct) =>
        {
            NoStore(http);
            if (http.Request.ContentLength is > MaxPublicStatusRequestBytes) return NotFoundDineIn();
            PublicTableBillRequest? request;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int read;
                while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPublicStatusRequestBytes) return NotFoundDineIn();
                }
                request = JsonSerializer.Deserialize<PublicTableBillRequest>(buffer.ToArray(), PublicJsonOptions);
            }
            catch (JsonException)
            {
                return NotFoundDineIn();
            }
            if (request is null) return NotFoundDineIn();
            return ToHttp(await service.GetPublicTableSessionBillAsync(request, ct));
        }).AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        return app;
    }

    /// <summary>The bounded public-placement body cap (B9): sized to the
    /// legitimate maximum, not a typical order. Validators allow 100 lines
    /// (MaxOrderLines) each with a 500-char note, plus 3x1000-char header
    /// fields: notes alone are 50k chars (~150 KB UTF-8, ~300 KB if
    /// JSON-escaped), before codes/ids/modifiers per line — the old 16 KB
    /// cap refused legitimate large orders. 512 KB covers the escaped
    /// worst case with headroom, stays half the 1 MB global Kestrel ceiling,
    /// and abuse remains bounded by this cap + store.public rate limiting.
    /// Staff/catalog writes keep the global 1 MB ceiling (CSV import has
    /// its own raised per-endpoint cap).</summary>
    private const long MaxPublicOrderRequestBytes = 512L * 1024;

    private static readonly JsonSerializerOptions PublicJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Pins Cache-Control: no-store on every public ordering response,
    /// success and failure alike — the ST-09 storefront posture (a cached
    /// placement or status answer is a correctness bug).</summary>
    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    /// <summary>The one generic malformed-placement failure: identical status,
    /// code and message for every unreadable / oversized / wrong-shaped body.</summary>
    private static IResult InvalidPublicOrder() => CanonicalProblem.Create(
        "orders", "orders.invalid_request", "The order request is not valid.", StatusCodes.Status400BadRequest);

    /// <summary>The bounded public-status body cap: a phone number plus a
    /// 43-char access token (S-01) in a JSON envelope is ~100 bytes; 4 KB
    /// (the QR route's cap) is generous.</summary>
    private const long MaxPublicStatusRequestBytes = 4L * 1024;

    /// <summary>The one identical status-lookup failure — byte-for-byte the
    /// service's own orders.not_found problem (same code, message and 404),
    /// so a malformed body is indistinguishable from an unknown order.</summary>
    private static IResult NotFoundPublicOrder() => CanonicalProblem.Create(
        "orders", "orders.not_found", "The order was not found.", StatusCodes.Status404NotFound);

    /// <summary>The one identical dine-in failure — byte-for-byte the
    /// service's own collapsed orders.not_found problem on the QR plane
    /// (same code, message and 404), so a malformed body is
    /// indistinguishable from a bad token or a table with no open
    /// session. (The status-lookup shape above deliberately differs: it
    /// mirrors the status service's own message.)</summary>
    private static IResult NotFoundDineIn() => CanonicalProblem.Create(
        "orders", "orders.not_found", "The store or branch could not be found.", StatusCodes.Status404NotFound);

    private static IResult ToHttp<T>(OrdersResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "orders", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus);

    /// <summary>The Catalog export endpoint's ToFile shape (CAT-13/14):
    /// bytes + content type + download name on success, the canonical
    /// problem envelope on failure.</summary>
    private static IResult ToFile(OrdersResult<OrdersFileDto> result)
        => result.IsSuccess
            ? Results.File(result.Value!.Content, result.Value.ContentType, result.Value.FileName)
            : CanonicalProblem.Create(
                "orders", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus);

    /// <summary>reports.advanced entitlement filter (owner
    /// 2026-12-20) for the five detailed report routes. Fail closed
    /// on every non-granting shape: no resolved tenant, reader
    /// absent/throwing, key unconfigured or Boolean false — the same
    /// rule every entitlement consumer uses. Orders deliberately
    /// takes no Subscription.Contracts reference (entitlement arrives
    /// composed in Store verdicts), so this leg lives at the
    /// composition layer like the WhatsApp-handoff gate (Q-02); the
    /// service still re-checks both permission legs in-layer, and
    /// these endpoints are the reports' only production callers.</summary>
    /// <summary>D-175 kitchen.display filter for the kitchen
    /// queue. Added AFTER the kitchen.view permission filter so
    /// the permission leg answers first. Plain 403 naming the
    /// plan — never a fake-empty queue (orders exist; the board
    /// is what the plan does not include). The FE stops polling
    /// on this answer and explains in context.</summary>
    private static RouteHandlerBuilder RequireKitchenBoardEntitlement(
        this RouteHandlerBuilder builder)
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var services = context.HttpContext.RequestServices;
            var entitled = await KitchenBoardEntitlementGate.IsEntitledAsync(
                services.GetService<ICurrentTenant>(),
                services.GetService<ISubscriptionEntitlementReader>(),
                context.HttpContext.RequestAborted);
            return entitled
                ? await next(context)
                : KitchenBoardNotEntitled();
        });

    private static IResult KitchenBoardNotEntitled()
        => CanonicalProblem.Create("orders", "orders.kitchen_board_not_entitled",
            "The kitchen board screen is not included in your plan, or your plan is not active right now. "
            + "Orders keep working in Orders — check Plan & bills, or contact support.",
            StatusCodes.Status403Forbidden);

    private static RouteHandlerBuilder RequireAdvancedReportsEntitlement(
        this RouteHandlerBuilder builder)
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var services = context.HttpContext.RequestServices;
            var entitled = await AdvancedReportsEntitlementGate.IsEntitledAsync(
                services.GetService<ICurrentTenant>(),
                services.GetService<ISubscriptionEntitlementReader>(),
                context.HttpContext.RequestAborted);
            return entitled
                ? await next(context)
                : CanonicalProblem.Create("orders", "orders.reports_not_entitled",
                    "Advanced reports are not included in your plan. Your basic summary and order export keep working; choose a plan under Plan & bills for detailed reports.",
                    StatusCodes.Status403Forbidden);
        });
}
