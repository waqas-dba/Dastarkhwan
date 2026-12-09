using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design. PublicTableBillRequest's one field, the table QR
/// token, is the plane's only credential: it is RESOLVED, never
/// shape-validated, through Store's oracle-free ITableContextResolver in
/// GetPublicTableSessionBillAsync, where every failure — bad token,
/// unknown table, no live session — answers the one identical
/// orders.not_found (audit S-5). A validator message about the token would
/// be a distinguishable per-field failure this surface deliberately does
/// not have (the Store QR discipline). This validator exists so the
/// request type is covered by the module's validator inventory; it is
/// deliberately NOT executed by the service.
/// </summary>
public sealed class PublicTableBillRequestValidator : AbstractValidator<PublicTableBillRequest>
{
    public PublicTableBillRequestValidator()
    {
        // No rules — see the class summary.
    }
}
