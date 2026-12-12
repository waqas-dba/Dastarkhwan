using CoreKit.Payments.Contracts;
using FluentValidation;

namespace CoreKit.Payments.Validation;

public sealed class CollectCodRequestValidator : AbstractValidator<CollectCodRequest>
{
    public CollectCodRequestValidator()
    {
        // >= 0: a zero-total order collects 0 (review H-3); the service
        // still refuses any amount that is not the exact outstanding.
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(0m)
            .WithMessage("The collected amount cannot be negative.");
        RuleFor(x => x.Amount).Must(a => decimal.Round(a, 2) == a)
            .WithMessage("The collected amount must have at most two decimal places.");
        RuleFor(x => x.IdempotencyKey).NotEmpty().MaximumLength(120)
            .WithMessage("An idempotency key is required (at most 120 characters).");
        RuleFor(x => x.Reference).MaximumLength(120);
    }
}

public sealed class FailCodRequestValidator : AbstractValidator<FailCodRequest>
{
    public FailCodRequestValidator()
    {
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(500)
            .WithMessage("A failure reason is required (at most 500 characters).");
    }
}
