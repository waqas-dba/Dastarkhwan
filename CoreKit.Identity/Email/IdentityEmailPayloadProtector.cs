using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoreKit.Identity.Entities;

namespace CoreKit.Identity.Email;

/// <summary>The sensitive part of one queued email. Serialized and encrypted
/// before it touches the database; never logged.</summary>
public sealed record IdentityEmailPayload(
    string Email, string? DisplayName, string? Token, string? ReturnTo);

/// <summary>
/// Encrypts queued-email payloads at rest. A pending reset/verification row
/// otherwise holds a live account-takeover token plus the recipient address
/// in plaintext, so a database read alone would compromise every in-flight
/// mail. AES-256-GCM with a key HKDF-derived from the JWT signing key under
/// a purpose label (the PasswordResetTokenProtector precedent), and the row
/// id + kind as associated data so ciphertext cannot be transplanted between
/// rows. Rotating the signing key makes still-pending payloads unreadable;
/// the dispatcher retries them to dead-letter rather than sending anything
/// wrong, and the holder can simply request a fresh link.
/// </summary>
public sealed class IdentityEmailPayloadProtector
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private readonly byte[] _key;

    public IdentityEmailPayloadProtector(string signingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingKey);
        _key = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            Encoding.UTF8.GetBytes(signingKey),
            outputLength: 32,
            salt: null,
            info: Encoding.UTF8.GetBytes("dastarkhwan.identity.email-outbox.v1"));
    }

    public string Protect(Guid messageId, IdentityEmailKind kind, IdentityEmailPayload payload)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];
        using var aes = new AesGcm(_key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(messageId, kind));

        var combined = new byte[NonceBytes + TagBytes + ciphertext.Length];
        nonce.CopyTo(combined, 0);
        tag.CopyTo(combined, NonceBytes);
        ciphertext.CopyTo(combined, NonceBytes + TagBytes);
        return Convert.ToBase64String(combined);
    }

    /// <summary>Throws <see cref="CryptographicException"/>/<see cref="FormatException"/>
    /// when the ciphertext is corrupt or was written under another key.</summary>
    public IdentityEmailPayload Unprotect(Guid messageId, IdentityEmailKind kind, string protectedPayload)
    {
        var combined = Convert.FromBase64String(protectedPayload);
        if (combined.Length < NonceBytes + TagBytes)
            throw new CryptographicException("Queued email payload is truncated.");

        var nonce = combined.AsSpan(0, NonceBytes);
        var tag = combined.AsSpan(NonceBytes, TagBytes);
        var ciphertext = combined.AsSpan(NonceBytes + TagBytes);
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(_key, TagBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData(messageId, kind));

        return JsonSerializer.Deserialize<IdentityEmailPayload>(plaintext)
            ?? throw new CryptographicException("Queued email payload is empty.");
    }

    private static byte[] AssociatedData(Guid messageId, IdentityEmailKind kind)
        => Encoding.UTF8.GetBytes($"{messageId:N}:{(int)kind}");
}
