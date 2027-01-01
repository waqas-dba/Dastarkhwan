using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Dastarkhwan.Web.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// D-115 (N-05): the FIRST executed-HTTP coverage of the Orders surface.
/// Until this class existed, Dastarkhwan.WebHttp.Tests carried zero Orders
/// references: routing, the orders.* permission filters, the anonymous
/// public placement/status routes, the 512 KB public body cap (B9) and the new
/// refund route had never run over HTTP in any suite. The host now carries
/// OrdersDbContext on SQLite like every other module context (WebHttpHost),
/// so these tests exercise the real pipeline end to end.
///
/// Scope note: a full public-placement SUCCESS needs a sellable branch
/// (branch + channels + hours + a published catalog menu + ordering
/// entitlements from an active subscription), which this fixture does not
/// seed for any module; placement success is proven at the service layer by
/// CoreKit.Orders.Tests. What is proven here is everything the HTTP layer
/// itself owns: auth, permission filtering, oracle-free public failures,
/// the body cap, and the N-20 POST status lookup.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class OrdersHttpTests
{
    private readonly WebHttpFixture _fx;

    public OrdersHttpTests(WebHttpFixture fx) => _fx = fx;

    private HttpClient Client => _fx.Client;

    private static object StaffOrderBody(Guid branchId, string idempotencyKey) => new
    {
        branchId,
        channel = 1, // Staff (the host carries no string-enum converter)
        orderType = 0, // Takeaway
        lines = new[]
        {
            new { menuItemId = Guid.NewGuid(), variantId = (Guid?)null, modifierIds = Array.Empty<Guid>(), quantity = 1, notes = (string?)null }
        },
        customerName = "Http Customer",
        customerPhone = "03001234567",
        idempotencyKey,
    };

    // -- Staff plane --------------------------------------------------------

    [Fact]
    public async Task Anonymous_staff_placement_is_401()
    {
        var (status, _) = await _fx.SendAsync(HttpMethod.Post, "/orders/", null,
            StaffOrderBody(Guid.NewGuid(), "http-anon-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Staff_placement_without_a_tenant_scope_is_refused_by_the_access_filter()
    {
        // A registered, verified user who belongs to NO tenant has no scope
        // to evaluate orders.create against. The RequireAccess filter's
        // documented contract (CoreKit.Access RequireAccess.cs) is: 400
        // without a scope, 401 when not signed in, 403 without the
        // permission — so a scopeless caller is refused with 400 before the
        // service is ever reached (not 401: they ARE authenticated; the
        // in-tenant 403 case is pinned at the service layer by
        // CoreKit.Orders.Tests' permission-checker facts).
        var token = await RegisterVerifyLoginNoTenantAsync("staff");

        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/orders/", token,
            StaffOrderBody(Guid.NewGuid(), "http-noperm-1"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("orders.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staff_placement_with_permission_reaches_the_service_and_unknown_branch_is_404()
    {
        // The tenant-A owner holds orders.create (Owner template): the
        // request passes auth + permission and reaches the service, which
        // answers its own orders.not_found for a branch that does not exist.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/orders/", _fx.TenantAToken,
            StaffOrderBody(Guid.NewGuid(), "http-owner-1"));

        Assert.Equal(HttpStatusCode.NotFound, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_orders_list_and_summary_answer_for_the_owner()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/orders/", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/orders/summary?fromUtc=2026-01-01T00:00:00Z&toUtc=2027-01-01T00:00:00Z", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            // D-115 (N-04c): held cash on cancelled/rejected orders is a
            // first-class summary figure over HTTP too.
            Assert.Equal(0m, doc.RootElement.GetProperty("heldOnCancelledAmount").GetDecimal());
            Assert.Equal(0m, doc.RootElement.GetProperty("refundedAmount").GetDecimal());
        }
    }

    [Fact]
    public async Task The_hourly_income_route_answers_24_buckets_for_the_owner()
    {
        // Today dashboard hourly income: basic reporting beside
        // /orders/summary (no reports.advanced entitlement in this
        // fixture), date defaulting to today in the shop timezone.
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/orders/hourly-income", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("Asia/Karachi", root.GetProperty("timeZoneId").GetString());
            Assert.Equal("PKR", root.GetProperty("currency").GetString());
            var hours = root.GetProperty("hours");
            Assert.Equal(24, hours.GetArrayLength());
            Assert.Equal(0, hours[0].GetProperty("hour").GetInt32());
            Assert.Equal(23, hours[23].GetProperty("hour").GetInt32());
        }

        // An explicit shop-local date + branch filter bind too.
        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/orders/hourly-income?date=2026-12-07&branchId={Guid.NewGuid()}", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);

        // Anonymous: refused by authorization before anything else.
        (status, _) = await _fx.SendAsync(HttpMethod.Get, "/orders/hourly-income", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task The_refund_route_is_mapped_and_guarded()
    {
        var orderId = Guid.NewGuid();
        var refundBody = new { amount = 100m, method = 0, idempotencyKey = "http-refund-1", reference = (string?)null };

        // Anonymous: refused by authorization before anything else.
        var (status, _) = await _fx.SendAsync(HttpMethod.Post, $"/orders/{orderId}/payments/refund", null, refundBody);
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // The owner (payments.confirm via the Owner template) reaches the
        // service: an unknown order is orders.not_found, proving the route,
        // the permission filter and the service are all wired.
        (status, var body) = await _fx.SendAsync(HttpMethod.Post, $"/orders/{orderId}/payments/refund",
            _fx.TenantAToken, refundBody);
        Assert.Equal(HttpStatusCode.NotFound, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Discount_placement_without_any_tenant_permission_is_refused()
    {
        // D-118 (F1): a discount-carrying placement from an authenticated
        // user with NO tenant permissions is refused at the HTTP layer —
        // the orders.create filter fires before the service's own
        // orders.discount check ever runs. Shape corrected by the D-115
        // program: the caller has no tenant scope, and the RequireAccess
        // filter's documented contract answers 400 without a scope (403 is
        // the in-scope-without-permission shape).
        var token = await RegisterVerifyLoginNoTenantAsync("discount");

        var (status, _) = await _fx.SendAsync(HttpMethod.Post, "/orders/", token,
            DiscountOrderBody(Guid.NewGuid(), "http-disc-noperm-1"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Discount_placement_by_the_owner_reaches_the_service()
    {
        // The tenant-A owner holds orders.discount through the Owner
        // template (D-118): the discount fields bind, the service's fresh
        // discount guard passes, and placement reaches branch resolution —
        // an unknown branch is the service's own orders.not_found.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/orders/", _fx.TenantAToken,
            DiscountOrderBody(Guid.NewGuid(), "http-disc-owner-1"));

        Assert.Equal(HttpStatusCode.NotFound, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_staff_receipt_route_is_mapped_and_guarded()
    {
        // D-119 (F2): GET /orders/{id}/receipt under orders.view.
        var orderId = Guid.NewGuid();

        // Anonymous: refused by authorization before anything else.
        var (status, _) = await _fx.SendAsync(HttpMethod.Get, $"/orders/{orderId}/receipt", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // The owner (orders.view via the Owner template) reaches the
        // service: an unknown order is orders.not_found, proving the route,
        // the permission filter and the service are all wired.
        (status, var body) = await _fx.SendAsync(HttpMethod.Get, $"/orders/{orderId}/receipt", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_notification_routes_are_mapped_and_guarded()
    {
        // D-119 (F3): the staff inbox routes under orders.view.
        var (status, _) = await _fx.SendAsync(HttpMethod.Get, "/orders/notifications", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Get, "/orders/notifications/unread-count", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Post, $"/orders/notifications/{Guid.NewGuid()}/read", null, new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/orders/notifications/read-all", null, new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // The owner reaches the inbox: an empty page and a zero unread
        // count (this fixture places no orders).
        (status, var body) = await _fx.SendAsync(HttpMethod.Get, "/orders/notifications", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/orders/notifications/unread-count", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, JsonDocument.Parse(body).RootElement.GetInt32());

        // Mark-read of an unknown notification is the service's not-found.
        (status, body) = await _fx.SendAsync(HttpMethod.Post, $"/orders/notifications/{Guid.NewGuid()}/read",
            _fx.TenantAToken, new { });
        Assert.Equal(HttpStatusCode.NotFound, status);
        using var readDoc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", readDoc.RootElement.GetProperty("errorCode").GetString());

        // Mark-all-read (lane-2 F-01): the owner marks the (empty)
        // inbox read — bare int 0, idempotent on repeat, and a random
        // branch filter intersects to nothing rather than refusing.
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/orders/notifications/read-all",
            _fx.TenantAToken, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, JsonDocument.Parse(body).RootElement.GetInt32());
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/orders/notifications/read-all",
            _fx.TenantAToken, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, JsonDocument.Parse(body).RootElement.GetInt32());
        (status, body) = await _fx.SendAsync(HttpMethod.Post,
            $"/orders/notifications/read-all?branchId={Guid.NewGuid()}", _fx.TenantAToken, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, JsonDocument.Parse(body).RootElement.GetInt32());
    }

    [Fact]
    public async Task The_table_session_routes_are_mapped_and_guarded()
    {
        // D-121 (F5): the session routes under /orders/table-sessions —
        // open/add are orders.create, bill/close/cancel orders.update,
        // reads orders.view.
        var sessionId = Guid.NewGuid();
        var openBody = new { branchId = Guid.NewGuid(), tableId = Guid.NewGuid() };

        // Anonymous: refused by authorization before anything else, on
        // every session route.
        var (status, _) = await _fx.SendAsync(HttpMethod.Post, "/orders/table-sessions", null, openBody);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Get, $"/orders/table-sessions/{sessionId}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, _) = await _fx.SendAsync(HttpMethod.Post, $"/orders/table-sessions/{sessionId}/close", null,
            new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        // The owner reaches the service: opening against an unknown branch
        // is the service's own orders.not_found, and an unknown session id
        // is orders.not_found on the read — route, filters and service all
        // wired.
        (status, var body) = await _fx.SendAsync(HttpMethod.Post, "/orders/table-sessions",
            _fx.TenantAToken, openBody);
        Assert.Equal(HttpStatusCode.NotFound, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());

        (status, body) = await _fx.SendAsync(HttpMethod.Get, $"/orders/table-sessions/{sessionId}",
            _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.NotFound, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());

        // The session list answers for the owner (empty in this fixture).
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/orders/table-sessions?branchId={Guid.NewGuid()}", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var listDoc = JsonDocument.Parse(body);
        Assert.Equal(0, listDoc.RootElement.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task The_qr_dine_in_route_is_anonymous_and_oracle_free()
    {
        // D-121 (F5): POST /qr/table/orders is anonymous; a bad token and a
        // malformed body are the ONE identical orders.not_found — never a
        // framework 400 shape, never a distinguishable failure.
        var badToken = await PostQrDineIn("no-such-token", "http-qr-1");
        Assert.Equal(HttpStatusCode.NotFound, badToken.StatusCode);
        var badBody = await badToken.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(badBody))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());

        using var malformedRequest = new HttpRequestMessage(HttpMethod.Post, "/qr/table/orders");
        malformedRequest.Content = new StringContent("{not json", Encoding.UTF8, "application/json");
        using var malformedResponse = await Client.SendAsync(malformedRequest);
        Assert.Equal(HttpStatusCode.NotFound, malformedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(badBody),
            NormalizeTraceId(await malformedResponse.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task The_public_bill_and_assign_waiter_routes_are_mapped()
    {
        // D-126 (B-12/B-13): POST /qr/table/bill is anonymous and collapses
        // a bad token and a malformed body to the ONE identical
        // orders.not_found; POST /orders/table-sessions/{id}/assign-waiter
        // is an authenticated orders.update route reaching the service.
        using var billRequest = new HttpRequestMessage(HttpMethod.Post, "/qr/table/bill");
        billRequest.Content = JsonContent.Create(new { token = "no-such-token" });
        using var billResponse = await Client.SendAsync(billRequest);
        Assert.Equal(HttpStatusCode.NotFound, billResponse.StatusCode);
        var billBody = await billResponse.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(billBody))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());

        using var malformedRequest = new HttpRequestMessage(HttpMethod.Post, "/qr/table/bill");
        malformedRequest.Content = new StringContent("{not json", Encoding.UTF8, "application/json");
        using var malformedResponse = await Client.SendAsync(malformedRequest);
        Assert.Equal(HttpStatusCode.NotFound, malformedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(billBody),
            NormalizeTraceId(await malformedResponse.Content.ReadAsStringAsync()));

        var sessionId = Guid.NewGuid();
        var (status, _) = await _fx.SendAsync(HttpMethod.Post,
            $"/orders/table-sessions/{sessionId}/assign-waiter", null, new { waiterUserId = (Guid?)null });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        (status, var body) = await _fx.SendAsync(HttpMethod.Post,
            $"/orders/table-sessions/{sessionId}/assign-waiter", _fx.TenantAToken,
            new { waiterUserId = (Guid?)null });
        Assert.Equal(HttpStatusCode.NotFound, status);
        using var assignDoc = JsonDocument.Parse(body);
        Assert.Equal("orders.not_found", assignDoc.RootElement.GetProperty("errorCode").GetString());
    }

    private async Task<HttpResponseMessage> PostQrDineIn(string token, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/qr/table/orders");
        request.Content = JsonContent.Create(new
        {
            token,
            lines = new[]
            {
                new { menuItemId = Guid.NewGuid(), variantId = (Guid?)null, modifierIds = Array.Empty<Guid>(), quantity = 1, notes = (string?)null }
            },
            customerName = "Guest Customer",
            customerPhone = "03001234567",
            idempotencyKey,
        });
        return await Client.SendAsync(request);
    }

    private static object DiscountOrderBody(Guid branchId, string idempotencyKey) => new
    {
        branchId,
        channel = 1, // Staff
        orderType = 0, // Takeaway
        lines = new[]
        {
            new { menuItemId = Guid.NewGuid(), variantId = (Guid?)null, modifierIds = Array.Empty<Guid>(), quantity = 1, notes = (string?)null }
        },
        customerName = "Http Customer",
        customerPhone = "03001234567",
        idempotencyKey,
        discountType = 1, // Percent (the host carries no string-enum converter)
        discountValue = 10m,
        discountReason = "HTTP discount test",
    };

    // -- Public plane -------------------------------------------------------

    [Fact]
    public async Task Public_placement_failures_are_oracle_free()
    {
        var unknownBranch = await PostPublicOrder(WebHttpSeed.PublicSlug, "no-such-branch", "http-pub-1");
        var unknownStore = await PostPublicOrder(WebHttpSeed.UnknownSlug, "main", "http-pub-2");

        Assert.Equal(HttpStatusCode.NotFound, unknownBranch.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownStore.StatusCode);
        Assert.Equal(
            NormalizeTraceId(await unknownBranch.Content.ReadAsStringAsync()),
            NormalizeTraceId(await unknownStore.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Public_placement_over_the_body_cap_is_the_generic_400()
    {
        // B9: the public placement route reads its body by hand under a
        // 512 KB cap (legitimate-maximum sizing): an oversized body is the ONE generic
        // orders.invalid_request, never a framework error shape.
        var padded = new string('x', 600 * 1024);
        var json = $$"""{"lines":[],"customerName":"{{padded}}","customerPhone":"03001234567","orderType":0,"idempotencyKey":"http-pub-big"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/branches/main/orders");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("orders.invalid_request", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Public_status_lookup_is_a_post_with_the_phone_in_the_body_and_stays_oracle_free()
    {
        // D-115 (N-20): the phone travels in the POST body, never the URL.
        var unknownNumber = await PostPublicStatus("DK-main-20261208-0001", "03001234567");
        var otherPhone = await PostPublicStatus("DK-main-20261208-0001", "03007654321");

        Assert.Equal(HttpStatusCode.NotFound, unknownNumber.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherPhone.StatusCode);
        var firstBody = await unknownNumber.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(firstBody))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await otherPhone.Content.ReadAsStringAsync()));

        // The old GET-with-query-param route is gone: the path now exists
        // only as POST, so a GET serves no order data. The exact refusal
        // shape is pipeline-dependent (the N-13 fallback policy challenges
        // the method-mismatched request with 401 before a 405 can be
        // produced; 404 is the other honest shape) — the invariant pinned
        // here is that the phone-in-URL lookup is dead, not one shape.
        using var getResponse = await Client.GetAsync(
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001?phone=03001234567");
        Assert.Contains(getResponse.StatusCode,
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.DoesNotContain("orderNumber",
            await getResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Public_receipt_lookup_stays_oracle_free_including_malformed_bodies()
    {
        // D-119 (F2) + S-01: the public receipt is a clone of the status
        // lookup — POST, phone + access token in the body, hand-read
        // under the 4 KB cap, and EVERY failure (unknown number, wrong
        // phone, missing/wrong token, malformed or oversized body) is
        // the one identical orders.not_found.
        var unknownNumber = await PostPublicReceipt("DK-main-20261208-0001", "03001234567");
        var otherPhone = await PostPublicReceipt("DK-main-20261208-0001", "03007654321");

        Assert.Equal(HttpStatusCode.NotFound, unknownNumber.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherPhone.StatusCode);
        var firstBody = await unknownNumber.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(firstBody))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await otherPhone.Content.ReadAsStringAsync()));

        // A malformed body is indistinguishable from an unknown order —
        // never a framework 400 shape.
        using var malformedRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001/receipt");
        malformedRequest.Content = new StringContent("{not json", Encoding.UTF8, "application/json");
        using var malformedResponse = await Client.SendAsync(malformedRequest);
        Assert.Equal(HttpStatusCode.NotFound, malformedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await malformedResponse.Content.ReadAsStringAsync()));

        // An oversized body (> 4 KB) collapses to the same not-found.
        var padded = new string('x', 5 * 1024);
        using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001/receipt");
        oversizedRequest.Content = new StringContent(
            $$"""{"phone":"{{padded}}"}""", Encoding.UTF8, "application/json");
        using var oversizedResponse = await Client.SendAsync(oversizedRequest);
        Assert.Equal(HttpStatusCode.NotFound, oversizedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await oversizedResponse.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Public_cancel_is_anonymous_and_oracle_free_including_malformed_bodies()
    {
        // A-11 (D-129) + S-01: the customer self-cancel is a clone of the
        // status lookup — POST, phone + access token in the body,
        // hand-read under the 4 KB cap, anonymous — and EVERY lookup
        // failure (unknown number, wrong phone, missing/wrong token,
        // unknown store, malformed or oversized body) is the one
        // identical orders.not_found. (A full cancel SUCCESS needs a
        // sellable branch this fixture does not seed; it is proven at
        // the service layer by OrdersPublicCancelTests.)
        var unknownNumber = await PostPublicCancel("DK-main-20261208-0001", "03001234567");
        var otherPhone = await PostPublicCancel("DK-main-20261208-0001", "03007654321");

        Assert.Equal(HttpStatusCode.NotFound, unknownNumber.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherPhone.StatusCode);
        var firstBody = await unknownNumber.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(firstBody))
            Assert.Equal("orders.not_found", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await otherPhone.Content.ReadAsStringAsync()));

        using var unknownStoreRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.UnknownSlug}/orders/DK-main-20261208-0001/cancel");
        unknownStoreRequest.Content = JsonContent.Create(new { phone = "03001234567" });
        using var unknownStoreResponse = await Client.SendAsync(unknownStoreRequest);
        Assert.Equal(HttpStatusCode.NotFound, unknownStoreResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await unknownStoreResponse.Content.ReadAsStringAsync()));

        // A malformed body is indistinguishable from an unknown order —
        // never a framework 400 shape.
        using var malformedRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001/cancel");
        malformedRequest.Content = new StringContent("{not json", Encoding.UTF8, "application/json");
        using var malformedResponse = await Client.SendAsync(malformedRequest);
        Assert.Equal(HttpStatusCode.NotFound, malformedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await malformedResponse.Content.ReadAsStringAsync()));

        // An oversized body (> 4 KB) collapses to the same not-found.
        var padded = new string('x', 5 * 1024);
        using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001/cancel");
        oversizedRequest.Content = new StringContent(
            $$"""{"phone":"{{padded}}"}""", Encoding.UTF8, "application/json");
        using var oversizedResponse = await Client.SendAsync(oversizedRequest);
        Assert.Equal(HttpStatusCode.NotFound, oversizedResponse.StatusCode);
        Assert.Equal(NormalizeTraceId(firstBody),
            NormalizeTraceId(await oversizedResponse.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Public_cancel_exists_only_as_a_post_with_the_phone_in_the_body()
    {
        // The cancel path exists only as POST (the phone-in-URL shape is
        // dead, exactly like the status lookup): a GET serves no order
        // data. The exact refusal shape is pipeline-dependent (401 from
        // the fallback policy, 404 or 405) — the invariant is that no
        // cancel or order data is reachable by GET.
        using var getResponse = await Client.GetAsync(
            $"/s/{WebHttpSeed.PublicSlug}/orders/DK-main-20261208-0001/cancel?phone=03001234567");
        Assert.Contains(getResponse.StatusCode,
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.DoesNotContain("orderNumber",
            await getResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // -- Reporting (A-04) ---------------------------------------------------

    private static readonly string[] ReportRoutes =
    {
        "/orders/reports/daily?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-12-31T00:00:00Z",
        "/orders/reports/branches?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-12-31T00:00:00Z",
        "/orders/reports/payment-methods?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-12-31T00:00:00Z",
        "/orders/reports/top-products?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-12-31T00:00:00Z",
        "/orders/reports/staff-activity?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-12-31T00:00:00Z",
    };

    [Fact]
    public async Task The_report_routes_answer_for_the_owner_and_reject_anonymous_callers()
    {
        // reports.advanced (owner 2026-12-20): the five detailed
        // reports require the plan entitlement on top of the owner
        // permissions, fail closed. The shared fixture tenant carries
        // NO plan by design (other suites assert its no-plan picker
        // state), so this fact runs on its own fresh owner: first
        // unentitled — every route is the gate's 403 — then with an
        // active plan granting reports.advanced, where every route
        // answers. The gate itself is not weakened for the OK leg.
        var (ownerToken, tenantId) = await RegisterReportsOwnerAsync();

        foreach (var route in ReportRoutes)
        {
            var (status, body) = await _fx.SendAsync(HttpMethod.Get, route, ownerToken);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("orders.reports_not_entitled",
                doc.RootElement.GetProperty("errorCode").GetString());
        }

        await SeedAdvancedReportsEntitlementAsync(tenantId);

        foreach (var route in ReportRoutes)
        {
            var (status, body) = await _fx.SendAsync(HttpMethod.Get, route, ownerToken);
            Assert.Equal(HttpStatusCode.OK, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);

            var (anonStatus, _) = await _fx.SendAsync(HttpMethod.Get, route, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonStatus);
        }

        // The range guard rides through HTTP: an inverted range is the
        // service's orders.validation, not a framework shape.
        var (badStatus, badBody) = await _fx.SendAsync(HttpMethod.Get,
            "/orders/reports/daily?fromUtc=2026-12-31T00:00:00Z&toUtc=2026-01-01T00:00:00Z", ownerToken);
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        using var badDoc = JsonDocument.Parse(badBody);
        Assert.Equal("orders.validation", badDoc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_payment_status_parameter_passes_through_on_the_orders_list()
    {
        // A-04 (D-130): "unpaid bills" is the existing list with
        // paymentStatus bound (0 = Unpaid — the host carries no
        // string-enum converter).
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/orders/?paymentStatus=0", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_report_route_without_a_tenant_scope_is_refused_by_the_access_filter()
    {
        // Same RequireAccess contract as the staff routes: an
        // authenticated user with NO tenant scope is refused (400)
        // before the service is reached.
        var token = await RegisterVerifyLoginNoTenantAsync("reports");

        var (status, body) = await _fx.SendAsync(HttpMethod.Get, ReportRoutes[0], token);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("salesTotal", body, StringComparison.Ordinal);
    }

    // -- Customers (A-01) ---------------------------------------------------

    [Fact]
    public async Task The_customer_routes_answer_for_the_owner_and_reject_anonymous_callers()
    {
        // A-01 (D-131): the staff customer book is mapped under
        // orders.view — the list answers for the owner (an empty page:
        // this fixture seeds no orders), and anonymous callers are 401
        // on reads and writes alike. There is no public-plane customer
        // surface at all.
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/orders/customers", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        var (anonStatus, _) = await _fx.SendAsync(HttpMethod.Get, "/orders/customers", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonStatus);

        var (anonWriteStatus, _) = await _fx.SendAsync(HttpMethod.Put,
            $"/orders/customers/{Guid.NewGuid()}", null, new { notes = "x", preferences = (string?)null });
        Assert.Equal(HttpStatusCode.Unauthorized, anonWriteStatus);

        // An unknown customer id reaches the service and answers its
        // own orders.not_found (the route is mapped and guarded, not
        // shadowed by /{orderId:guid}).
        var (missingStatus, missingBody) = await _fx.SendAsync(HttpMethod.Get,
            $"/orders/customers/{Guid.NewGuid()}", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);
        using var missingDoc = JsonDocument.Parse(missingBody);
        Assert.Equal("orders.not_found", missingDoc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task The_customer_history_route_is_mapped_and_guarded_like_the_detail_route()
    {
        // A-01 (D-131): GET /orders/customers/{id}/orders follows list
        // semantics — an unknown customer is an empty page for the
        // owner, and anonymous callers are 401.
        var (status, body) = await _fx.SendAsync(HttpMethod.Get,
            $"/orders/customers/{Guid.NewGuid()}/orders", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        var (anonStatus, _) = await _fx.SendAsync(HttpMethod.Get,
            $"/orders/customers/{Guid.NewGuid()}/orders", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonStatus);
    }

    [Fact]
    public async Task A_customer_write_route_without_a_tenant_scope_is_refused_by_the_access_filter()
    {
        // Same RequireAccess contract as the other write routes: an
        // authenticated user with NO tenant scope is refused (400)
        // before the service is reached.
        var token = await RegisterVerifyLoginNoTenantAsync("customers");

        var (status, body) = await _fx.SendAsync(HttpMethod.Put,
            $"/orders/customers/{Guid.NewGuid()}", token, new { notes = "x", preferences = (string?)null });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("normalizedPhone", body, StringComparison.Ordinal);
    }

    // -- Helpers ------------------------------------------------------------

    private async Task<HttpResponseMessage> PostPublicOrder(string slug, string branchCode, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/s/{slug}/branches/{branchCode}/orders");
        request.Content = JsonContent.Create(new
        {
            lines = new[]
            {
                new { menuItemId = Guid.NewGuid(), variantId = (Guid?)null, modifierIds = Array.Empty<Guid>(), quantity = 1, notes = (string?)null }
            },
            customerName = "Guest Customer",
            customerPhone = "03001234567",
            orderType = 0,
            idempotencyKey,
        });
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostPublicStatus(string orderNumber, string phone)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/{orderNumber}/status");
        request.Content = JsonContent.Create(new { phone });
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostPublicCancel(string orderNumber, string phone)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/{orderNumber}/cancel");
        request.Content = JsonContent.Create(new { phone });
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostPublicReceipt(string orderNumber, string phone)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/s/{WebHttpSeed.PublicSlug}/orders/{orderNumber}/receipt");
        request.Content = JsonContent.Create(new { phone });
        return await Client.SendAsync(request);
    }

    /// <summary>register → verify-email → login WITHOUT onboarding: a real
    /// authenticated user with no tenant membership and therefore no tenant
    /// permissions — the fixture's own flow, minus the tenant step.</summary>
    private async Task<string> RegisterVerifyLoginNoTenantAsync(string caller)
    {
        // One identity PER CALLER (D-115 program correction): the fixture is
        // shared across the whole class, so two callers registering the same
        // fixed email collide — the second caller's inbox read returns the
        // first caller's already-consumed verification token and
        // verify-email rightly rejects it as invalid.
        var email = $"webhttp.orders.noperm+{caller}@example.com";
        var mobile = caller switch
        {
            "discount" => "03001110010",
            // A-04: the reports caller needs its OWN mobile too — the
            // number is a unique login identifier, so reusing the staff
            // caller's number makes this registration fail validation.
            "reports" => "03001110011",
            // A-01: the customers caller needs its OWN mobile too (same
            // unique-login-identifier reason as the reports caller).
            "customers" => "03001110012",
            _ => "03001110009",
        };
        const string password = "WebHttp!NoPerm-2026";
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "No Permissions", mobile });
        Assert.True(status == HttpStatusCode.Accepted, $"register returned {(int)status}: {body}");

        var inbox = _fx.Host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var attempt = 0; attempt < 300 && token is null; attempt++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/verify-email", null, new { token });
        Assert.True(status == HttpStatusCode.NoContent, $"verify-email returned {(int)status}: {body}");

        return await _fx.LoginAsync(email, password);
    }

    /// <summary>A fresh tenant owner for the reports fact (register →
    /// verify → login → onboarding → login → store create for the
    /// tenant id), so seeding its plan cannot disturb the shared
    /// fixture tenant's no-plan state other suites assert.</summary>
    private async Task<(string Token, Guid TenantId)> RegisterReportsOwnerAsync()
    {
        const string email = "webhttp.orders.reports-owner@example.com";
        const string password = "WebHttp!Reports-2026";
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "Reports Owner", mobile = "03001110013" });
        Assert.True(status == HttpStatusCode.Accepted, $"register returned {(int)status}: {body}");

        var inbox = _fx.Host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var attempt = 0; attempt < 300 && token is null; attempt++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token });
        Assert.True(status == HttpStatusCode.NoContent, $"verify-email returned {(int)status}: {body}");

        var preTenantToken = await _fx.LoginAsync(email, password);
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/onboarding/business", preTenantToken,
            new { name = "WebHttp Reports House" });
        Assert.True(status == HttpStatusCode.Created, $"onboarding returned {(int)status}: {body}");

        var ownerToken = await _fx.LoginAsync(email, password);
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/store/", ownerToken,
            new { name = "WebHttp Reports House", slug = "webhttp-reports-house" });
        Assert.True(status == HttpStatusCode.OK, $"store create returned {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        return (ownerToken, doc.RootElement.GetProperty("tenantId").GetGuid());
    }

    /// <summary>Active subscription whose plan grants the Boolean
    /// reports.advanced entitlement — the Employee/Journey seed shape
    /// (private plan, version published after its entitlements land).
    /// The feature row is reused if another fact already created it.</summary>
    private async Task SeedAdvancedReportsEntitlementAsync(Guid tenantId)
    {
        using var scope = _fx.Host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "WEBHTTP-RPT", Name = "WebHttp Reports",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "WebHttp Reports v1", MonthlyPrice = 0, AnnualPrice = 0,
            Currency = "PKR", Status = PlanStatus.Draft, CreatedAtUtc = now,
            EffectiveAtUtc = now, PublishedAtUtc = now
        };
        var feature = await db.Features.FirstOrDefaultAsync(
            f => f.Key == KnownEntitlementKeys.ReportsAdvanced);
        if (feature is null)
        {
            db.Features.Add(new SubscriptionFeature
            {
                Key = KnownEntitlementKeys.ReportsAdvanced, Name = "Advanced reports",
                Type = EntitlementType.Boolean, Active = true, CreatedAtUtc = now
            });
        }
        else
        {
            feature.Active = true;
        }
        db.Plans.Add(plan);
        db.PlanVersions.Add(version);
        db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = version.Id, FeatureKey = KnownEntitlementKeys.ReportsAdvanced,
            BooleanValue = true
        });
        await db.SaveChangesAsync();
        version.Status = PlanStatus.Published;
        db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, Currency = "PKR",
            PlanNameSnapshot = plan.Name, PlanVersionNumber = 1,
            StartsAtUtc = now.AddDays(-1), CurrentPeriodStartsAtUtc = now.AddDays(-1),
            CurrentPeriodEndsAtUtc = now.AddDays(30)
        });
        await db.SaveChangesAsync();
    }

    private static string NormalizeTraceId(string problemJson)
        => Regex.Replace(problemJson, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"<per-request>\"");
}
