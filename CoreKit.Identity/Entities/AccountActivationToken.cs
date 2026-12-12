namespace CoreKit.Identity.Entities;

/// <summary>
/// D-154 employee activation token: shown once to the creating manager,
/// handed to the employee (copy/WhatsApp), redeemed to set a password.
/// Only the SHA-256 hash is stored (house OpaqueToken standard); raw
/// token is never logged, audited, or emailed. Tenant+creator bound,
/// 72h expiry, single-use, newest-only per user.
/// </summary>
public sealed class AccountActivationToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string TokenHash { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public User User { get; set; } = null!;
}
