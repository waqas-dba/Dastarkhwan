using CoreKit.Identity.Models;

namespace CoreKit.Identity.Entities;

/// <summary>
/// One row per user (bilingual tutorials Phase B, design 04 §3), created
/// lazily on the first write: tutorial language choice + welcome
/// eligibility. No row = never answered = welcome shows, which is
/// self-healing across devices and needs no last-login signal. No
/// TenantId: the account is global and welcome precedes tenant creation.
/// FK cascade removes it with the account (token-table precedent);
/// deactivation keeps it so a returning employee resumes.
/// </summary>
public sealed class UserTutorialState
{
    public Guid UserId { get; set; }

    /// <summary>"en" | "ur"; null = not chosen yet (client default applies).</summary>
    public string? Language { get; set; }

    /// <summary>unseen | remind | dismissed (<see cref="TutorialWelcomeStates"/>).</summary>
    public string WelcomeState { get; set; } = TutorialWelcomeStates.Unseen;

    /// <summary>Set only while WelcomeState is "remind": show the welcome
    /// again when now reaches this time.</summary>
    public DateTime? WelcomeRemindAfterUtc { get; set; }

    /// <summary>When the welcome state last changed; null until first answered.</summary>
    public DateTime? WelcomeUpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public User User { get; set; } = null!;
}
