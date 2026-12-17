using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design — covered via translation. The Integration endpoint
/// translates this body DTO to the phone + access-token arguments of
/// IOrderPublicService.GetPublicOrderStatusAsync, so no service entry point
/// ever receives the DTO itself. Its fields are the lookup credential
/// (order number + phone + per-order access token, S-01): the service
/// normalizes/verifies them inside
/// FindPublicOrderAsync, where EVERY failure — blank, un-normalizable,
/// non-matching — answers the one identical orders.not_found (audit S-5,
/// oracle-free). Any executed shape rule here would manufacture a
/// distinguishable failure the surface deliberately does not have. This
/// validator exists so the request type is covered by the module's
/// validator inventory; it is deliberately NOT executed.
/// </summary>
public sealed class PublicOrderStatusRequestValidator : AbstractValidator<PublicOrderStatusRequest>
{
    public PublicOrderStatusRequestValidator()
    {
        // No rules — see the class summary.
    }
}
