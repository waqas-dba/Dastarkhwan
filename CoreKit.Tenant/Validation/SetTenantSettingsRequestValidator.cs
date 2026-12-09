using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of a bulk tenant-settings request. Every rule is
/// lifted verbatim from TenantSettingsService.SetManyAsync, in the order
/// the service checked them: at least one setting; then per entry the key
/// rules of the service's ValidateKey helper (normalized key required, at
/// most TenantValidation.MaxSettingKeyLength, matching the service's
/// KeyPattern), the value-required check and the value-length cap
/// (TenantValidation.MaxSettingValueLength) — both with the service's
/// key-bearing messages — and finally the duplicate-after-normalization
/// check. This validator also covers SetTenantSettingRequest: the single
/// -setting operation (TenantSettingsService.SetAsync) has no service
/// entry point of its own — it translates the request into a
/// one-entry SetTenantSettingsRequest and delegates here, exactly like
/// the Subscription round's SetSubscriptionOverridesRequest surface —
/// so no separate validator file exists for it. The per-tenant settings
/// count cap is an options-based business conflict and stays in the
/// service.
/// </summary>
public sealed class SetTenantSettingsRequestValidator : AbstractValidator<SetTenantSettingsRequest>
{
    public SetTenantSettingsRequestValidator()
    {
        RuleFor(request => request.Values)
            .Must(values => values is not null && values.Count > 0)
            .WithMessage("At least one setting is required.");

        RuleForEach(request => request.Values)
            .Must(entry => !string.IsNullOrEmpty(NormalizeKey(entry.Key)))
            .WithMessage("A setting key is required.")
            .Must(entry => (NormalizeKey(entry.Key)?.Length ?? 0) <= TenantValidation.MaxSettingKeyLength)
            .WithMessage($"The setting key is too long (max {TenantValidation.MaxSettingKeyLength} characters).")
            .Must(entry => NormalizeKey(entry.Key) is { } key && TenantSettingsService.KeyPattern.IsMatch(key))
            .WithMessage("A setting key may only contain lowercase letters, digits and the separators . _ -, for example 'general.timezone'.")
            .Must(entry => entry.Value is not null)
            .WithMessage((_, entry) => $"The setting '{NormalizeKey(entry.Key)}' needs a value.")
            .Must(entry => entry.Value is null || entry.Value.Length <= TenantValidation.MaxSettingValueLength)
            .WithMessage((_, entry) => $"The value of '{NormalizeKey(entry.Key)}' is too long (max {TenantValidation.MaxSettingValueLength} characters).");

        RuleFor(request => request.Values)
            .Must(values => values is null || FirstDuplicateKey(values) is null)
            .WithMessage((_, values) => $"The setting '{FirstDuplicateKey(values!)}' appears more than once.");
    }

    // TenantSettingsService.ValidateKey's normalization, verbatim.
    private static string? NormalizeKey(string? key) => key?.Trim().ToLowerInvariant();

    // The first normalized key that a second entry would collide with —
    // the service's Dictionary.TryAdd failure point, with the same key.
    private static string? FirstDuplicateKey(Dictionary<string, string> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawKey in values.Keys)
        {
            var key = NormalizeKey(rawKey);
            if (key is not null && !seen.Add(key))
                return key;
        }

        return null;
    }
}
