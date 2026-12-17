namespace CoreKit.Access.Services;

internal sealed class AccessAuditLog : IAccessAuditLog
{
    private readonly AccessGuard _guard;
    private readonly IAccessAuditRepository _audit;
    private readonly IAccessUserDirectory? _directory;

    public AccessAuditLog(AccessGuard guard, IAccessAuditRepository audit,
        IAccessUserDirectory? directory = null)
    {
        _guard = guard;
        _audit = audit;
        _directory = directory;
    }

    public Task<AccessResult<AccessPagedResult<AccessAuditEntryDto>>> ListAsync(
        int page = 1, int pageSize = 50, CancellationToken ct = default)
        => ListAsync(page, pageSize, null, ct);

    public async Task<AccessResult<AccessPagedResult<AccessAuditEntryDto>>> ListAsync(
        int page, int pageSize, string? action, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.AuditRead, ct);

        if (call.IsFailure)
            return call.Error!;

        var safePage = Math.Max(page, 1);
        var safeSize = Math.Clamp(pageSize, 1, 200);

        var (items, totalCount) = await _audit.ListAsync(call.Value.Scope, safePage, safeSize, ct, action);

        // B9 (UX-048): plain actor names when the host directory can
        // resolve them (page-bounded batch); null = short-id fallback.
        var actorIds = items.Where(e => e.ActorUserId is not null)
            .Select(e => e.ActorUserId!.Value).Distinct().ToList();
        var actorNames = _directory is null || actorIds.Count == 0
            ? new Dictionary<Guid, string>()
            : new Dictionary<Guid, string>(await _directory.GetDisplayNamesAsync(actorIds, ct));

        return AccessResult.Success(new AccessPagedResult<AccessAuditEntryDto>
        {
            Items = items.Select(e => new AccessAuditEntryDto
            {
                Id = e.Id,
                Action = e.Action,
                ActorUserId = e.ActorUserId,
                ActorName = e.ActorUserId is { } actorId && actorNames.TryGetValue(actorId, out var actorName)
                    ? actorName
                    : null,
                ActorType = e.ActorType,
                ActorSource = e.ActorSource,
                Details = e.Details,
                OccurredAt = e.OccurredAt
            }).ToList(),
            Page = safePage,
            PageSize = safeSize,
            TotalCount = totalCount
        });
    }
}