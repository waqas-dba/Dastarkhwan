using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// Validates the shape of Integration's own tenant-switch request. The one
/// rule lifts the endpoint's former inline check verbatim — an empty tenant
/// id, under the endpoint's own message ("A valid tenantId is required.") —
/// and the endpoint renders failure through the same CanonicalProblem call
/// (module "tenant", code "tenant.validation", first message) as before.
/// Whether the caller is a member of the target tenant is membership /
/// authorization and stays in Tenant's membership service, never here: a
/// validator must not turn a client-supplied tenant id into trust.
/// </summary>
public sealed class SwitchTenantRequestValidator : AbstractValidator<TenantEndpointExtensions.SwitchTenantRequest>
{
    public SwitchTenantRequestValidator()
    {
        RuleFor(request => request.TenantId)
            .NotEmpty()
            .WithMessage("A valid tenantId is required.");
    }
}
