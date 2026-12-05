using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// RFC 6238 TOTP (HMAC-SHA1, 30-second step, 6 digits) — the exact scheme
/// CoreKit.Identity's PlatformTotpAuthenticator verifies, re-implemented here
/// from the BCL so the platform test can answer the real TOTP challenge with
/// the secret the real enrollment endpoint issues.
/// </summary>
public static class Totp
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>
    /// The code for the current step plus <paramref name="stepOffset"/> steps.
    /// Platform login after enrollment MUST use a later step than the one
    /// enrollment confirmation consumed: the server records the last used step
    /// and rejects replays (matched step must be strictly greater), and its
    /// verifier accepts the neighbouring steps — so confirm uses offset 0 and
    /// login uses offset +1, with no waiting for the wall clock.
    /// </summary>
    public static string ComputeCode(string base32Secret, int stepOffset)
    {
        var key = Base32Decode(base32Secret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + stepOffset;
        var counter = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(key, counter);
        var index = hash[^1] & 0x0f;
        var value = (BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(index, 4)) & 0x7fffffff) % 1_000_000;
        return value.ToString("D6");
    }

    private static byte[] Base32Decode(string text)
    {
        var bytes = new List<byte>();
        uint buffer = 0;
        var bits = 0;
        foreach (var raw in text.TrimEnd('='))
        {
            var value = Base32Alphabet.IndexOf(char.ToUpperInvariant(raw));
            if (value < 0)
                throw new FormatException("Invalid base32 in TOTP secret.");
            buffer = (buffer << 5) | (uint)value;
            bits += 5;
            if (bits < 8)
                continue;
            bytes.Add((byte)(buffer >> (bits - 8)));
            bits -= 8;
        }
        return bytes.ToArray();
    }
}
