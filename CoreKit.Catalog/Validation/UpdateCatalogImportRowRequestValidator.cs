using CoreKit.Catalog.Contracts;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Rule-free by design. A staged import row's edit is validated PER-ROW by
/// CatalogService.ValidateImportRow inside UpdateImportRowAsync: the
/// recomputed error is STORED on the row for the merchant to see in review
/// (fixing the row clears it) — the edit itself is never rejected wholesale.
/// A rejecting FluentValidation rule here would break that recorded
/// staged-error design (the same reason import row content has no
/// rejecting validator at staging). This validator exists so the request
/// type is covered by the module's validator inventory; it is deliberately
/// NOT executed by the service.
/// </summary>
public sealed class UpdateCatalogImportRowRequestValidator : AbstractValidator<UpdateCatalogImportRowRequest>
{
    public UpdateCatalogImportRowRequestValidator()
    {
        // No rules — see the class summary. Row content validation stays
        // with ValidateImportRow's staged per-row errors.
    }
}
