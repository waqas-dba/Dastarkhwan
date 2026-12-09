using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the ENVELOPE of a structured-rows import stage request (D-100)
/// — and nothing else. Rules lifted verbatim from
/// CatalogService.StageImportRowsAsync, in its order: no rows at all (a null
/// list reads as empty, exactly as the service coalesced it) is the JSON
/// twin of an empty file; the row count must not exceed
/// CatalogService.MaxStagedRows (10,000, the staged-row cap); and no element
/// may be null. Each rule carries the failure code the service answered
/// with (WithErrorCode), because this envelope's failures are NOT all
/// catalog.validation: the empty case is catalog.import_unreadable and the
/// cap case is catalog.import_too_large — the service maps the first
/// error's code verbatim.
///
/// ROW CONTENT IS DELIBERATELY NOT VALIDATED HERE. Import row content is
/// validated per-row by CatalogService.ValidateImportRow at staging: a bad
/// row is staged with a visible error for the merchant to fix or skip in
/// review, never rejected wholesale. There is therefore no child validator
/// for StageCatalogImportRowDto, CatalogImportVariantCandidateDto or the
/// B-22 modifier-group specs — converting them to rejecting rules would
/// break that recorded design.
/// </summary>
public sealed class StageCatalogImportRowsRequestValidator : AbstractValidator<StageCatalogImportRowsRequest>
{
    public StageCatalogImportRowsRequestValidator()
    {
        RuleFor(request => request.Rows)
            .Must(rows => rows is not null && rows.Count > 0)
            .WithMessage("The import contained no rows.")
            .WithErrorCode("catalog.import_unreadable");

        RuleFor(request => request.Rows)
            .Must(rows => rows is null || rows.Count <= CatalogService.MaxStagedRows)
            .WithMessage("The import exceeds the import limits (10,000 staged rows).")
            .WithErrorCode("catalog.import_too_large");

        RuleFor(request => request.Rows)
            .Must(rows => rows is null || rows.All(row => row is not null))
            .WithMessage("The import rows must not contain a null row.")
            .WithErrorCode("catalog.validation");
    }
}
