namespace CoreKit.Identity.Entities;

/// <summary>
/// One row per (user, tutorial) (bilingual tutorials Phase B, design
/// 04 §3): the resume point and completion stamp. TutorialKey is
/// client-owned and carries its own version (e.g. "owner.create-menu.v1")
/// so a rewritten tutorial re-offers without a schema change; unknown
/// keys are accepted, bounded by the key format and the per-user row cap
/// in the service. Last-write-wins upsert, no concurrency stamp —
/// single-user idempotent writes, a multi-device race is a harmless
/// overwrite of the step. FK cascade removes rows with the account.
/// </summary>
public sealed class UserTutorialProgress
{
    public Guid UserId { get; set; }

    public string TutorialKey { get; set; } = null!;

    /// <summary>Last step reached (resume point), 0..200.</summary>
    public int CurrentStep { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    public DateTime LastViewedAtUtc { get; set; }

    public User User { get; set; } = null!;
}
