using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Shared commission-rate percent shape (BILL-02 §3.5): a percent
/// 0–100 inclusive with at most 4 decimal places — more precision is
/// rejected, never silently rounded. Used by the rate-write validator
/// and both plan validators (the plan leg obeys the same rule).
/// Messages are plain words naming the field and the allowed range.
/// </summary>
public static class CommissionRatePercentRules
{
    public static bool IsValid(decimal ratePercent)
        => ratePercent is >= 0m and <= 100m && decimal.Round(ratePercent, 4) == ratePercent;

    public const string RangeMessage =
        "Commission rate must be a percent between 0 and 100 (for example 3 means 3%).";
    public const string PrecisionMessage =
        "Commission rate can have at most 4 decimal places (for example 2.5 or 0.125).";
}

/// <summary>Shape of a commission rate set/schedule request. Timing
/// rules relative to now (backdating, scheduling state machine) are
/// service rules and stay in CommissionRateService.</summary>
public sealed class SetCommissionRateRequestValidator : AbstractValidator<SetCommissionRateRequest>
{
    public SetCommissionRateRequestValidator()
    {
        RuleFor(request => request.RatePercent)
            .Must(rate => rate is >= 0m and <= 100m)
            .WithMessage(CommissionRatePercentRules.RangeMessage)
            .Must(rate => decimal.Round(rate, 4) == rate)
            .WithMessage(CommissionRatePercentRules.PrecisionMessage);

        // Reason is required on every write — including explicit 0%
        // (BILL-02 §3.1/D5) — and fits the audit/rate column.
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for setting a commission rate (up to 500 characters), so the change can be explained later.");
    }
}

/// <summary>Shape of a commission rate clear request. The reason is
/// validated even when the clear turns out to be an idempotent no-op
/// (BILL-02 §3.3).</summary>
public sealed class ClearCommissionRateRequestValidator : AbstractValidator<ClearCommissionRateRequest>
{
    public ClearCommissionRateRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A reason is required for clearing a commission rate (up to 500 characters), so the change can be explained later.");
    }
}
