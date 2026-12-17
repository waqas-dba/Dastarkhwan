using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Validation;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests.Validation;

/// <summary>
/// S-06 (audit L4-05): malformed placement payloads answer the plain
/// orders.validation 400 on every plane — never a 500. A null line
/// element previously passed validation and NullReference'd in the
/// creation funnel's fingerprint; modifier/code lists and order-code
/// lengths were unbounded; the idempotency key had no entropy floor, so
/// a guessable key ("1") collided across customers in the tenant-wide
/// namespace. Normal orders (UUID keys, real codes) are unchanged.
/// </summary>
public sealed class OrdersValidationEdgesS06Tests : IDisposable
{
    // Obviously-fake low-entropy fixture (still ≥16 chars for the S-06
    // floor); a hex-shaped value here trips gitleaks generic-api-key.
    private const string Key = "test-key-test-key-test";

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

    public OrdersValidationEdgesS06Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    private static OrderLineRequest Line(
        IReadOnlyList<Guid>? modifierIds = null,
        string? orderCode = null, string? variantOrderCode = null,
        IReadOnlyList<string>? modifierOrderCodes = null)
        => new(Guid.NewGuid(), null, modifierIds ?? Array.Empty<Guid>(), 1, null,
            orderCode, variantOrderCode, modifierOrderCodes);

    private static PublicOrderRequest Public(IReadOnlyList<OrderLineRequest> lines, string key = Key)
        => new(lines, "Guest Customer", "03007654321", OrderType.Takeaway, key, ExpectedTotal: 500m);

    // --- Null line element: the L4-05 500 -----------------------------------

    [Fact]
    public void Null_line_element_fails_validation_on_every_plane()
    {
        var lines = new OrderLineRequest[] { null! };

        var staff = new CreateStaffOrderRequestValidator().Validate(new CreateStaffOrderRequest(
            Guid.NewGuid(), OrderChannel.Staff, OrderType.Takeaway, lines,
            "Walk-in Customer", "03001234567", Key));
        Assert.False(staff.IsValid);
        Assert.Contains(staff.Errors, e => e.ErrorMessage == "An order line is missing.");

        var pub = new PublicOrderRequestValidator().Validate(Public(lines));
        Assert.False(pub.IsValid);
        Assert.Contains(pub.Errors, e => e.ErrorMessage == "An order line is missing.");

        var session = new CreateSessionOrderRequestValidator().Validate(
            new CreateSessionOrderRequest(lines, Key));
        Assert.False(session.IsValid);
        Assert.Contains(session.Errors, e => e.ErrorMessage == "An order line is missing.");

        var dineIn = new PublicDineInOrderRequestValidator().Validate(new PublicDineInOrderRequest(
            "token", lines, "Guest", "03001234567", Key, ExpectedTotal: 500m));
        Assert.False(dineIn.IsValid);
        Assert.Contains(dineIn.Errors, e => e.ErrorMessage == "An order line is missing.");
    }

    [Fact]
    public async Task Null_line_public_placement_answers_400_not_500()
    {
        var s = Build();
        var request = Public(new OrderLineRequest[] { null! });

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, request);

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Null_line_staff_placement_answers_400_not_500()
    {
        var s = Build();
        var request = new CreateStaffOrderRequest(
            s.BranchId, OrderChannel.Staff, OrderType.Takeaway,
            new OrderLineRequest[] { null! },
            "Walk-in Customer", "03001234567", Key);

        var result = await s.Service.CreateStaffOrderAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    // --- Modifier / code list caps ------------------------------------------

    [Fact]
    public void Modifier_and_code_lists_are_capped_per_line()
    {
        var validator = new PublicOrderRequestValidator();

        var atCap = Public(new[] { Line(
            modifierIds: Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray()) });
        Assert.True(validator.Validate(atCap).IsValid);

        var overIds = Public(new[] { Line(
            modifierIds: Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray()) });
        var overIdsResult = validator.Validate(overIds);
        Assert.False(overIdsResult.IsValid);
        Assert.Contains(overIdsResult.Errors,
            e => e.ErrorMessage == "A line may choose at most 50 add-ons.");

        var overCodes = Public(new[] { Line(
            modifierOrderCodes: Enumerable.Range(0, 51).Select(i => $"1-0.0/m0.{i}").ToArray()) });
        Assert.False(validator.Validate(overCodes).IsValid);

        // A null modifier list still reads as "none chosen", as before.
        var nullIds = Public(new[] { new OrderLineRequest(
            Guid.NewGuid(), null, null!, 1) });
        Assert.True(validator.Validate(nullIds).IsValid);
    }

    [Fact]
    public void Order_codes_are_length_capped_and_entries_must_be_real()
    {
        var validator = new PublicOrderRequestValidator();
        var oversize = new string('1', 65);

        Assert.False(validator.Validate(Public(new[] { Line(orderCode: oversize) })).IsValid);
        Assert.False(validator.Validate(Public(new[] { Line(variantOrderCode: oversize) })).IsValid);
        Assert.False(validator.Validate(Public(new[]
        {
            Line(modifierOrderCodes: new string[] { null! })
        })).IsValid);
        Assert.False(validator.Validate(Public(new[]
        {
            Line(modifierOrderCodes: new[] { "  " })
        })).IsValid);
        Assert.False(validator.Validate(Public(new[]
        {
            Line(modifierOrderCodes: new[] { oversize })
        })).IsValid);

        // Real minted shapes pass untouched.
        Assert.True(validator.Validate(Public(new[]
        {
            Line(orderCode: "12-3.4", variantOrderCode: "12-3.4/v1",
                modifierOrderCodes: new[] { "12-3.4/m0.1" })
        })).IsValid);
    }

    // --- Idempotency-key entropy floor ---------------------------------------

    [Theory]
    [InlineData("1", false)]
    [InlineData("short-key", false)]
    [InlineData("123456789012345", false)] // 15 chars
    [InlineData("1234567890123456", true)] // 16 chars
    [InlineData("test-key-test-key-test-key-test", true)]
    [InlineData("has a space in it ok", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Idempotency_key_needs_the_entropy_floor(string? key, bool valid)
    {
        var result = new PublicOrderRequestValidator().Validate(Public(new[] { Line() }, key!));
        Assert.Equal(valid, result.IsValid);
        if (!valid)
            Assert.Contains(result.Errors,
                e => e.ErrorMessage == "An idempotency key of 16 to 120 characters is required.");
    }

    [Fact]
    public void Idempotency_key_cap_still_applies()
    {
        var validator = new PublicOrderRequestValidator();
        Assert.True(validator.Validate(Public(new[] { Line() }, new string('k', 120))).IsValid);
        Assert.False(validator.Validate(Public(new[] { Line() }, new string('k', 121))).IsValid);
    }

    // --- Normal orders unchanged ---------------------------------------------

    [Fact]
    public async Task A_normal_public_order_still_places()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, Guid.NewGuid().ToString(), expectedTotal: 1580m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Value!.OrderNumber));
    }
}
