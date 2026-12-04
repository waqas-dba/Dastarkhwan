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
    public const int MaxLength = 50;

    /// <summary>Digits in the national significant number of a Pakistani mobile (3XXXXXXXXX).</summary>
    private const int NationalDigits = 10;

    /// <summary>Formatting characters that are permitted around a mobile number.</summary>
    private static readonly HashSet<char> FormattingChars = new() { ' ', '-', '(', ')', '.' };

    /// <summary>
    /// Returns the number normalized to E.164 (<c>+92</c> + national number) or
    /// null when the input is not a valid Pakistani mobile in any accepted spelling.
    /// </summary>
    public static string? Normalize(string? mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile)) return null;

        var trimmed = mobile.Trim();

        if (trimmed.Length > MaxLength) return null;

        var hasPlus = false;
        var digitSeen = false;
        var digits = new System.Text.StringBuilder(trimmed.Length);

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];

            if (c >= '0' && c <= '9')
            {
                digits.Append(c);
                digitSeen = true;
                continue;
            }

            if (c == '+')
            {
                // Plus is allowed only once, and only before any digit has appeared.
                // Leading formatting characters (for example an opening parenthesis)
                // may precede it, as in "(+92) 300 1234567".
                if (hasPlus || digitSeen) return null;
                hasPlus = true;
                continue;
            }

            if (FormattingChars.Contains(c)) continue;

            // Any other character (letters, symbols, internal '+', etc.) → reject.
            return null;
        }

        var all = digits.ToString();

        // Reduce the accepted spellings to the national significant number.
        string? national = null;
        if (hasPlus)
        {
            // +923XXXXXXXXX — the only international spelling accepted.
            if (all.Length == 12 && all.StartsWith("92", StringComparison.Ordinal))
                national = all[2..];
        }
        else if (all.Length == 12 && all.StartsWith("92", StringComparison.Ordinal))
        {
            // 923XXXXXXXXX
            national = all[2..];
        }
        else if (all.Length == 11 && all[0] == '0')
        {
            // 03XXXXXXXXX — local spelling with the trunk '0'.
            national = all[1..];
        }

        // A Pakistani mobile's national number is exactly ten digits beginning
        // with '3'. Anything else (a landline's area code, a foreign number, a
        // short or long digit string) is not a mobile this platform can use.
        if (national is null || national.Length != NationalDigits || national[0] != '3')
            return null;

        return "+92" + national;
    }

    /// <summary>True when the input is a valid Pakistani mobile in any accepted spelling.</summary>
    public static bool IsValid(string? mobile) => Normalize(mobile) is not null;
}
