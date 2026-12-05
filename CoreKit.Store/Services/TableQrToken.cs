using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Store.Services;

/// <summary>
/// Table QR token generation and hashing (ST-08, STR-FR-022 / STR-SEC-007), the
/// Store module's own copy of Identity's OpaqueToken shape — duplicated, not
/// referenced: modules never take cross-module implementation dependencies, and
/// every module owns its token helper (the standing precedent).
///
/// A token is 256 bits of CSPRNG output, base64url-encoded: exactly 43
/// characters over [A-Za-z0-9_-], no padding. Only its SHA-256 hash is stored,
/// rendered as lowercase hex (64 chars, STR-DB-005's varchar(64)) — an
/// encoding-only divergence from Identity's Base64 digest, recorded in D-052 so
/// nobody "fixes" it later. The hash input matches Identity exactly: the UTF-8
/// bytes of the presented token STRING, because the presented string is the
/// credential — exactly one canonical spelling is valid, so there is nothing to
/// decode first. No salt, no HMAC, no slow hash: the preimage is 256-bit random
/// output, not a human-chosen secret, so plain SHA-256 is the design.
/// </summary>
internal static class TableQrToken
{
    /// <summary>The exact length of every token this module issues.</summary>
    public const int TokenLength = 43;

    public static string Generate()
        => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The syntactic gate (security ruling, ST-08): a presented value is a
    /// candidate token ONLY if it is exactly 43 characters of the base64url
    /// alphabet, byte-for-byte as generated. No trimming, no case folding, no
    /// padding acceptance, no URL-decoding — every variant spelling (whitespace,
    /// '+/' spellings, trailing '=', full-width lookalikes) is simply not a
    /// token and fails identically, before any hashing or database work, so a
    /// malformed presentation costs zero queries and multiple spellings can
    /// never become multiple credentials for one row.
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
}
