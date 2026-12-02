using CoreKit.Identity.Settings;
using Microsoft.Extensions.Options;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Identity.Security;

/// <summary>Owns TOTP secret creation, protection, and time-step verification for platform sign-in.</summary>
internal sealed class PlatformTotpAuthenticator
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string KeyPurpose = "Dastarkhwan.PlatformMfa.v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _encryptionKey;
    private readonly TimeProvider _time;

    public PlatformTotpAuthenticator(IOptions<JwtOptions> jwt, TimeProvider time)
    {
        _encryptionKey = SHA256.HashData(Encoding.UTF8.GetBytes(KeyPurpose + jwt.Value.SigningKey));
        _time = time;
    }

    public string CreateSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    public string ProtectSecret(string secret)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var clear = Encoding.UTF8.GetBytes(secret);
        var cipher = new byte[clear.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_encryptionKey, TagSize);
        aes.Encrypt(nonce, clear, cipher, tag);
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    public string UnprotectSecret(string protectedSecret)
    {
        var bytes = Convert.FromBase64String(protectedSecret);
        if (bytes.Length < NonceSize + TagSize + 1)
            throw new FormatException("Stored platform TOTP secret envelope is too short.");

        var clear = new byte[bytes.Length - NonceSize - TagSize];

        using var aes = new AesGcm(_encryptionKey, TagSize);
        aes.Decrypt(
            bytes.AsSpan(0, NonceSize),
            bytes.AsSpan(NonceSize + TagSize),
            bytes.AsSpan(NonceSize, TagSize),
            clear);
        return Encoding.UTF8.GetString(clear);
    }

    public bool TryFindMatchingStep(string secret, string? supplied, out long matchedStep)
    {
        matchedStep = -1;
        if (supplied is null || supplied.Length != 6 || supplied.Any(c => c is < '0' or > '9'))
            return false;

        var key = Base32Decode(secret);
        var currentStep = _time.GetUtcNow().ToUnixTimeSeconds() / 30;
        var counter = new byte[sizeof(long)];
        var suppliedCode = Encoding.ASCII.GetBytes(supplied);
        long? latestMatch = null;

        for (var offset = -1; offset <= 1; offset++)
        {
            var step = currentStep + offset;
            BinaryPrimitives.WriteInt64BigEndian(counter, step);
            var hash = HMACSHA1.HashData(key, counter);
            var index = hash[^1] & 0x0f;
            var value = (BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(index, 4)) & 0x7fffffff) % 1_000_000;
            var expectedCode = Encoding.ASCII.GetBytes(value.ToString("D6"));

            if (CryptographicOperations.FixedTimeEquals(expectedCode, suppliedCode))
                latestMatch = latestMatch is null ? step : Math.Max(latestMatch.Value, step);
        }

        if (latestMatch is null)
            return false;

        matchedStep = latestMatch.Value;
        return true;
    }

    private static string Base32Encode(byte[] bytes)
    {
        var output = new StringBuilder();
        uint buffer = 0;
        var bits = 0;

        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Base32Alphabet[(int)((buffer >> (bits - 5)) & 31)]);
                bits -= 5;
            }
        }

        if (bits > 0)
            output.Append(Base32Alphabet[(int)((buffer << (5 - bits)) & 31)]);

        return output.ToString();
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
                throw new FormatException("Invalid TOTP secret.");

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
