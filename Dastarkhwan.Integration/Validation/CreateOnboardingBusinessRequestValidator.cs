using CoreKit.Tenant.Services;
using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// Validates the shape of Integration's own onboarding request. The name
/// rules are lifted verbatim from <see cref="TenantValidation"/> (the same
/// source Tenant's CreateTenantRequestValidator lifts): the onboarding
/// service forwards the name into a CreateTenantRequest, so the identical
/// check now also runs at Integration's own boundary, in
/// OnboardingBusinessService, after its authentication preconditions and
/// before the tenant is ensured. Failure returns the identical result the
/// Tenant path produced until now (Tenant's "validation.failed" code, 400,
/// first message), rendered by the endpoint through the same
/// CanonicalProblem call. Tenant's own re-check inside
/// CreateTenantCoreInternal is retained — it also guards the platform
/// CreateAsync entry, and this validator does not replace it. Whether the
/// caller already owns a business (the idempotent return) and every other
/// orchestration rule stay in the service.
/// </summary>
public sealed class CreateOnboardingBusinessRequestValidator : AbstractValidator<CreateOnboardingBusinessRequest>
{
    public CreateOnboardingBusinessRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrEmpty(name?.Trim()))
            .WithMessage("A tenant name is required.")
            .Must(name => (name?.Trim().Length ?? 0) <= TenantValidation.MaxNameLength)
            .WithMessage($"The tenant name is too long (max {TenantValidation.MaxNameLength} characters).");
    }
}
