using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace CoreKit.Identity.Models;

/// <summary>
/// Bilingual tutorials Phase B (design 04 §3): per-account tutorial state,
/// owned by Identity because the account is global — welcome must be
/// reachable before a tenant exists, and language/dismissal/progress follow
/// the person across tenants, branches, devices and the platform plane.
/// There is deliberately no TenantId/BranchId anywhere in this surface, no
/// permission key and no entitlement: a signed-in active user reads and
/// writes only their own rows, scoped by the sub claim.
/// </summary>
public static class TutorialWelcomeStates
{
    /// <summary>Never answered the welcome (also the no-row default).</summary>
    public const string Unseen = "unseen";

    /// <summary>"Remind me later" — show again at/after WelcomeRemindAfterUtc.</summary>
    public const string Remind = "remind";

    /// <summary>"Don't show again" — welcome never re-offers itself.</summary>
    public const string Dismissed = "dismissed";
}

/// <summary>
/// GET /identity/auth/me/tutorials (mirrored on /platform/auth/me/tutorials).
/// A user with no state row yet answers the defaults — language null (not
/// chosen; the client picks its own default), welcomeState "unseen",
/// welcomeRemindAfterUtc null, progress empty — and reading never creates
/// a row. Rows are created lazily on the first write.
/// </summary>
public sealed record UserTutorialsDto(
    string? Language,
    string WelcomeState,
    DateTime? WelcomeRemindAfterUtc,
    IReadOnlyList<UserTutorialProgressDto> Progress);

/// <summary>One tutorial's resume point. TutorialKey is client-owned and
/// versioned by the client (e.g. "owner.create-menu.v1") so a rewritten
/// tutorial re-offers without a backend deploy.</summary>
public sealed record UserTutorialProgressDto(
    string TutorialKey,
    int CurrentStep,
    DateTime? CompletedAtUtc,
    DateTime LastViewedAtUtc);

/// <summary>
/// PUT /identity/auth/me/tutorials — partial update; a null field means
/// "leave unchanged". Language is "en" or "ur" (once chosen it can be
/// changed but not cleared back to null through this surface).
/// WelcomeState is unseen|remind|dismissed: "remind" requires
/// WelcomeRemindAfterUtc in the same request (future, at most 30 days
/// out); "unseen"/"dismissed" clear any stored remind time and must not
/// carry one. Sending WelcomeRemindAfterUtc without WelcomeState is
/// treated as "remind". Answers the full <see cref="UserTutorialsDto"/>.
/// </summary>
public sealed class UpdateUserTutorialsRequest
{
    public string? Language { get; set; }

    public string? WelcomeState { get; set; }

    public DateTime? WelcomeRemindAfterUtc { get; set; }
}

/// <summary>
/// PUT /identity/auth/me/tutorials/{key} — upserts one progress row and
/// stamps LastViewedAtUtc server-side. Completed=true stamps
/// CompletedAtUtc (the first completion time is kept on later writes);
/// Completed=false clears it (the tutorial is reopened/resumed).
/// Answers the single <see cref="UserTutorialProgressDto"/>.
/// </summary>
public sealed class UpdateUserTutorialProgressRequest
{
    /// <summary>Route value, copied in by the service so the key is
    /// validated with the body. Never read from the JSON body.</summary>
    [JsonIgnore]
    public string? TutorialKey { get; set; }

    public int CurrentStep { get; set; }

    public bool Completed { get; set; }
}
