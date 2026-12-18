namespace CoreKit.Shared;

/// <summary>
/// Q-16 (L10-10): the ONE supported-currency registry. Store and
/// Catalog previously duplicated the supported set ({ "PKR" }) and the
/// normalize rule; both now consume this registry, so enabling a
/// second currency is one entry here (plus the tax/phone/payment
/// readiness that gates it — Future, not built). PKR is the only
/// supported currency today; behaviour is unchanged.
/// </summary>
public static class Currencies
{
    /// <summary>One supported currency: ISO code + minor-unit digits
    /// (PKR paisa = 2; a 0-decimal or 3-decimal currency records its
    /// real digits here instead of assuming 2 at every call site).</summary>
    public sealed record CurrencyInfo(string Code, int MinorUnitDigits);

    public const string DefaultCode = "PKR";

    private static readonly IReadOnlyDictionary<string, CurrencyInfo> Registry =
        new Dictionary<string, CurrencyInfo>(StringComparer.Ordinal)
        {
            ["PKR"] = new("PKR", 2),
        };

    /// <summary>Blank means the platform default; otherwise the trimmed
    /// upper-case code (shape/support are validated by callers).</summary>
    public static string Normalize(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? DefaultCode : currency.Trim().ToUpperInvariant();

    public static bool IsSupported(string? currency)
        => currency is not null && Registry.ContainsKey(currency);

    public static CurrencyInfo? Find(string? currency)
        => currency is not null && Registry.TryGetValue(currency, out var info) ? info : null;

    /// <summary>Minor-unit digits for a supported currency; unknown
    /// codes answer the default currency's digits (display fallback,
    /// never a pricing input).</summary>
    public static int MinorUnitDigits(string? currency)
        => Find(Normalize(currency))?.MinorUnitDigits ?? Registry[DefaultCode].MinorUnitDigits;
}
