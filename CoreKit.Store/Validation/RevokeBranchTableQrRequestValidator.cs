using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a table-QR revocation request. Deliberately
/// rule-free, by the ST-08 oracle-free design: the request carries only an
/// optional operator Reason, which StoreService.RevokeTableQrAsync never
/// shape-checks — the reason is cleaned by CleanReason (truncated at 500
/// characters) onto the AUDIT row only, and the QR row's RevocationReason
/// stays the closed server value "revoked". A validator must never
/// introduce a distinguishable per-field QR failure here, so there is no
/// rule to lift. The validator exists so the operation executes through the
/// same service-boundary validation point as every other Store operation.
/// </summary>
public sealed class RevokeBranchTableQrRequestValidator : AbstractValidator<RevokeBranchTableQrRequest>
{
    public RevokeBranchTableQrRequestValidator()
    {
    }
}
