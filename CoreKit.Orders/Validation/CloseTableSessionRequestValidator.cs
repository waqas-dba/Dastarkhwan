using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design. CloseTableSessionRequest carries a single optional
/// field — ExpectedConcurrencyStamp, where null means no optimistic check —
/// and the service has never had a shape rule for it: the stamp comparison,
/// the session-state gate and the settled-orders close rule are business
/// state evaluated against the loaded session in CloseTableSessionAsync.
/// This validator exists so the request type is covered by the module's
/// validator inventory; it is deliberately NOT executed by the service (the
/// ConfirmCatalogImportRequestValidator precedent).
/// </summary>
public sealed class CloseTableSessionRequestValidator : AbstractValidator<CloseTableSessionRequest>
{
    public CloseTableSessionRequestValidator()
    {
        // No rules — see the class summary.
    }
}
