using System.Security.Cryptography;
using System.Text;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// S-01 (L4-01, the audit's sole P0): the public status / receipt /
/// cancel surfaces require the per-order access token issued at public
/// placement — 256-bit CSPRNG, SHA-256 hash at rest — on top of the
/// order number and the customer's phone. Before S-01 the sequential
/// order number (DK-{branch}-{date}-{seq:D4}) plus a known phone was
/// the whole credential: anyone holding a customer's mobile number
/// could enumerate the day's sequence and read the receipt (name, home
/// address, instructions) or cancel the pending order. These tests pin
/// that the enumeration is dead, that every credential failure is the
/// one identical orders.not_found, that staff flows are untouched, and
/// that orders with no token issued (pre-S-01, staff-placed) fail
/// closed publicly with no grace path.
/// </summary>
public sealed class OrdersPublicAccessTokenTests : IDisposable
{
    private const string Phone = "03007654321";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersPublicAccessTokenTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings);

    private async Task<PublicOrderPlacementDto> PlacePublicAsync(OrdersScenario s, string key)
    {
        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, key));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        return placed.Value!;
    }

    private static void AssertGenericNotFound<T>(OrdersResult<T> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.not_found", result.Failure!.Code);
        Assert.Equal("The order was not found.", result.Failure.Message);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Placement_issues_a_256_bit_token_and_stores_only_its_hash()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "s01-issue");
        var other = await PlacePublicAsync(s, "s01-issue-2");

        // 43 base64url chars = 256 bits, no padding, never sequential:
        // two placements never share or neighbour a token.
        Assert.NotNull(placed.AccessToken);
        Assert.Equal(43, placed.AccessToken!.Length);
        Assert.All(placed.AccessToken, c =>
            Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.NotEqual(placed.AccessToken, other.AccessToken);

        // At rest: exactly the SHA-256 hex digest, never the plaintext.
        var row = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.OrderNumber == placed.OrderNumber);
        var expectedHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(placed.AccessToken)));
        Assert.Equal(expectedHash, row.PublicAccessTokenHash);
        Assert.NotEqual(placed.AccessToken, row.PublicAccessTokenHash);
        Assert.Equal(64, row.PublicAccessTokenHash!.Length);
    }

    [Fact]
    public async Task Number_and_phone_alone_cannot_read_status_or_receipt_or_cancel()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "s01-phone-only");

        // The exact L4-01 attack: correct sequential number + correct
        // phone, no token (and every malformed spelling of one).
        // A case-flipped spelling of the real token is a different
        // credential (exactly one canonical spelling is valid).
        var flipped = placed.AccessToken!.ToCharArray();
        var letterAt = Array.FindIndex(flipped, char.IsAsciiLetter);
        if (letterAt >= 0)
            flipped[letterAt] = char.IsUpper(flipped[letterAt])
                ? char.ToLowerInvariant(flipped[letterAt])
                : char.ToUpperInvariant(flipped[letterAt]);
        foreach (var token in new string?[] { null, "", "x", placed.OrderNumber,
                     placed.AccessToken + "=", " " + placed.AccessToken,
                     new string(flipped) })
        {
            AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
                OrdersSeed.Slug, placed.OrderNumber, Phone, token));
            AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
                OrdersSeed.Slug, placed.OrderNumber, Phone, token));
            AssertGenericNotFound(await s.Service.CancelPublicOrderAsync(
                OrdersSeed.Slug, placed.OrderNumber,
                new PublicOrderCancelRequest(Phone, AccessToken: token)));
        }

        // Nothing was cancelled or disclosed: with the real token the
        // order is still there, still pending.
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, placed.AccessToken);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal(OrderStatus.PendingConfirmation, status.Value!.Status);
    }

    [Fact]
    public async Task Correct_token_link_works_for_status_receipt_and_cancel()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "s01-happy");

        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, placed.AccessToken);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal(placed.OrderNumber, status.Value!.OrderNumber);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, placed.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(placed.OrderNumber, receipt.Value!.OrderNumber);

        var cancelled = await s.Service.CancelPublicOrderAsync(
            OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest(Phone, AccessToken: placed.AccessToken));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value!.Status);
    }

    [Fact]
    public async Task Neighbour_enumeration_and_wrong_legs_are_one_generic_error()
    {
        var s = Build();
        var victim = await PlacePublicAsync(s, "s01-victim");
        var neighbour = await PlacePublicAsync(s, "s01-neighbour");

        // The neighbour's real token does not open the victim's order,
        // and vice versa — a token is bound to exactly one order.
        AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, victim.OrderNumber, Phone, neighbour.AccessToken));
        AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, neighbour.OrderNumber, Phone, victim.AccessToken));
        AssertGenericNotFound(await s.Service.CancelPublicOrderAsync(
            OrdersSeed.Slug, victim.OrderNumber,
            new PublicOrderCancelRequest(Phone, AccessToken: neighbour.AccessToken)));

        // Correct token, wrong phone: the phone second check refuses.
        AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, victim.OrderNumber, "03009999999", victim.AccessToken));

        // Enumerating the sequence around the victim with the victim's
        // phone and no token (or the attacker's own token) finds
        // nothing, identically, at every step.
        var prefix = victim.OrderNumber[..^4];
        var seq = int.Parse(victim.OrderNumber[^4..]);
        for (var delta = -3; delta <= 3; delta++)
        {
            var candidate = $"{prefix}{seq + delta:D4}";
            AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
                OrdersSeed.Slug, candidate, Phone, null));
            if (candidate != neighbour.OrderNumber)
                AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
                    OrdersSeed.Slug, candidate, Phone, neighbour.AccessToken));
        }

        // Cross-store/tenant: the same number+phone+token under another
        // tenant's slug resolves to that tenant and finds nothing.
        _lookup.AddStore(Guid.NewGuid(), Guid.NewGuid(), "other-shop", "Other Shop");
        AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
            "other-shop", victim.OrderNumber, Phone, victim.AccessToken));
        AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
            "other-shop", victim.OrderNumber, Phone, victim.AccessToken));
    }

    [Fact]
    public async Task Staff_placed_and_legacy_orders_fail_closed_publicly_but_staff_flows_work()
    {
        var s = Build();

        // Staff-placed: no public credential is issued.
        var staff = await OrdersSeed.CreatePendingAsync(s, "s01-staff");
        var staffRow = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.OrderNumber == staff.OrderNumber);
        Assert.Null(staffRow.PublicAccessTokenHash);
        var anyToken = new string('A', 43);
        AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, staff.OrderNumber, "03001234567", anyToken));
        AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, staff.OrderNumber, "03001234567", anyToken));
        AssertGenericNotFound(await s.Service.CancelPublicOrderAsync(
            OrdersSeed.Slug, staff.OrderNumber,
            new PublicOrderCancelRequest("03001234567", AccessToken: anyToken)));

        // Staff flows are unchanged: detail + staff receipt still read.
        var detail = await s.Service.GetOrderAsync(staff.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var staffReceipt = await s.Service.GetReceiptAsync(staff.Id);
        Assert.True(staffReceipt.IsSuccess, staffReceipt.Failure?.Code);

        // Legacy (pre-S-01): a public order whose row has no hash —
        // simulated by clearing it — fails closed even for the token
        // that was issued. No number+phone grace path exists.
        var legacy = await PlacePublicAsync(s, "s01-legacy");
        await _db.Orders.IgnoreQueryFilters()
            .Where(x => x.OrderNumber == legacy.OrderNumber)
            .ExecuteUpdateAsync(x => x.SetProperty(o => o.PublicAccessTokenHash, (string?)null));
        // The placement tracked the row in this context; a real legacy
        // request arrives on a fresh context. Clear so the lookup reads
        // the wiped hash from the database, not the identity map.
        _db.ChangeTracker.Clear();
        AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, legacy.OrderNumber, Phone, legacy.AccessToken));
        AssertGenericNotFound(await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, legacy.OrderNumber, Phone, legacy.AccessToken));
        AssertGenericNotFound(await s.Service.CancelPublicOrderAsync(
            OrdersSeed.Slug, legacy.OrderNumber,
            new PublicOrderCancelRequest(Phone, AccessToken: legacy.AccessToken)));
    }

    [Fact]
    public async Task Exact_idempotent_replay_rotates_the_token_and_the_old_link_dies()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "s01-replay");

        // Same key + same details (the lost-response retry): same order,
        // fresh token — hash-at-rest cannot re-disclose the original.
        var replay = await PlacePublicAsync(s, "s01-replay");
        Assert.Equal(placed.OrderNumber, replay.OrderNumber);
        Assert.NotNull(replay.AccessToken);
        Assert.NotEqual(placed.AccessToken, replay.AccessToken);

        AssertGenericNotFound(await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, placed.AccessToken));
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, replay.AccessToken);
        Assert.True(status.IsSuccess, status.Failure?.Code);

        // Same key, DIFFERENT details: the idempotency conflict stands
        // and does not rotate — the live token keeps working.
        var conflict = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "s01-replay", quantity: 1) with { ExpectedTotal = 500m });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);
        var stillWorks = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, Phone, replay.AccessToken);
        Assert.True(stillWorks.IsSuccess, stillWorks.Failure?.Code);
    }
}
