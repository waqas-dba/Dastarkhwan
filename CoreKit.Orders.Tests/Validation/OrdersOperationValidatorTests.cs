using Xunit;
using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Validation;

namespace CoreKit.Orders.Tests.Validation;

// Validator unit tests for the non-placement Orders operations
// (FluentValidation Stage 4): sessions, transitions, fulfillment,
// payments/refunds (including the Amount property name the service uses to
// preserve the dedicated orders.invalid_amount code), customers, the
// public cancel, and the platform erasure — plus the deliberately
// rule-free validators, which must accept everything.
public sealed class OrdersOperationValidatorTests
{
    // --- Table sessions --------------------------------------------------------

    private readonly OpenTableSessionRequestValidator _openSession = new();
    private readonly CancelTableSessionRequestValidator _cancelSession = new();
    private readonly CloseTableSessionRequestValidator _closeSession = new();

    [Fact]
    public void OpenSession_AbsentPhoneAndName_Pass()
        => Assert.True(_openSession.Validate(new OpenTableSessionRequest(
            Guid.NewGuid(), Guid.NewGuid())).IsValid);

    [Fact]
    public void OpenSession_SuppliedPhoneMustNormalize_NameMustFit()
    {
        Assert.True(_openSession.Validate(new OpenTableSessionRequest(
            Guid.NewGuid(), Guid.NewGuid(), null, "Party of four", "03001234567")).IsValid);

        var phone = _openSession.Validate(new OpenTableSessionRequest(
            Guid.NewGuid(), Guid.NewGuid(), null, null, "12345"));
        Assert.False(phone.IsValid);
        Assert.Equal("A valid Pakistani mobile number is required.", phone.Errors[0].ErrorMessage);

        var name = _openSession.Validate(new OpenTableSessionRequest(
            Guid.NewGuid(), Guid.NewGuid(), null, new string('a', 161), null));
        Assert.False(name.IsValid);
        Assert.Equal("A customer name is required.", name.Errors[0].ErrorMessage);
    }

    [Fact]
    public void CancelSession_ReasonRequiredAndCapped()
    {
        const string message = "A cancellation reason of at most 500 characters is required.";

        var blank = _cancelSession.Validate(new CancelTableSessionRequest(" "));
        Assert.False(blank.IsValid);
        Assert.Equal(message, blank.Errors[0].ErrorMessage);

        var over = _cancelSession.Validate(new CancelTableSessionRequest(new string('r', 501)));
        Assert.False(over.IsValid);
        Assert.Equal(message, over.Errors[0].ErrorMessage);

        Assert.True(_cancelSession.Validate(new CancelTableSessionRequest("Party left")).IsValid);
    }

    [Fact]
    public void CloseSession_RuleFree_AcceptsEverything()
    {
        Assert.True(_closeSession.Validate(new CloseTableSessionRequest()).IsValid);
        Assert.True(_closeSession.Validate(new CloseTableSessionRequest(Guid.NewGuid())).IsValid);
    }

    // --- Transitions and fulfillment --------------------------------------------

    private readonly OrderTransitionRequestValidator _transition = new();
    private readonly AdvanceFulfillmentRequestValidator _fulfillment = new();

    [Fact]
    public void Transition_ReasonLengthOnly()
    {
        // No reason is shape-valid: whether one is REQUIRED depends on the
        // (from, to) pair in the service's transition table.
        Assert.True(_transition.Validate(new OrderTransitionRequest(OrderStatus.Confirmed)).IsValid);
        Assert.True(_transition.Validate(new OrderTransitionRequest(
            OrderStatus.Cancelled, new string('r', 500))).IsValid);

        var over = _transition.Validate(new OrderTransitionRequest(
            OrderStatus.Cancelled, new string('r', 501)));
        Assert.False(over.IsValid);
        Assert.Equal("The reason exceeds its maximum length of 500 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Fulfillment_ReasonLengthOnly()
    {
        Assert.True(_fulfillment.Validate(new AdvanceFulfillmentRequest((FulfillmentStatus)(int)DeliveryStatus.Dispatched)).IsValid);

        var over = _fulfillment.Validate(new AdvanceFulfillmentRequest(
            (FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed, null, new string('r', 501)));
        Assert.False(over.IsValid);
        Assert.Equal("The reason exceeds its maximum length of 500 characters.", over.Errors[0].ErrorMessage);
    }

    // --- Payments and refunds -----------------------------------------------------

    private readonly RecordOrderPaymentRequestValidator _payment = new();
    private readonly RefundOrderPaymentRequestValidator _refund = new();

    [Fact]
    public void Payment_Valid_Passes()
        => Assert.True(_payment.Validate(new RecordOrderPaymentRequest(
            250m, OrderPaymentMethod.Cash, "key-1")).IsValid);

    [Fact]
    public void Payment_KeyFailure_CarriesKeyPropertyName()
    {
        var result = _payment.Validate(new RecordOrderPaymentRequest(250m, OrderPaymentMethod.Cash, ""));
        Assert.False(result.IsValid);
        Assert.Equal(nameof(RecordOrderPaymentRequest.IdempotencyKey), result.Errors[0].PropertyName);
        Assert.Equal("An idempotency key of at most 120 characters is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Payment_ReferenceCap()
    {
        var result = _payment.Validate(new RecordOrderPaymentRequest(
            250m, OrderPaymentMethod.BankTransferManual, "key-1", new string('r', 121)));
        Assert.False(result.IsValid);
        Assert.Equal("The payment reference exceeds its maximum length of 120 characters.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Payment_AmountFailures_CarryAmountPropertyName()
    {
        // The service maps an Amount failure to orders.invalid_amount and
        // every other failure to orders.validation — the property name is
        // the mechanism, so it is pinned here.
        var zero = _payment.Validate(new RecordOrderPaymentRequest(0m, OrderPaymentMethod.Cash, "key-1"));
        Assert.False(zero.IsValid);
        Assert.Equal(nameof(RecordOrderPaymentRequest.Amount), zero.Errors[0].PropertyName);
        Assert.Equal("The amount must be greater than zero.", zero.Errors[0].ErrorMessage);

        var negative = _payment.Validate(new RecordOrderPaymentRequest(-5m, OrderPaymentMethod.Cash, "key-1"));
        Assert.False(negative.IsValid);
        Assert.Equal("The amount must be between zero and the supported maximum.", negative.Errors[0].ErrorMessage);

        var threeDp = _payment.Validate(new RecordOrderPaymentRequest(10.999m, OrderPaymentMethod.Cash, "key-1"));
        Assert.False(threeDp.IsValid);
        Assert.Equal("The amount must have at most two decimal places.", threeDp.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Refund_MirrorsPayment_WithRefundReferenceWording()
    {
        Assert.True(_refund.Validate(new RefundOrderPaymentRequest(
            250m, OrderPaymentMethod.Cash, "key-1")).IsValid);

        var reference = _refund.Validate(new RefundOrderPaymentRequest(
            250m, OrderPaymentMethod.Cash, "key-1", new string('r', 121)));
        Assert.False(reference.IsValid);
        Assert.Equal("The refund reference exceeds its maximum length of 120 characters.", reference.Errors[0].ErrorMessage);

        var zero = _refund.Validate(new RefundOrderPaymentRequest(0m, OrderPaymentMethod.Cash, "key-1"));
        Assert.False(zero.IsValid);
        Assert.Equal(nameof(RefundOrderPaymentRequest.Amount), zero.Errors[0].PropertyName);
        Assert.Equal("The amount must be greater than zero.", zero.Errors[0].ErrorMessage);
    }

    // --- Customers ------------------------------------------------------------------

    private readonly UpdateCustomerRequestValidator _updateCustomer = new();
    private readonly SaveCustomerAddressRequestValidator _saveAddress = new();

    [Fact]
    public void UpdateCustomer_NullClears_AndCapsApply()
    {
        Assert.True(_updateCustomer.Validate(new UpdateCustomerRequest(null, null)).IsValid);
        Assert.True(_updateCustomer.Validate(new UpdateCustomerRequest(
            new string('n', 1000), new string('p', 1000))).IsValid);

        var over = _updateCustomer.Validate(new UpdateCustomerRequest(new string('n', 1001), null));
        Assert.False(over.IsValid);
        Assert.Equal("Notes and preferences must each be at most 1000 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void SaveAddress_RequiredAndCaps_InServiceOrder()
    {
        var blank = _saveAddress.Validate(new SaveCustomerAddressRequest(" "));
        Assert.False(blank.IsValid);
        Assert.Equal("An address is required.", blank.Errors[0].ErrorMessage);

        var over = _saveAddress.Validate(new SaveCustomerAddressRequest(new string('a', 1001)));
        Assert.False(over.IsValid);
        Assert.Equal("The address must be at most 1000 characters.", over.Errors[0].ErrorMessage);

        var instructions = _saveAddress.Validate(new SaveCustomerAddressRequest(
            "House 1", new string('i', 1001)));
        Assert.False(instructions.IsValid);
        Assert.Equal("The delivery instructions must be at most 1000 characters.", instructions.Errors[0].ErrorMessage);

        Assert.True(_saveAddress.Validate(new SaveCustomerAddressRequest("House 1", "Ring twice", true)).IsValid);
    }

    // --- Public cancel ------------------------------------------------------------------

    private readonly PublicOrderCancelRequestValidator _publicCancel = new();

    [Fact]
    public void PublicCancel_PhoneHasNoRule_ReasonLengthOnly()
    {
        // The phone is half of the lookup credential: any value passes
        // shape validation, so a mismatch keeps answering the one
        // identical orders.not_found from the service lookup.
        Assert.True(_publicCancel.Validate(new PublicOrderCancelRequest("not-a-phone")).IsValid);

        var over = _publicCancel.Validate(new PublicOrderCancelRequest(
            "03001234567", new string('r', 501)));
        Assert.False(over.IsValid);
        Assert.Equal("The reason exceeds its maximum length of 500 characters.", over.Errors[0].ErrorMessage);
    }

    // --- Erasure ---------------------------------------------------------------------------

    private readonly EraseTenantCustomerDataRequestValidator _erasure = new();

    [Fact]
    public void Erasure_TenantNamedConfirmationAndReasonRequired()
    {
        var tenant = _erasure.Validate(new EraseTenantCustomerDataRequest(Guid.Empty, true));
        Assert.False(tenant.IsValid);
        Assert.Equal("A tenant must be named for the erasure.", tenant.Errors[0].ErrorMessage);

        var confirm = _erasure.Validate(new EraseTenantCustomerDataRequest(Guid.NewGuid(), false));
        Assert.False(confirm.IsValid);
        Assert.Equal("Data erasure is irreversible; the request must confirm that explicitly.", confirm.Errors[0].ErrorMessage);

        var reason = _erasure.Validate(new EraseTenantCustomerDataRequest(Guid.NewGuid(), true));
        Assert.False(reason.IsValid);
        Assert.Equal("A reason is required for data erasure.", reason.Errors[0].ErrorMessage);

        Assert.True(_erasure.Validate(new EraseTenantCustomerDataRequest(
            Guid.NewGuid(), true, "Owner request")).IsValid);
    }

    // --- Rule-free inventory ------------------------------------------------------------------

    [Fact]
    public void RuleFreeValidators_AcceptEverything()
    {
        Assert.True(new AssignSessionWaiterRequestValidator().Validate(
            new AssignSessionWaiterRequest(null)).IsValid);
        Assert.True(new PublicOrderStatusRequestValidator().Validate(
            new PublicOrderStatusRequest("")).IsValid);
        Assert.True(new PublicOrderReceiptRequestValidator().Validate(
            new PublicOrderReceiptRequest("")).IsValid);
        Assert.True(new PublicTableBillRequestValidator().Validate(
            new PublicTableBillRequest("")).IsValid);
    }
}
