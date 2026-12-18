namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates and normalizes Pakistani mobile numbers to E.164 (D-044).
///
/// Accepted inputs are the three spellings of the same Pakistani mobile:
/// local <c>03XXXXXXXXX</c>, international without plus <c>923XXXXXXXXX</c>, and
/// E.164 <c>+923XXXXXXXXX</c>. All three normalize to the single stored form
/// <c>+92</c> followed by the ten-digit national number (which always begins
/// with '3' for Pakistani mobiles). Anything that cannot be normalized to a
/// valid Pakistani mobile — landlines, foreign numbers, wrong lengths, letters,
/// symbols, a misplaced '+' — is rejected; invalid characters are never
/// silently stripped.
///
/// The stored E.164 form is the account's phone identity: it carries the
/// uniqueness constraint and, since D-044, is also a login identifier
/// alongside the email. The phone is collected at signup but never verified —
/// verification is by email only.
/// </summary>
public static class MobileValidator
{
    public const int MaxLength = CoreKit.Shared.PhoneNumbers.MaxLength;

    /// <summary>
    /// Returns the number normalized to E.164 (+92 + national number) or
    /// null when the input is not a valid Pakistani mobile in any accepted spelling.
    /// Q-16 (L10-14): delegates to the one shared implementation
    /// (CoreKit.Shared.PhoneNumbers); behaviour unchanged.
    /// </summary>
    public static string? Normalize(string? mobile)
        => CoreKit.Shared.PhoneNumbers.Normalize(mobile);

    /// <summary>True when the input is a valid Pakistani mobile in any accepted spelling.</summary>
    public static bool IsValid(string? mobile) => Normalize(mobile) is not null;
}
