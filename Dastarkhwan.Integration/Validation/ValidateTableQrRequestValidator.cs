using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// The table-QR validation request — deliberately RULE-FREE (ST-08,
/// OD-10 ruling (a)). The route is oracle-free by design: every rejection
/// reason (malformed, unknown, revoked, rotated, inactive, suspended,
/// unentitled) answers ONE identical 404 Problem (store.qr_invalid, "The
/// table QR code is not valid."), and the token's shape is already gated
/// syntactically inside Store's ITableContextResolver at zero query cost.
/// Any FluentValidation rule here could only manufacture a second,
/// distinguishable failure for some inputs — an existence/format oracle —
/// so this validator intentionally accepts every token value, including
/// null and empty. The endpoint still executes it (MapStoreQrValidation)
/// and maps any failure to the route's singular QrInvalid() result, so if
/// a rule is ever added it cannot split the failure shape; today it passes
/// unconditionally and changes no behaviour. Do not add rules to this
/// validator without revisiting the ST-08 oracle ruling.
/// </summary>
public sealed class ValidateTableQrRequestValidator : AbstractValidator<ValidateTableQrRequest>
{
    public ValidateTableQrRequestValidator()
    {
        // Intentionally no rules — see the class remarks. Rule-free is the
        // correct validation outcome for an oracle-free surface.
    }
}
