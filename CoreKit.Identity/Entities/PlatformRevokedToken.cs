namespace CoreKit.Identity.Entities;

/// <summary>Audit A-07: durable platform-token revocation. A logged-out
/// platform token's JTI (stored as its SHA-256 hash, never raw) is kept
/// until the token would have expired, so logout survives restart and is
/// honoured by every instance — the former in-memory cache did neither.</summary>
public sealed class PlatformRevokedToken
{
    public Guid Id { get; set; }
    public string JtiHash { get; set; } = null!;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime RevokedAtUtc { get; set; }
}
