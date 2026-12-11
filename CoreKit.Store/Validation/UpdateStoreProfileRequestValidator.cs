using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store-profile replace. Every rule is lifted
/// verbatim from StoreService.ValidateProfile (the helper this validator
/// delegates to, so messages and order can never diverge): name required, at
/// most 160; short description at most 300; full description at most 2000;
/// phone a plausible contact number, WhatsApp (when supplied) a Pakistani
/// mobile normalizable to +92…; email plausible; website an
/// absolute http/https URL; currency a three-letter code in the supported
/// set; locale in the supported set. The business-type invariant (an Active
/// or Suspended store may not clear its type) depends on the persisted row
/// and stays in the service.
/// </summary>
public sealed class UpdateStoreProfileRequestValidator : AbstractValidator<UpdateStoreProfileRequest>
{
    public UpdateStoreProfileRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateProfile(request) is null)
            .WithMessage((request, _) => StoreService.ValidateProfile(request) ?? string.Empty);
    }
}
