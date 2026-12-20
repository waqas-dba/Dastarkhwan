using CoreKit.Printing.Contracts;
using FluentValidation;

namespace CoreKit.Printing.Validation;

/// <summary>
/// Validates the shape of a branch print-settings update (moved from
/// Store with the D-173 extraction, rule unchanged). The three
/// toggles are booleans — every combination is legal (a branch may
/// turn both document types off; printing is presentation, never a
/// trading prerequisite). The one shape rule is the receipt footer:
/// at most 120 characters once trimmed, the column's cap. Blank is
/// valid — it clears the footer back to the built-in thank-you line
/// in the service.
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
