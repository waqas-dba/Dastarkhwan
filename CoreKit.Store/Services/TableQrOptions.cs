using System.Text;

namespace CoreKit.Store.Services;

/// <summary>
/// Stable table-QR derivation key (2027-01-02), bound from configuration
/// section "Store:TableQr" in AddStore (the DeliveryOptions pattern:
/// AddOptions + Bind in the module's own registration). The key is a
/// SECRET: User Secrets locally, the protected operator env / VPS secret
/// in production (Store__TableQr__DerivationKey), never committed, never
/// logged, never audited, never returned by any surface.
///
/// Fail-closed by design: there is deliberately NO startup validation —
/// a missing/short key must not stop the shop trading. Instead every
/// operation that needs to derive a token (issue / reprint / replace)
/// answers 503 store.qr_key_not_configured, while legacy QR validation
/// and every other surface keep working untouched.
///
/// The configured string's UTF-8 bytes are the HMAC key; at least 32
/// bytes are required. Generate a long random value (e.g.
/// `openssl rand -base64 48`) and do not rotate it casually: printed
/// stable cards keep validating after a key change (validation is
/// hash-only), but reprinting one then answers 409
/// store.qr_key_changed until the owner uses Change QR (Replace),
/// which mints the next version under the new key.
/// </summary>
public sealed class TableQrOptions
{
    public const string SectionName = "Store:TableQr";

    /// <summary>Minimum key length, in UTF-8 bytes.</summary>
    public const int MinimumKeyBytes = 32;

    public string? DerivationKey { get; set; }

    /// <summary>The key bytes when configured long enough, else null
    /// (the fail-closed 503 leg). Never log the return value.</summary>
    internal byte[]? KeyBytesOrNull()
    {
        if (string.IsNullOrEmpty(DerivationKey)) return null;
        var bytes = Encoding.UTF8.GetBytes(DerivationKey);
        return bytes.Length >= MinimumKeyBytes ? bytes : null;
    }
}
