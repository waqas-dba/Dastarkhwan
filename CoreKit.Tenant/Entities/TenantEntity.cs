namespace CoreKit.Tenant.Entities;

/// <summary>
/// The tenant (organization). Named TenantEntity because a type called Tenant inside the
/// CoreKit.Tenant namespace makes the simple name ambiguous with the namespace.
/// </summary>
public sealed class TenantEntity
{
    public Guid Id { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>
    /// Trimmed, upper-invariant form of <see cref="Name"/> carrying a unique index, so tenant-name
    /// uniqueness is enforced by the database and not only by a check-then-insert in the service
    /// (DB-01). Set wherever Name is set; use <see cref="NormalizeName"/> so the two never drift.
    /// </summary>
    public string? NormalizedName { get; set; }

    public static string NormalizeName(string name) => name.Trim().ToUpperInvariant();

    public TenantStatus Status { get; set; }

    public string? StatusReason { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public DateTime StatusChangedAt { get; set; }

    /// <summary>Changes on every update, so two people editing at the same time cannot overwrite each other.</summary>
    public Guid ConcurrencyStamp { get; set; }

    /// <summary>
    /// Last outbox event sequence issued for this tenant. It is incremented in the same transaction as the
    /// change it describes, and that row update is guarded by <see cref="ConcurrencyStamp"/>, so two writers
    /// can never issue the same number and a rolled-back change never consumes one (no gaps).
    /// </summary>
    public long LastEventSequence { get; set; }

    public ICollection<TenantSetting> Settings { get; set; } = new List<TenantSetting>();

    public ICollection<TenantMember> Members { get; set; } = new List<TenantMember>();
}