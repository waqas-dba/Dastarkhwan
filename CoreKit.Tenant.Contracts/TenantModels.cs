using System.Text.Json.Serialization;
using CoreKit.Tenant.Entities;

namespace CoreKit.Tenant.Models;

public sealed class TenantDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = null!;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TenantStatus Status { get; set; }

    public string? StatusReason { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public DateTime StatusChangedAt { get; set; }

    /// <summary>B9 (UX-048): platform tenant-list enrichment, composed at
    /// the Integration endpoint from Store/Identity/Subscription
    /// contracts — Tenant itself knows none of these facts. Null on
    /// every other surface and when the tenant has no store/owner/plan
    /// (or the caller's role cannot read the plan leg).</summary>
    public string? StoreSlug { get; set; }

    /// <summary>Owner's display name (B9 enrichment; see StoreSlug).</summary>
    public string? OwnerDisplayName { get; set; }

    /// <summary>Owner's account email (B9 enrichment; see StoreSlug).</summary>
    public string? OwnerEmail { get; set; }

    /// <summary>Current plan name (B9 enrichment; see StoreSlug).</summary>
    public string? PlanName { get; set; }
}

public sealed class CreateTenantRequest
{
    public string Name { get; set; } = string.Empty;

    /// <summary>False creates the tenant as Pending, for flows that need approval first.</summary>
    public bool ActivateImmediately { get; set; } = true;

    /// <summary>Optional. This user becomes the first owner and member.</summary>
    public Guid? OwnerUserId { get; set; }
}

/// <summary>Every property is optional. A property that is not sent stays unchanged.</summary>
public sealed class UpdateTenantRequest
{
    public string? Name { get; set; }
}

public sealed class ChangeTenantStatusRequest
{
    public string? Reason { get; set; }
}

public sealed class TenantListQuery
{
    /// <summary>Business-name substring, or an exact tenant id (B9).</summary>
    public string? Search { get; set; }

    public TenantStatus? Status { get; set; }

    /// <summary>B9 (UX-048): "name" (default) | "joined" | "status".
    /// Unknown values fall back to name — never an error for a sort.</summary>
    public string? SortBy { get; set; }

    public bool SortDescending { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 20;
}

public sealed class TenantPagedResult<T>
{
    public IReadOnlyList<T> Items { get; init; } = Array.Empty<T>();

    public int Page { get; init; }

    public int PageSize { get; init; }

    public int TotalCount { get; init; }

    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public sealed class TenantSettingDto
{
    public string Key { get; set; } = null!;

    public string Value { get; set; } = null!;

    public DateTime UpdatedAt { get; set; }
}

public sealed class SetTenantSettingRequest
{
    public string Value { get; set; } = string.Empty;
}

public sealed class SetTenantSettingsRequest
{
    public Dictionary<string, string> Values { get; set; } = new();
}

public sealed class TenantMemberDto
{
    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The member's display name from Identity (D-146A), enriched at
    /// the composition layer — Tenant never reads Identity's tables. Null
    /// when the user set no name (or on service-layer results that bypass
    /// the HTTP composition); clients fall back to a person label.</summary>
    public string? DisplayName { get; set; }

    /// <summary>The member's account email (D-146A), same enrichment as
    /// <see cref="DisplayName"/>. Already exposed to the member themselves
    /// and to platform user administration; team members need it to tell
    /// people apart.</summary>
    public string? Email { get; set; }

    /// <summary>The member's mobile in E.164 (D-146A), same enrichment.</summary>
    public string? Mobile { get; set; }

    public bool IsOwner { get; set; }

    public bool IsDefault { get; set; }

    public DateTime JoinedAt { get; set; }

    /// <summary>D-154: non-null while the employee is deactivated in
    /// this tenant.</summary>
    public DateTime? SuspendedAt { get; set; }
}

public sealed class TenantMembershipDto
{
    public Guid TenantId { get; set; }

    public string Name { get; set; } = null!;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TenantStatus Status { get; set; }

    public bool IsOwner { get; set; }

    public bool IsDefault { get; set; }
}

public sealed class AddTenantMemberRequest
{
    public Guid UserId { get; set; }

    public bool IsOwner { get; set; }
}

public sealed class SetTenantOwnerRequest
{
    public bool IsOwner { get; set; }
}

public sealed class TenantAuditEntryDto
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Action { get; set; } = null!;

    public Guid? ActorUserId { get; set; }

    public string? Details { get; set; }

    public DateTime OccurredAt { get; set; }
}

public sealed record OnboardingTenantOutcome(TenantDto Tenant, bool AlreadyExisted);

public sealed class TenantAuditQuery
{
    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 50;
}