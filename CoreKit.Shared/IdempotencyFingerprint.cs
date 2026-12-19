using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Shared;

/// <summary>
/// P1 (audit I): money idempotency keys are payload-bound. The canonical
/// payload of a money request is hashed (SHA-256, hex) and stored beside
/// the key; a replay under the same key must present the identical
/// fingerprint or it conflicts (409), so a lost-response retry can never
/// silently become a different payment. Fields are length-prefixed so
/// no field-boundary ambiguity exists ("ab"+"c" != "a"+"bc"); null and
/// empty are distinct. Callers pass already-normalized values (trimmed
/// references, canonical method names, UTC timestamps) exactly as stored.
/// </summary>
public static class IdempotencyFingerprint
{
    public static string Compute(params string?[] fields)
    {
        var builder = new StringBuilder();
        foreach (var field in fields)
        {
            if (field is null)
            {
                builder.Append("-1:");
                continue;
            }
            builder.Append(field.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(field).Append(';');
        }
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    /// <summary>Canonical money amount: invariant, always two decimals,
    /// so 500, 500.0 and 500.00 are the same payload.</summary>
    public static string Amount(decimal amount)
        => amount.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Canonical UTC timestamp (second precision is not enough:
    /// payment dates may carry sub-second ticks from the client).</summary>
    public static string Utc(DateTime value)
        => value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
}
