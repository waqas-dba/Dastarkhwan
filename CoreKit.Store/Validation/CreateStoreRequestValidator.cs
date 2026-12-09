using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store-creation request. The single rule is lifted
/// verbatim from StoreService.CreateStoreAsync: the cleaned (trimmed) name is
/// required and at most 160 characters, under the service's message. The slug
/// checks deliberately stay in the service: a bad slug answers with the
/// dedicated codes store.slug_invalid / store.slug_reserved (and slug
/// uniqueness is a database check, store.slug_taken), and the slug is derived
/// from the cleaned name when not supplied — none of that is a
/// store.validation shape rule, so none of it migrates.
/// </summary>
public sealed class CreateStoreRequestValidator : AbstractValidator<CreateStoreRequest>
{
    public CreateStoreRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("A store name of at most 160 characters is required.");
    }
}
