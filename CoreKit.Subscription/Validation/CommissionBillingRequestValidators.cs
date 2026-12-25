using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>BILL-04 request shapes. State rules (preconditions,
/// exception state, flag) are service rules and stay in the
/// commission services; these validators pin only shape: mode
/// vocabulary, required reason/key, override-rate precision.</summary>
public sealed class EnableCommissionRequestValidator : AbstractValidator<EnableCommissionRequest>
{
    public EnableCommissionRequestValidator()
    {
        RuleFor(request => request.Mode)
            .Must(mode => mode is CommissionEnablementModes.Shadow or CommissionEnablementModes.Live)
            .WithMessage("Commission mode must be Shadow or Live.");
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for enabling commission (up to 500 characters), so the change can be explained later.");
    }
}

public sealed class DisableCommissionRequestValidator : AbstractValidator<DisableCommissionRequest>
{
    public DisableCommissionRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for disabling commission (up to 500 characters), so the change can be explained later.");
    }
}

public sealed class RecoverCommissionExceptionRequestValidator
    : AbstractValidator<RecoverCommissionExceptionRequest>
{
    public RecoverCommissionExceptionRequestValidator()
    {
        RuleFor(request => request.IdempotencyKey)
            .Must(key => !string.IsNullOrWhiteSpace(key) && key.Trim().Length <= 120)
            .WithMessage("An idempotency key is required for recovering a commission exception (up to 120 characters).");
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for recovering a commission exception (up to 500 characters), so the charge can be explained later.");
        RuleFor(request => request.RatePercent!.Value)
            .Must(rate => rate is >= 0m and <= 100m)
            .WithMessage(CommissionRatePercentRules.RangeMessage)
            .Must(rate => decimal.Round(rate, 4) == rate)
            .WithMessage(CommissionRatePercentRules.PrecisionMessage)
            .When(request => request.RatePercent is not null);
    }
}

public sealed class WaiveCommissionExceptionRequestValidator
    : AbstractValidator<WaiveCommissionExceptionRequest>
{
    public WaiveCommissionExceptionRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for waiving a commission exception (up to 500 characters), so the decision can be explained later.");
    }
}

/// <summary>BILL-05 manual adjustment shape (§6.3): manual kinds
/// only (a refund reversal is a system fact, never an operator
/// payload), positive amount at most 2dp within the numeric(18,2)
/// storage bound (no invented business cap), required reason and
/// idempotency key. State rules (Live interval, accrual/branch
/// ownership, replay) stay in CommissionAdjustmentService.</summary>
public sealed class CreateCommissionAdjustmentRequestValidator
    : AbstractValidator<CreateCommissionAdjustmentRequest>
{
    public CreateCommissionAdjustmentRequestValidator()
    {
        RuleFor(request => request.Kind)
            .Must(kind => kind?.Trim() is CommissionAdjustmentKinds.ManualCredit
                or CommissionAdjustmentKinds.ManualDebit)
            .WithMessage("Adjustment kind must be ManualCredit or ManualDebit. Refund reversals are recorded automatically when a refund is given.");
        RuleFor(request => request.Amount)
            .Must(amount => amount > 0m && amount <= 9999999999999999.99m)
            .WithMessage("Adjustment amount must be more than Rs 0.")
            .Must(amount => decimal.Round(amount, 2) == amount)
            .WithMessage("Adjustment amount can have at most 2 decimal places (paisa).");
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for a manual commission adjustment (up to 500 characters), so the correction can be explained later.");
        RuleFor(request => request.IdempotencyKey)
            .Must(key => !string.IsNullOrWhiteSpace(key) && key.Trim().Length <= 120)
            .WithMessage("An idempotency key is required for a manual commission adjustment (up to 120 characters).");
    }
}
