using CoreKit.Catalog.Contracts;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Almost rule-free by design. A staged import row's edit is validated PER-ROW by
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
        // The one rejecting rule (BE-19): Resolution must be a DEFINED enum
        // value. Row CONTENT stays with ValidateImportRow's staged errors;
        // an invented resolution number is a malformed request, not row
        // content, and the service enforces the same check at its boundary.
        RuleFor(request => request.Resolution)
            .Must(resolution => Enum.IsDefined(resolution))
            .WithMessage("The row resolution is not a known value.");
    }
}
