using CoreKit.Catalog.Contracts;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Rule-free by design. ConfirmCatalogImportRequest carries a single
/// optional field — TargetMenuId, where null means the store's default
/// menu — and the service has never had a shape rule for it: a named menu
/// that does not resolve inside the caller's store answers
/// catalog.not_found through LoadEditableMenuAsync (foreign ≡ missing),
/// which is resolution, not shape validation, and must not become a
/// distinguishable validator message. Session state (staged / confirmed /
/// discarded, the confirm claim) is likewise service business state. This
/// validator exists so the request type is covered by the module's
/// validator inventory; it is deliberately NOT executed by the service.
/// </summary>
public sealed class ConfirmCatalogImportRequestValidator : AbstractValidator<ConfirmCatalogImportRequest>
{
    public ConfirmCatalogImportRequestValidator()
    {
        // No rules — see the class summary.
    }
}
