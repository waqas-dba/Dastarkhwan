using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch print-settings update (printer
/// module MVP). The three toggles are booleans — every combination is
/// legal (a branch may turn both document types off; printing is
/// presentation, never a trading prerequisite). The one shape rule is
/// the receipt footer: at most 120 characters once trimmed, the
/// column's cap, so a footer can never overflow the printed line or
/// the column. Blank is valid — it clears the footer back to the
/// built-in thank-you line in the service.
/// </summary>
public sealed class UpdateBranchPrintSettingsRequestValidator : AbstractValidator<UpdateBranchPrintSettingsRequest>
{
    /// <summary>The receipt footer's character cap (the column length).</summary>
    public const int ReceiptFooterTextMaxLength = 120;

    public UpdateBranchPrintSettingsRequestValidator()
    {
        RuleFor(request => request.ReceiptFooterText)
            .Must(footer => footer is null || footer.Trim().Length <= ReceiptFooterTextMaxLength)
            .WithMessage("The receipt footer must be at most 120 characters.");
    }
}
