using CoreKit.FeatureFlags.Contracts;

namespace CoreKit.FeatureFlags.Domain;

/// <summary>One feature-flag definition (VER-02). Key is the primary
/// key and immutable — a renamed flag is a new flag. Environments is
/// the comma-joined environment allowlist (exact host environment
/// names; "*" = every environment; empty = no environment, fail
/// closed). ConfigRevision increments on every change and pairs with
/// the audit row written in the same save. No flags are seeded:
/// unknown keys evaluate disabled, so a flag exists only when platform
/// administration creates it deliberately.</summary>
public sealed class FeatureFlag
{
    public string Key { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public string OwningModule { get; set; } = null!;
    public FeatureFlagLifecycle Lifecycle { get; set; }
    public bool DefaultEnabled { get; set; }
    public string Environments { get; set; } = string.Empty;
    public bool KillSwitch { get; set; }
    public string? EntitlementKeyDependency { get; set; }
    public string? IntroducedInRelease { get; set; }
    public int ConfigRevision { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>One tenant's Allow/Block override for one flag — the pilot
/// and emergency-exclusion mechanism. Exactly one row per
/// (FeatureKey, TenantId); removing the row returns the tenant to the
/// lifecycle default. TenantId is a plain value (no cross-schema FK),
/// written only by platform administration.</summary>
public sealed class FeatureFlagTenantOverride
{
    public Guid Id { get; set; }
    public string FeatureKey { get; set; } = null!;
    public Guid TenantId { get; set; }
    public TenantOverrideState State { get; set; }
    public string? Reason { get; set; }
    public Guid? ChangedBy { get; set; }
    public DateTime ChangedAtUtc { get; set; }
}

/// <summary>Append-only audit of every flag change: who, what, when,
/// why, and the before/after JSON snapshots. The runtime database role
/// holds INSERT/SELECT only (migration + create-app-role.sql revoke
/// UPDATE/DELETE), and no service path updates or deletes a row.</summary>
public sealed class FeatureFlagAuditLog
{
    public Guid Id { get; set; }
    public string FeatureKey { get; set; } = null!;
    public string Operation { get; set; } = null!;
    public Guid? TenantId { get; set; }
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}
