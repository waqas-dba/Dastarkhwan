using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a custom-domain registration (completion
/// program, A5b): the host must normalize under
/// <see cref="StoreDomainHostRules"/> — the same funnel resolution
/// uses, so a host that could never resolve can never be registered.
/// Global uniqueness is NOT a shape rule: it is a database fact checked
/// in the service (store.domain_taken), never here.
/// </summary>
public sealed class CreateStoreDomainRequestValidator : AbstractValidator<CreateStoreDomainRequest>
{
    public CreateStoreDomainRequestValidator()
    {
        RuleFor(request => request.Host)
            .Must(host => StoreDomainHostRules.TryNormalize(host, out _))
            .WithMessage("The domain must be a valid hostname (for example shop.example.com) — no scheme, port, path or trailing dot.");
    }
}
