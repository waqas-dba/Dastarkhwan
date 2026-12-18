using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch session-settings update. The rule is
/// lifted verbatim from StoreService.UpdateBranchSessionSettingsAsync: the
/// table-session lifetime must be a whole number of hours between 1 and 24 (Q-06 sitting-scale cap; a printed QR must not
/// stay useful against one sitting for days),
/// under the service's message.
/// </summary>
public sealed class UpdateBranchSessionSettingsRequestValidator : AbstractValidator<UpdateBranchSessionSettingsRequest>
{
    public UpdateBranchSessionSettingsRequestValidator()
    {
        RuleFor(request => request.TableSessionLifetimeHours)
            .Must(hours => hours is >= 1 and <= 24)
            .WithMessage("The table-session lifetime must be between 1 and 24 hours.");
    }
}
