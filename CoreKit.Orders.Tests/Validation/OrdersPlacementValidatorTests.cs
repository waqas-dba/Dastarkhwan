using Xunit;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Validation;

namespace CoreKit.Orders.Tests.Validation;

// Validator unit tests for the four placement request shapes
// (FluentValidation Stage 4). Every rule mirrors the creation funnel's
// former request-validation block in OrderService.CreateOrderAsync —
// checks, order and messages lifted verbatim: lines non-empty / ≤ 100
// (OrderService.MaxOrderLines), line quantity ≤ 1,000 (MaxLineQuantity),
// name ≤ 160, phone via OrdersPhone, idempotency key 16–120 (S-06 entropy floor), the D-120
// coordinate rules, the ORD-17 F-6 length guards and the D-118 discount
// shape. The quantity LOWER bound is deliberately absent here: it is
// Catalog's catalog.invalid_quantity leg, pinned by
// OrdersCreationTests.An_invalid_quantity_fails_with_the_validators_code.
public sealed class OrdersPlacementValidatorTests
{
    private readonly CreateStaffOrderRequestValidator _staff = new();
    private readonly PublicOrderRequestValidator _public = new();
    private readonly CreateSessionOrderRequestValidator _session = new();
    private readonly PublicDineInOrderRequestValidator _dineIn = new();

    private static OrderLineRequest Line(int quantity = 1, string? notes = null)
        => new(Guid.NewGuid(), null, Array.Empty<Guid>(), quantity, notes);

    private static OrderLineRequest[] Lines(int count, int quantity = 1)
        => Enumerable.Range(0, count).Select(_ => Line(quantity)).ToArray();

    private static CreateStaffOrderRequest Staff(
        IReadOnlyList<OrderLineRequest>? lines = null, string name = "Walk-in Customer",
        string phone = "03001234567", string key = "key-test-key-test", OrderType type = OrderType.Takeaway,
        string? deliveryAddress = null, string? notes = null,
        OrderDiscountType discountType = OrderDiscountType.None, decimal? discountValue = null,
        string? discountReason = null, decimal? lat = null, decimal? lon = null,
        OrderPaymentIntent? intent = null)
        => new(Guid.NewGuid(), OrderChannel.Staff, type, lines ?? Lines(1), name, phone, key,
            deliveryAddress, null, notes, discountType, discountValue, discountReason, lat, lon, intent);

    // --- Staff plane ---------------------------------------------------------

    [Fact]
    public void Staff_Valid_Passes()
        => Assert.True(_staff.Validate(Staff()).IsValid);

    [Fact]
    public void Staff_Lines_EmptyNullAndCap()
    {
        var empty = _staff.Validate(Staff(lines: Array.Empty<OrderLineRequest>()));
        Assert.False(empty.IsValid);
        Assert.Equal("An order needs at least one line.", empty.Errors[0].ErrorMessage);

        var nullLines = _staff.Validate(new CreateStaffOrderRequest(Guid.NewGuid(), OrderChannel.Staff,
            OrderType.Takeaway, null!, "Walk-in Customer", "03001234567", "key-test-key-test"));
        Assert.False(nullLines.IsValid);
        Assert.Equal("An order needs at least one line.", nullLines.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(lines: Lines(100))).IsValid);

        var over = _staff.Validate(Staff(lines: Lines(101)));
        Assert.False(over.IsValid);
        Assert.Equal("An order may contain at most 100 lines.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Staff_LineQuantity_CapOnly()
    {
        Assert.True(_staff.Validate(Staff(lines: Lines(1, 1000))).IsValid);

        var over = _staff.Validate(Staff(lines: Lines(1, 1001)));
        Assert.False(over.IsValid);
        Assert.Equal("A line quantity may not exceed 1000.", over.Errors[0].ErrorMessage);

        // Quantity 0 is NOT an FV failure: the lower bound is Catalog's
        // catalog.invalid_quantity leg, which the funnel passes through.
        Assert.True(_staff.Validate(Staff(lines: Lines(1, 0))).IsValid);
    }

    [Fact]
    public void Staff_Name_RequiredAndCapShareOneMessage()
    {
        var blank = _staff.Validate(Staff(name: "  "));
        Assert.False(blank.IsValid);
        Assert.Equal("A customer name is required.", blank.Errors[0].ErrorMessage);

        var over = _staff.Validate(Staff(name: new string('a', 161)));
        Assert.False(over.IsValid);
        Assert.Equal("A customer name is required.", over.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(name: new string('a', 160))).IsValid);
    }

    [Theory]
    [InlineData("03001234567", true)]
    [InlineData("+923001234567", true)]
    [InlineData("923001234567", true)]
    [InlineData("0300 1234567", true)]
    [InlineData("12345", false)]
    [InlineData("02134567890", false)] // landline: national number must start with 3
    [InlineData("", false)]
    public void Staff_Phone_Formats(string phone, bool valid)
    {
        var result = _staff.Validate(Staff(phone: phone));
        Assert.Equal(valid, result.IsValid);
        if (!valid)
            Assert.Equal("A valid Pakistani mobile number is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Staff_IdempotencyKey_RequiredAndCap()
    {
        var blank = _staff.Validate(Staff(key: " "));
        Assert.False(blank.IsValid);
        Assert.Equal("An idempotency key of 16 to 120 characters is required.", blank.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(key: new string('k', 120))).IsValid);

        var over = _staff.Validate(Staff(key: new string('k', 121)));
        Assert.False(over.IsValid);
        Assert.Equal("An idempotency key of 16 to 120 characters is required.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Staff_Delivery_AddressRequiredOnlyForDelivery()
    {
        var missing = _staff.Validate(Staff(type: OrderType.Delivery));
        Assert.False(missing.IsValid);
        Assert.Equal("A delivery address is required for a delivery order.", missing.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(type: OrderType.Delivery, deliveryAddress: "House 1, Street 2")).IsValid);
        Assert.True(_staff.Validate(Staff(type: OrderType.Takeaway)).IsValid);
    }

    [Fact]
    public void Staff_Coordinates_BothOrNeitherInRangeNotZero()
    {
        const string message = "Delivery latitude and longitude must be supplied together, in range, and not both zero.";

        var latOnly = _staff.Validate(Staff(lat: 33.5m));
        Assert.False(latOnly.IsValid);
        Assert.Equal(message, latOnly.Errors[0].ErrorMessage);

        var outOfRange = _staff.Validate(Staff(lat: 91m, lon: 73m));
        Assert.False(outOfRange.IsValid);
        Assert.Equal(message, outOfRange.Errors[0].ErrorMessage);

        var zero = _staff.Validate(Staff(lat: 0m, lon: 0m));
        Assert.False(zero.IsValid);
        Assert.Equal(message, zero.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(lat: 33.5m, lon: 73.1m)).IsValid);
    }

    [Fact]
    public void Staff_LengthGuards_NotesAndLineNotes()
    {
        const string message = "An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).";

        var notes = _staff.Validate(Staff(notes: new string('n', 1001)));
        Assert.False(notes.IsValid);
        Assert.Equal(message, notes.Errors[0].ErrorMessage);

        var lineNotes = _staff.Validate(Staff(lines: new[] { Line(notes: new string('n', 501)) }));
        Assert.False(lineNotes.IsValid);
        Assert.Equal(message, lineNotes.Errors[0].ErrorMessage);

        Assert.True(_staff.Validate(Staff(notes: new string('n', 1000),
            lines: new[] { Line(notes: new string('n', 500)) })).IsValid);
    }

    [Fact]
    public void Staff_Discount_UndefinedTypeAndIntent()
    {
        var type = _staff.Validate(Staff(discountType: (OrderDiscountType)99));
        Assert.False(type.IsValid);
        Assert.Equal("A discount type must be a defined discount type.", type.Errors[0].ErrorMessage);

        var intent = _staff.Validate(Staff(intent: (OrderPaymentIntent)99));
        Assert.False(intent.IsValid);
        Assert.Equal("A payment intent must be a defined payment intent.", intent.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Staff_Discount_StrayFieldsOnNoneRejected()
    {
        var stray = _staff.Validate(Staff(discountValue: 10m));
        Assert.False(stray.IsValid);
        Assert.Equal("Discount value and reason require a discount type.", stray.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Staff_Discount_ValueShape()
    {
        const string message = "A discount requires a positive value with at most two decimal places (a percentage of at most 100).";

        var zero = _staff.Validate(Staff(discountType: OrderDiscountType.Percent, discountValue: 0m, discountReason: "Promo"));
        Assert.False(zero.IsValid);
        Assert.Equal(message, zero.Errors[0].ErrorMessage);

        var over100 = _staff.Validate(Staff(discountType: OrderDiscountType.Percent, discountValue: 101m, discountReason: "Promo"));
        Assert.False(over100.IsValid);
        Assert.Equal(message, over100.Errors[0].ErrorMessage);

        var threeDp = _staff.Validate(Staff(discountType: OrderDiscountType.FixedAmount, discountValue: 10.999m, discountReason: "Promo"));
        Assert.False(threeDp.IsValid);
        Assert.Equal(message, threeDp.Errors[0].ErrorMessage);

        // A fixed amount above 100 is fine — the ≤ 100 leg is percent-only.
        Assert.True(_staff.Validate(Staff(discountType: OrderDiscountType.FixedAmount,
            discountValue: 500m, discountReason: "Promo")).IsValid);
        Assert.True(_staff.Validate(Staff(discountType: OrderDiscountType.Percent,
            discountValue: 100m, discountReason: "Promo")).IsValid);
    }

    [Fact]
    public void Staff_Discount_ReasonRequiredAndCapped()
    {
        const string message = "A discount requires a reason of at most 500 characters.";

        var missing = _staff.Validate(Staff(discountType: OrderDiscountType.Percent, discountValue: 10m));
        Assert.False(missing.IsValid);
        Assert.Equal(message, missing.Errors[0].ErrorMessage);

        var over = _staff.Validate(Staff(discountType: OrderDiscountType.Percent, discountValue: 10m,
            discountReason: new string('r', 501)));
        Assert.False(over.IsValid);
        Assert.Equal(message, over.Errors[0].ErrorMessage);
    }

    // --- Public plane --------------------------------------------------------

    private static PublicOrderRequest Public(
        IReadOnlyList<OrderLineRequest>? lines = null, decimal? expectedTotal = 500m)
        => new(lines ?? Lines(1), "Guest Customer", "03007654321", OrderType.Takeaway,
            "key-test-key-test", expectedTotal);

    [Fact]
    public void Public_Valid_Passes()
        => Assert.True(_public.Validate(Public()).IsValid);

    [Fact]
    public void Public_ExpectedTotal_IsRequired_D09()
    {
        // D-09: the total the customer saw is required shape; the funnel's
        // price_changed cross-check then judges it against current prices.
        Assert.False(_public.Validate(Public(expectedTotal: null)).IsValid);
        Assert.False(_public.Validate(Public(expectedTotal: -5m)).IsValid);
        Assert.True(_public.Validate(Public(expectedTotal: 0m)).IsValid);
    }

    [Fact]
    public void Public_LinesAndPhone_StillApply()
    {
        var empty = _public.Validate(Public(lines: Array.Empty<OrderLineRequest>()));
        Assert.False(empty.IsValid);
        Assert.Equal("An order needs at least one line.", empty.Errors[0].ErrorMessage);

        var phone = _public.Validate(new PublicOrderRequest(Lines(1), "Guest", "12345",
            OrderType.Takeaway, "key-test-key-test"));
        Assert.False(phone.IsValid);
        Assert.Equal("A valid Pakistani mobile number is required.", phone.Errors[0].ErrorMessage);
    }

    // --- Session plane ---------------------------------------------------------

    private static CreateSessionOrderRequest Session(
        IReadOnlyList<OrderLineRequest>? lines = null, string key = "key-test-key-test",
        OrderDiscountType discountType = OrderDiscountType.None, decimal? discountValue = null,
        string? discountReason = null)
        => new(lines ?? Lines(1), key, null, null, null, discountType, discountValue, discountReason);

    [Fact]
    public void Session_Valid_Passes_WithoutNameOrPhone()
        // Name/phone default from the session row — no request rules for
        // them; the funnel validates the defaulted values.
        => Assert.True(_session.Validate(Session()).IsValid);

    [Fact]
    public void Session_LinesKeyAndDiscountShape_Apply()
    {
        var empty = _session.Validate(Session(lines: Array.Empty<OrderLineRequest>()));
        Assert.False(empty.IsValid);
        Assert.Equal("An order needs at least one line.", empty.Errors[0].ErrorMessage);

        var key = _session.Validate(Session(key: ""));
        Assert.False(key.IsValid);
        Assert.Equal("An idempotency key of 16 to 120 characters is required.", key.Errors[0].ErrorMessage);

        var discount = _session.Validate(Session(discountType: OrderDiscountType.Percent, discountValue: 10m));
        Assert.False(discount.IsValid);
        Assert.Equal("A discount requires a reason of at most 500 characters.", discount.Errors[0].ErrorMessage);
    }

    // --- Dine-in QR plane ------------------------------------------------------

    [Fact]
    public void DineIn_Valid_Passes_AndTokenHasNoShapeRule()
    {
        Assert.True(_dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1), "Guest", "03001234567", "key-test-key-test", ExpectedTotal: 500m)).IsValid);
        // The token is the plane's credential, resolved oracle-free — even
        // a blank one is not a validator failure (it collapses to
        // orders.not_found in the service, never a per-field message).
        Assert.True(_dineIn.Validate(new PublicDineInOrderRequest(
            "", Lines(1), "Guest", "03001234567", "key-test-key-test", ExpectedTotal: 500m)).IsValid);
        // E-02: guest identity optional — neither, name-only and
        // phone-only all pass; supplied-but-invalid still refuses
        // (DineIn_ShapeRules_Apply pins the bad phone).
        Assert.True(_dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1), null, null, "key-test-key-test", ExpectedTotal: 500m)).IsValid);
        Assert.True(_dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1), "Guest", null, "key-test-key-test", ExpectedTotal: 500m)).IsValid);
        Assert.True(_dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1), null, "03001234567", "key-test-key-test", ExpectedTotal: 500m)).IsValid);
    }

    [Fact]
    public void DineIn_ShapeRules_Apply()
    {
        var phone = _dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1), "Guest", "12345", "key-test-key-test"));
        Assert.False(phone.IsValid);
        Assert.Equal("A valid Pakistani mobile number is required.", phone.Errors[0].ErrorMessage);

        var qty = _dineIn.Validate(new PublicDineInOrderRequest(
            "token", Lines(1, 1001), "Guest", "03001234567", "key-test-key-test"));
        Assert.False(qty.IsValid);
        Assert.Equal("A line quantity may not exceed 1000.", qty.Errors[0].ErrorMessage);
    }

    // --- Order-type allow-list (public-ordering program, audit S4) -----------

    [Theory]
    [InlineData(OrderType.Takeaway)]
    [InlineData(OrderType.Delivery)]
    public void Public_TakeawayAndDelivery_Pass(OrderType type)
        => Assert.True(_public.Validate(new PublicOrderRequest(Lines(1), "Guest Customer",
            "03007654321", type, "key-test-key-test",
            DeliveryAddress: type == OrderType.Delivery ? "House 1, Lahore" : null,
            ExpectedTotal: 500m)).IsValid);

    [Theory]
    [InlineData(OrderType.WalkIn)]
    [InlineData(OrderType.DineIn)]
    [InlineData((OrderType)99)]
    [InlineData((OrderType)(-1))]
    public void Public_WalkInDineInAndUndefined_Refused(OrderType type)
    {
        // The anonymous plane mints takeaway/delivery only: WalkIn is a
        // staff counter sale, DineIn lives on the QR session plane, and
        // an undefined numeric value must never persist.
        var result = _public.Validate(new PublicOrderRequest(Lines(1), "Guest Customer",
            "03007654321", type, "key-test-key-test", ExpectedTotal: 500m));
        Assert.False(result.IsValid);
        Assert.Equal("A public order must be a takeaway or delivery order.",
            result.Errors[0].ErrorMessage);
    }

    [Theory]
    [InlineData(OrderType.Takeaway)]
    [InlineData(OrderType.WalkIn)]
    [InlineData(OrderType.Delivery)]
    [InlineData(OrderType.DineIn)]
    public void Staff_DefinedOrderTypes_PassShape(OrderType type)
        // DineIn passes SHAPE here — its refusal on the staff plane is
        // the service's session-link rule, not request validation.
        => Assert.True(_staff.Validate(Staff(type: type,
            deliveryAddress: type == OrderType.Delivery ? "House 1, Lahore" : null)).IsValid);

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    public void Staff_UndefinedOrderType_Refused(int type)
    {
        var result = _staff.Validate(Staff(type: (OrderType)type));
        Assert.False(result.IsValid);
        Assert.Equal("An order type must be a defined order type.",
            result.Errors[0].ErrorMessage);
    }
}
