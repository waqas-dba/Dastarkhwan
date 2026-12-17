using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design — covered via translation, exactly like
/// PublicOrderStatusRequest: the Integration endpoint translates this body
/// DTO to the phone + access-token arguments of
/// IOrderPublicService.GetPublicReceiptAsync, and phone + token are the
/// lookup credential (S-01), normalized/verified inside
/// FindPublicOrderAsync where every failure answers the one identical
/// orders.not_found (audit S-5, oracle-free). No executed shape rule may
/// exist on this surface. This validator exists so the request type is
/// covered by the module's validator inventory; it is deliberately NOT
/// executed.
/// </summary>
public sealed class PublicOrderReceiptRequestValidator : AbstractValidator<PublicOrderReceiptRequest>
{
    public PublicOrderReceiptRequestValidator()
    {
        // No rules — see the class summary.
    }
}
