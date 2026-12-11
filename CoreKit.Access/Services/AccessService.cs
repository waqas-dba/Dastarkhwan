using CoreKit.Access.Abstractions;
using CoreKit.Access.Services;

namespace CoreKit.Access.Services;

internal interface IFreshAccessSource
{
    Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default);
}

internal sealed class AccessService : IAccessService, IFreshAccessSource
{
    private readonly IAccessMembership _membership;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessRoleRepository _roles;
    private readonly IAccessCache _cache;
    private readonly AccessCatalog _catalog;
    private readonly IAccessScopeContext _scopeContext;
    private readonly IAccessCurrentUser _actor;
    private readonly IAuthorityPolicy _authorityPolicy;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IOptions<AccessOptions> _options;
    private readonly IAccessBackgroundContext? _background;
    private readonly TimeProvider _time;
    private readonly Dictionary<(AccessScope Scope, Guid UserId), (AccessCacheToken Token, EffectiveAccess Access)> _requestMemo = new();

    public AccessService(
        IAccessMembership membership,
        IAccessAssignmentRepository assignments,
        IAccessRoleRepository roles,
        IAccessCache cache,
        AccessCatalog catalog,
        IAccessScopeContext scopeContext,
        IAccessCurrentUser actor,
        IAuthorityPolicy authorityPolicy,
        IAccessUnitOfWork unitOfWork,
        IOptions<AccessOptions> options,
        IAccessBackgroundContext? background = null,
        TimeProvider? time = null)
    {
        _membership = membership;
        _assignments = assignments;
        _roles = roles;
        _cache = cache;
        _catalog = catalog;
        _scopeContext = scopeContext;
        _actor = actor;
        _authorityPolicy = authorityPolicy;
        _unitOfWork = unitOfWork;
        _options = options;
        _background = background;
        _time = time ?? TimeProvider.System;
    }

    public async Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || !scope.IsValid)
            return EffectiveAccess.None;

        var cacheSeconds = _options.Value.CacheSeconds;
        var memoKey = (scope, userId);
        if (cacheSeconds > 0)
        {
            var tokenBefore = _cache.Begin(scope, userId);
            if (_requestMemo.TryGetValue(memoKey, out var memo) && memo.Token == tokenBefore)
                return Narrow(memo.Access);

            if (_cache is IAccessCacheTimestampReader timestampReader)
            {
                // Only check cross-instance invalidations when this node holds a warm cache entry,
                // throttled by CrossInstanceInvalidationCheckSeconds so warm cache hits avoid hitting
                // PostgreSQL on every request.
                var minInterval = TimeSpan.FromSeconds(Math.Max(_options.Value.CrossInstanceInvalidationCheckSeconds, 0));
                if (timestampReader.TryClaimCrossInstanceCheck(
                        scope, userId, _time.GetUtcNow().UtcDateTime, minInterval, out var cachedAtUtc))
                {
                    var latest = await _unitOfWork.LatestInvalidationSinceAsync(
                        scope.Type, scope.Id, userId, cachedAtUtc, ct);
                    if (latest is not null)
                        _cache.InvalidateUser(scope, userId);
                }
            }
            else
            {
                var since = _time.GetUtcNow().UtcDateTime.AddSeconds(-cacheSeconds);
                var latest = await _unitOfWork.LatestInvalidationSinceAsync(
                    scope.Type, scope.Id, userId, since, ct);
                if (latest is not null)
                    _cache.InvalidateUser(scope, userId);
            }
        }

        var access = await _cache.GetOrResolveAsync(scope, userId, innerCt => ResolveAsync(userId, scope, innerCt), ct);
        if (cacheSeconds > 0 && access.IsMember)
            _requestMemo[memoKey] = (_cache.Begin(scope, userId), access);

        return Narrow(access);
    }

    private EffectiveAccess Narrow(EffectiveAccess access)
    {
        if (!access.IsMember || _background?.Current is not { AllowedPermissions: { } allowed })
            return access;
        var kept = access.Permissions.Where(allowed.Contains).ToHashSet(StringComparer.Ordinal);
        return new EffectiveAccess(true, false, kept, access.Roles);
    }

    public async Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || !scope.IsValid)
            return EffectiveAccess.None;
        return Narrow(await ResolveAsync(userId, scope, ct));
    }

    private async Task<EffectiveAccess> ResolveAsync(Guid userId, AccessScope scope, CancellationToken ct)
    {
        var member = await _membership.FindAsync(scope, userId, ct);
        if (member is null)
            return EffectiveAccess.None;
        var roles = await _assignments.ListRolesForUserAsync(scope, userId, member.MembershipGeneration, ct);
        var permissions = roles
            .SelectMany(r => r.Permissions.Select(p => p.Permission))
            .ToHashSet(StringComparer.Ordinal);
        permissions.RemoveWhere(permission => !_catalog.IsAllowedInScope(permission, scope));
        // B7 (2026-12-11): manage implies view. A custom role holding only
        // store.manage / catalog.manage could write what it could not read —
        // every read surface (and the permission-true UI over /access/me)
        // answered 403/hidden. The standard hierarchy: holding "<x>.manage"
        // effectively holds "<x>.view" when that view permission exists in
        // this scope. Expansion happens here, in effective-access
        // resolution, so endpoint filters, service guards and /access/me
        // all agree; it grants no write the manage leg did not already
        // carry, and role definitions themselves are untouched.
        foreach (var permission in permissions.ToArray())
        {
            if (!permission.EndsWith(".manage", StringComparison.Ordinal)) continue;
            var view = permission[..^".manage".Length] + ".view";
            if (_catalog.IsAllowedInScope(view, scope)) permissions.Add(view);
        }
        return new EffectiveAccess(
            true, member.IsOwner, permissions, roles.Select(r => r.Name).Order(StringComparer.Ordinal).ToList());
    }

    public async Task<bool> HasPermissionAsync(
        Guid userId, AccessScope scope, string permission, CancellationToken ct = default)
    {
        var access = _authorityPolicy.RequiresFreshAuthority(permission)
            ? await GetFreshAccessAsync(userId, scope, ct)
            : await GetAccessAsync(userId, scope, ct);
        return access.Has(permission);
    }

    public async Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
    {
        if (_scopeContext.Current is not { } scope || _actor.UserId is not { } userId || !_actor.IsAuthenticated)
            return false;
        return await HasPermissionAsync(userId, scope, permission, ct);
    }

    public async Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default)
    {
        if (_scopeContext.Current is not { } scope || !scope.IsValid)
            return AccessErrors.ScopeRequired;
        if (_actor.UserId is not { } userId || !_actor.IsAuthenticated)
            return AccessErrors.NotAuthenticated;
        return AccessResult.Success(await GetAccessAsync(userId, scope, ct));
    }

    public async Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default)
    {
        if (!scope.IsValid || string.IsNullOrWhiteSpace(roleName))
            return Array.Empty<Guid>();
        return await _assignments.ListUserIdsWithRoleAsync(scope, AccessValidation.NormalizeName(roleName), membershipGeneration, ct);
    }

    public async Task<bool> UserHasRoleAsync(
        AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default)
    {
        if (!scope.IsValid || userId == Guid.Empty || string.IsNullOrWhiteSpace(roleName))
            return false;
        return await _assignments.UserHasRoleAsync(scope, userId, AccessValidation.NormalizeName(roleName), membershipGeneration, ct);
    }

    public async Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default)
    {
        if (!scope.IsValid)
            return new List<AccessRoleDto>();
        var roles = await _roles.ListAsync(scope, ct);
        var counts = await _assignments.CountByRoleAsync(scope, ct);
        return roles.Select(r => AccessMapper.ToDto(r, counts.GetValueOrDefault(r.Id))).ToList();
    }
}
