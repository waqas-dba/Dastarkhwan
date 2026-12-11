using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch scalar replace. Rules lifted verbatim from
/// StoreService.UpdateBranchAsync, in the order the service checks them: the
/// cleaned name required, at most 160; the contact phone plausible and the
/// WhatsApp copy (when supplied) a Pakistani mobile normalizable to +92…
/// (StoreService.ValidateBranchContacts, delegated — a null contact is valid,
/// it clears the branch's override); the timezone a recognized IANA id
/// (StoreService.NormalizeBranchTimezone).
/// </summary>
public sealed class UpdateBranchRequestValidator : AbstractValidator<UpdateBranchRequest>
{
    public UpdateBranchRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("A branch name of at most 160 characters is required.");

        RuleFor(request => request)
            .Must(request => StoreService.ValidateBranchContacts(request.Phone, request.WhatsAppNumber, request.Email) is null)
            .WithMessage((request, _) => StoreService.ValidateBranchContacts(request.Phone, request.WhatsAppNumber, request.Email) ?? string.Empty);

        RuleFor(request => request.Timezone)
            .Must(timezone => StoreService.NormalizeBranchTimezone(timezone) is not null)
            .WithMessage("The branch timezone is not a recognized IANA timezone.");
    }
}
