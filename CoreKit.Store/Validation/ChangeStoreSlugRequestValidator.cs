using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a slug-change request. The single rule is lifted
/// verbatim from StoreService.ChangeSlugAsync: the normalized slug
/// (StoreService.NormalizeSlug — lowercase, non [a-z0-9] runs collapsed to
/// one hyphen, ends trimmed) must exist and be 3–80 characters. The service
/// maps this validator's failure to the operation's dedicated code
/// store.slug_invalid with this same message, exactly as before. The
/// reserved-word check (store.slug_reserved) and slug uniqueness
/// (store.slug_taken, a database check) keep their own dedicated codes and
/// stay in the service.
/// </summary>
public sealed class ChangeStoreSlugRequestValidator : AbstractValidator<ChangeStoreSlugRequest>
{
    public ChangeStoreSlugRequestValidator()
    {
        RuleFor(request => request.Slug)
            .Must(slug => StoreService.NormalizeSlug(slug) is not null)
            .WithMessage("The slug must be 3-80 characters of letters, digits and hyphens.");
    }
}
