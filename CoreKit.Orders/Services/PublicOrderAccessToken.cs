using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Orders.Services;

/// <summary>
/// Public order access token generation and hashing (S-01, L4-01), the
/// Orders module's own copy of Store's TableQrToken shape — duplicated,
/// not referenced: modules never take cross-module implementation
/// dependencies, and every module owns its token helper (the standing
/// precedent).
///
/// A token is 256 bits of CSPRNG output, base64url-encoded: exactly 43
/// characters over [A-Za-z0-9_-], no padding. It is the unguessable
/// credential for the public status / receipt / cancel / WhatsApp-link
/// surfaces: the speakable order number (sequential per branch/day) and
/// the customer's phone (shared with every shop and courier) are
/// identifiers, not secrets, and together carried only ~7–10 bits of
/// entropy once the phone was known. Only the token's SHA-256 hash is
/// stored, rendered as lowercase hex (64 chars) — the plaintext exists
/// solely in the placement response (and, on the client, in the
/// confirmation link's fragment, which browsers never send to a server
/// or write to a server log). The hash input is the UTF-8 bytes of the
/// presented token STRING, because the presented string is the
/// credential — exactly one canonical spelling is valid. No salt, no
/// HMAC, no slow hash: the preimage is 256-bit random output, not a
/// human-chosen secret, so plain SHA-256 is the design. The token is
/// never logged and never projected into any staff DTO.
/// </summary>
internal static class PublicOrderAccessToken
{
    /// <summary>The exact length of every token this module issues.</summary>
    public const int TokenLength = 43;

    public static string Generate()
        => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The syntactic gate (the TableQrToken ruling): a presented value is
    /// a candidate token ONLY if it is exactly 43 characters of the
    /// base64url alphabet, byte-for-byte as generated. No trimming, no
    /// case folding, no padding acceptance, no URL-decoding — every
    /// variant spelling is simply not a token and fails identically,
    /// before any hashing or database work.
    /// </summary>
    public static bool IsWellFormed(string? token)
    {
        if (token is null || token.Length != TokenLength) return false;
        foreach (var ch in token)
        {
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Constant-time verification of a presented token against the stored
    /// hash. A null stored hash (an order placed before S-01, or by staff
    /// — no public credential was ever issued) verifies against NOTHING:
    /// those orders fail closed on the public plane, with no grace path
    /// for order-number + phone alone (that pair is the P0 itself).
    /// </summary>
    public static bool Verify(string? presentedToken, string? storedHash)
    {
        if (!IsWellFormed(presentedToken) || storedHash is null || storedHash.Length != 64)
            return false;
        var presentedHash = Hash(presentedToken!);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presentedHash),
            Encoding.UTF8.GetBytes(storedHash));
    }
}
