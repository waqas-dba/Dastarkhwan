using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch-creation request. Rules lifted verbatim
/// from StoreService.CreateBranchAsync, in the order the service checks them:
/// the cleaned name required, at most 160; an EXPLICIT code must normalize
/// to a 3–80 character slug (StoreService.NormalizeSlug) — no code supplied
/// always passes, because OB-11 derivation from the name (truncate /
/// fallback / suffix) never fails; the contact phone plausible and the
/// WhatsApp copy (when supplied) a Pakistani mobile normalizable to +92…
/// (StoreService.ValidateBranchContacts, delegated); an asserted address
/// valid (StoreBranchAddressDtoValidator); the location marker valid
/// (StoreService.ValidateLocation, delegated — both coordinates or neither,
/// latitude −90..90, longitude −180..180, never (0,0)); the timezone a
/// recognized IANA id (StoreService.NormalizeBranchTimezone). What stays in
/// the service: the reserved-code check (its own code
/// store.branch_code_reserved), code uniqueness, and the branch-count
/// entitlement limit (StoreEntitlementGate — a subscription business rule).
/// </summary>
public sealed class CreateBranchRequestValidator : AbstractValidator<CreateBranchRequest>
{
    public CreateBranchRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("A branch name of at most 160 characters is required.");

        RuleFor(request => request.Code)
            .Must(code => string.IsNullOrWhiteSpace(code) || StoreService.NormalizeSlug(code) is not null)
            .WithMessage("The branch code must be 3-80 characters of letters, digits and hyphens.");

        RuleFor(request => request)
            .Must(request => StoreService.ValidateBranchContacts(request.Phone, request.WhatsAppNumber, request.Email) is null)
            .WithMessage((request, _) => StoreService.ValidateBranchContacts(request.Phone, request.WhatsAppNumber, request.Email) ?? string.Empty);

        When(request => request.Address is not null, () =>
        {
            RuleFor(request => request.Address!)
                .SetValidator(new StoreBranchAddressDtoValidator());
        });

        RuleFor(request => request)
            .Must(request => StoreService.ValidateLocation(request.Latitude, request.Longitude) is null)
            .WithMessage((request, _) => StoreService.ValidateLocation(request.Latitude, request.Longitude) ?? string.Empty);

        RuleFor(request => request.Timezone)
            .Must(timezone => StoreService.NormalizeBranchTimezone(timezone) is not null)
            .WithMessage("The branch timezone is not a recognized IANA timezone.");
    }
}
