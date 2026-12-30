using Xunit;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Validation;

namespace CoreKit.Subscription.Tests.Validation;

// Validator unit tests for the payment request shapes (FluentValidation Stage 4).
// The limits asserted here are the ones lifted verbatim from
// SubscriptionPaymentOperations (method 40, reference 120, idempotency key 120,
// amount positive) and SubscriptionPaymentInstructionOperations (account title
// 160, account number 64) — never invented.
public sealed class PaymentRequestValidatorTests
{
    private readonly SubmitManualPaymentRequestValidator _submit = new();
    private readonly RecordCashPaymentRequestValidator _cash = new();
    private readonly UpsertPaymentInstructionRequestValidator _instruction = new();

    private static SubmitManualPaymentRequest ValidSubmit() => new(
        Guid.NewGuid(), "BankTransfer", "REF-123", DateTime.UtcNow, 1500m, null, "key-123",
        SenderName: "Test Sender", SenderMobile: "03001234567");

    private static UpsertPaymentInstructionRequest ValidInstruction() => new(
        "BankTransfer", "Waqas Ahmed", "PK36TEST0000000000000000", null);

    [Fact]
    public void Submit_Valid_Passes()
        => Assert.True(_submit.Validate(ValidSubmit()).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Submit_MethodMissing_FailsWithCompoundMessage(string method)
    {
        var result = _submit.Validate(ValidSubmit() with { Method = method });
        Assert.False(result.IsValid);
        Assert.Equal("Method, payment reference, idempotency key and a positive amount are required.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Submit_MethodLengthBoundary_40Passes_41Fails()
    {
        Assert.True(_submit.Validate(ValidSubmit() with { Method = new string('M', 40) }).IsValid);
        Assert.False(_submit.Validate(ValidSubmit() with { Method = new string('M', 41) }).IsValid);
    }

    [Fact]
    public void Submit_ReferenceLengthBoundary_120Passes_121Fails()
    {
        Assert.True(_submit.Validate(ValidSubmit() with { Reference = new string('R', 120) }).IsValid);
        var over = _submit.Validate(ValidSubmit() with { Reference = new string('R', 121) });
        Assert.False(over.IsValid);
        Assert.Equal("Method, payment reference, idempotency key and a positive amount are required.",
            over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Submit_ReferenceMissing_Fails()
        => Assert.False(_submit.Validate(ValidSubmit() with { Reference = "" }).IsValid);

    [Fact]
    public void Submit_IdempotencyKeyLengthBoundary_120Passes_121Fails()
    {
        Assert.True(_submit.Validate(ValidSubmit() with { IdempotencyKey = new string('K', 120) }).IsValid);
        Assert.False(_submit.Validate(ValidSubmit() with { IdempotencyKey = new string('K', 121) }).IsValid);
    }

    [Fact]
    public void Submit_IdempotencyKeyMissing_Fails()
        => Assert.False(_submit.Validate(ValidSubmit() with { IdempotencyKey = " " }).IsValid);

    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    public void Submit_AmountNotPositive_Fails(decimal amount)
    {
        var result = _submit.Validate(ValidSubmit() with { Amount = amount });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage
            == "Method, payment reference, idempotency key and a positive amount are required.");
    }

    [Fact]
    public void Submit_SmallestPositiveAmount_Passes()
        => Assert.True(_submit.Validate(ValidSubmit() with { Amount = 0.01m }).IsValid);

    [Fact]
    public void Submit_EmptyInvoiceId_Fails()
    {
        var result = _submit.Validate(ValidSubmit() with { InvoiceId = Guid.Empty });
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Invoice id is required.");
    }

    [Fact]
    public void Cash_Valid_Passes()
        => Assert.True(_cash.Validate(new RecordCashPaymentRequest(Guid.NewGuid(), 500m)).IsValid);

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void Cash_AmountNotPositive_Fails(decimal amount)
    {
        var result = _cash.Validate(new RecordCashPaymentRequest(Guid.NewGuid(), amount));
        Assert.False(result.IsValid);
        Assert.Equal("A positive amount is required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Cash_EmptyInvoiceId_Fails()
        => Assert.False(_cash.Validate(new RecordCashPaymentRequest(Guid.Empty, 500m)).IsValid);

    [Fact]
    public void Instruction_Valid_Passes()
        => Assert.True(_instruction.Validate(ValidInstruction()).IsValid);

    [Fact]
    public void Instruction_TitleLengthBoundary_160Passes_161Fails()
    {
        Assert.True(_instruction.Validate(ValidInstruction() with { AccountTitle = new string('T', 160) }).IsValid);
        var over = _instruction.Validate(ValidInstruction() with { AccountTitle = new string('T', 161) });
        Assert.False(over.IsValid);
        Assert.Equal("An account title (up to 160 characters) and an account number (up to 64 characters) are required.",
            over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Instruction_NumberLengthBoundary_64Passes_65Fails()
    {
        Assert.True(_instruction.Validate(ValidInstruction() with { AccountNumber = new string('9', 64) }).IsValid);
        Assert.False(_instruction.Validate(ValidInstruction() with { AccountNumber = new string('9', 65) }).IsValid);
    }

    [Theory]
    [InlineData("", "12345")]
    [InlineData("Title", " ")]
    public void Instruction_TitleOrNumberMissing_Fails(string title, string number)
    {
        var result = _instruction.Validate(ValidInstruction() with { AccountTitle = title, AccountNumber = number });
        Assert.False(result.IsValid);
        Assert.Equal("An account title (up to 160 characters) and an account number (up to 64 characters) are required.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Instruction_CashBlankTitleAndNumber_Passes()
        => Assert.True(_instruction.Validate(new UpsertPaymentInstructionRequest("Cash", "", "", "Pay at office.")).IsValid);

    [Fact]
    public void Instruction_CashOverLength_Fails()
    {
        Assert.False(_instruction.Validate(new UpsertPaymentInstructionRequest("Cash", new string('T', 161), "", null)).IsValid);
        Assert.False(_instruction.Validate(new UpsertPaymentInstructionRequest("Cash", "", new string('9', 65), null)).IsValid);
    }

    [Fact]
    public void Verify_AnyReason_Passes_ShapeIsRuleFreeByDesign()
        => Assert.True(new VerifyManualPaymentRequestValidator().Validate(
            new VerifyManualPaymentRequest(new string('r', 5000))).IsValid);
}
