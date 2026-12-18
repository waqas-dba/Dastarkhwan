using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates an address-book write (A-01, D-131). Rules lifted verbatim
/// from the ValidateAddressText helper both address operations shared, in
/// its check order: the address text is required; its trimmed length fits
/// 1000 chars (the contract's documented cap); the delivery instructions'
/// trimmed length fits 1000 chars. Executed by AddCustomerAddressAsync and
/// UpdateCustomerAddressAsync at exactly the positions the helper ran
/// (after the customer load and suspended-tenant guard — on the update
/// path also after the address resolution — and before the duplicate-text
/// and concurrency checks). The duplicate-text refusal stays in the
/// service: it reads the customer's loaded address book, a state fact.
/// </summary>
public sealed class SaveCustomerAddressRequestValidator : AbstractValidator<SaveCustomerAddressRequest>
{
    public SaveCustomerAddressRequestValidator()
    {
        RuleFor(request => request.AddressText)
            .Must(text => !string.IsNullOrWhiteSpace(text))
            .WithMessage("An address is required.");

        RuleFor(request => request.AddressText)
            .Must(text => (text?.Trim().Length ?? 0) <= 1000)
            .WithMessage("The address must be at most 1000 characters.");

        RuleFor(request => request.DeliveryInstructions)
            .Must(instructions => (instructions?.Trim().Length ?? 0) <= 1000)
            .WithMessage("The delivery instructions must be at most 1000 characters.");

        // Saved pin (MVP-10): the placement coordinate rule, verbatim —
        // both or neither, latitude in [-90, 90], longitude in
        // [-180, 180], never the (0, 0) placeholder. A pin saved
        // outside that shape would poison every later delivery-area
        // check that trusts it (and a one-sided pin silently kept the
        // old coordinate on the update path).
        RuleFor(request => request)
            .Must(request => !((request.Latitude is null) != (request.Longitude is null)
                || request.Latitude is < -90m or > 90m
                || request.Longitude is < -180m or > 180m
                || (request.Latitude == 0m && request.Longitude == 0m)))
            .WithMessage("The saved pin latitude and longitude must be supplied together, in range, and not both zero.");
    }
}
