namespace CoreKit.Access.Contracts;

/// <summary>Audit entry DTO.</summary>
public sealed class AccessAuditEntryDto
{
    public Guid Id { get; set; }

    public string Action { get; set; } = null!;

    public Guid? ActorUserId { get; set; }

    /// <summary>B9 (UX-048): the actor's plain display name when the host
    /// can resolve it; null falls back to the short id in clients.</summary>
    public string? ActorName { get; set; }

    public string ActorType { get; set; } = null!;

    public string? ActorSource { get; set; }

    public string? Details { get; set; }

    public DateTime OccurredAt { get; set; }
}

/// <summary>Paged result wrapper.</summary>
public sealed class AccessPagedResult<T>
{
    public IReadOnlyList<T> Items { get; init; } = Array.Empty<T>();

    public int Page { get; init; }

    public int PageSize { get; init; }

    public int TotalCount { get; init; }

    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

/// <summary>The history of role and permission changes in the current scope. Needs access.audit.read.</summary>
public interface IAccessAuditLog
{
    /// <summary>Newest first.</summary>
    Task<AccessResult<AccessPagedResult<AccessAuditEntryDto>>> ListAsync(
        int page = 1, int pageSize = 50, CancellationToken ct = default);

    /// <summary>B9 (UX-048): exact-action filter. Default body keeps
    /// fakes compiling; AccessAuditLog implements the filter.</summary>
    Task<AccessResult<AccessPagedResult<AccessAuditEntryDto>>> ListAsync(
        int page, int pageSize, string? action, CancellationToken ct = default)
        => ListAsync(page, pageSize, ct);
}