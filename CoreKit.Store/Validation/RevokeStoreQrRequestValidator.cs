using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store/branch QR revocation request (one request
/// type serves both scopes — RevokeStoreQrAsync and RevokeBranchQrAsync).
/// Deliberately rule-free, by the ST-08/A-02 oracle-free design, on the same
/// terms as RevokeBranchTableQrRequestValidator: the request carries only an
/// optional operator Reason, never shape-checked by either service operation
/// — CleanReason truncates it onto the audit row only, and the QR row's
/// RevocationReason stays the closed server value "revoked". No
/// distinguishable per-field QR failure may be introduced. The validator
/// exists so the operations execute through the same service-boundary
/// validation point as every other Store operation.
/// </summary>
public sealed class RevokeStoreQrRequestValidator : AbstractValidator<RevokeStoreQrRequest>
{
    public RevokeStoreQrRequestValidator()
    {
    }
}
