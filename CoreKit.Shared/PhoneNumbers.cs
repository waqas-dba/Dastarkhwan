namespace CoreKit.Shared;

/// <summary>
/// Q-16 (L10-14): the ONE mobile-number normalization implementation.
/// Identity (login identity), Orders (customer phones) and Store
/// (WhatsApp numbers) previously carried three verbatim copies because
/// module boundaries forbade referencing each other's implementation;
/// this shared kernel is the single source they all delegate to, so a
/// future country is one config entry here, not a four-place edit.
///
/// Behaviour is unchanged (D-044): the accepted spellings of a
/// Pakistani mobile — local 03XXXXXXXXX, 923XXXXXXXXX and
/// +923XXXXXXXXX, with space/-/( )/. as separators — normalize to the
/// stored E.164 form +92 plus the ten-digit national number (which
/// always begins with '3'). Landlines, foreign numbers, wrong lengths,
/// letters, symbols and misplaced '+' are rejected; invalid characters
/// are never silently stripped.
/// </summary>
public static class PhoneNumbers
{
    /// <summary>Country shape for mobile normalization: dialling code,
    /// local trunk prefix, national-number length and its required
    /// first digit. Pakistan is the only configured country; a second
    /// market adds a config and a selection rule — it does not fork
    /// the algorithm.</summary>
    public sealed record CountryConfig(
        string DiallingCode, string TrunkPrefix, int NationalDigits, char NationalFirstDigit);

    public static readonly CountryConfig Pakistan = new("92", "0", 10, '3');

    public const int MaxLength = 50;

    /// <summary>Returns the number normalized to E.164, or null when the
    /// input is not a valid mobile for <paramref name="country"/> in any
    /// accepted spelling.</summary>
    public static string? Normalize(string? mobile, CountryConfig? country = null)
    {
        country ??= Pakistan;
        if (string.IsNullOrWhiteSpace(mobile)) return null;

        var trimmed = mobile.Trim();
        if (trimmed.Length > MaxLength) return null;

        var hasPlus = false;
        var digitSeen = false;
        var digits = new System.Text.StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (c >= '0' && c <= '9') { digits.Append(c); digitSeen = true; continue; }
            if (c == '+')
            {
                // Plus is allowed only once, and only before any digit
                // has appeared (leading formatting may precede it, as
                // in "(+92) 300 1234567").
                if (hasPlus || digitSeen) return null;
                hasPlus = true;
                continue;
            }
            if (c is ' ' or '-' or '(' or ')' or '.') continue;
            // Any other character (letters, symbols, internal '+') → reject.
            return null;
        }

        var all = digits.ToString();
        var internationalLength = country.DiallingCode.Length + country.NationalDigits;
        var localLength = country.TrunkPrefix.Length + country.NationalDigits;

        string? national = null;
        if (all.Length == internationalLength
            && all.StartsWith(country.DiallingCode, StringComparison.Ordinal))
            national = all[country.DiallingCode.Length..];
        else if (!hasPlus && all.Length == localLength
            && all.StartsWith(country.TrunkPrefix, StringComparison.Ordinal))
            national = all[country.TrunkPrefix.Length..];

        if (national is null || national.Length != country.NationalDigits
            || national[0] != country.NationalFirstDigit)
            return null;

        return "+" + country.DiallingCode + national;
    }

    /// <summary>True when the input is a valid mobile in any accepted spelling.</summary>
    public static bool IsValid(string? mobile, CountryConfig? country = null)
        => Normalize(mobile, country) is not null;
}
