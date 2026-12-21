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
    private readonly IBranchContext? _branchContext;
    private readonly IBranchScopeValidator? _branchValidator;
    private readonly IAccessUserDirectory? _users;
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
        TimeProvider? time = null,
        IBranchContext? branchContext = null,
        IBranchScopeValidator? branchValidator = null,
        IAccessUserDirectory? users = null)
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
        _branchContext = branchContext;
        _branchValidator = branchValidator;
        // T4-06 optional port: self MFA state for /platform/access/me.
        _users = users;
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
        return new EffectiveAccess(true, false, kept, access.Roles, access.OwnerPermissions, access.Branches, access.MfaEnrolled);
    }

    public async Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || !scope.IsValid)
            return EffectiveAccess.None;
        return Narrow(await ResolveAsync(userId, scope, ct));
    }

    /// <summary>Notifications-only leg (see the contract): identical
    /// resolution, membership lookup tolerating a Suspended tenant.
    /// Fresh and uncached, like GetFreshAccessAsync; never used for
    /// operational authorization.</summary>
    public async Task<EffectiveAccess> GetFreshAccessAllowingSuspendedScopeAsync(
        Guid userId, AccessScope scope, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || !scope.IsValid)
            return EffectiveAccess.None;
        return Narrow(await ResolveAsync(userId, scope, ct, allowSuspendedScope: true));
    }

    private async Task<EffectiveAccess> ResolveAsync(
        Guid userId, AccessScope scope, CancellationToken ct, bool allowSuspendedScope = false)
    {
        var member = allowSuspendedScope
            ? await _membership.FindAllowingSuspendedScopeAsync(scope, userId, ct)
            : await _membership.FindAsync(scope, userId, ct);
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

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => HasAmbientPermissionAsync(permission, fresh: false, ct);

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        => HasAmbientPermissionAsync(permission, fresh: true, ct);

    /// <summary>D-153 union: tenant-scope permission, OR (branch-allowable
    /// permission AND a selected X-Branch-Id branch proven to belong to the
    /// resolved tenant AND the caller holds it in that branch). An invalid /
    /// foreign / Closed branch header grants nothing (fail closed; it never
    /// widens and never substitutes for the resource-branch guard in modules).
    /// Platform scope never unions with branch.</summary>
    private async Task<bool> HasAmbientPermissionAsync(string permission, bool fresh, CancellationToken ct)
    {
        if (_scopeContext.Current is not { } scope || _actor.UserId is not { } userId || !_actor.IsAuthenticated)
            return false;
        var ambient = fresh
            ? await GetFreshAccessAsync(userId, scope, ct)
            : await GetAccessAsync(userId, scope, ct);
        if (ambient.Has(permission))
            return true;
        if (scope.Type != AccessScope.TenantType
            || !AccessScopePolicy.IsBranchAllowable(permission)
            || _branchContext?.BranchId is not { } branchId || branchId == Guid.Empty
            || _branchValidator is null)
            return false;
        var info = await _branchValidator.ValidateAsync(scope.Id, branchId, ct);
        if (info is null || info.IsClosed
            || (info.IsSuspended && !AccessScopePolicy.SuspendedBranchPermissions.Contains(permission)))
            return false;
        var branchAccess = fresh
            ? await GetFreshAccessAsync(userId, AccessScope.ForBranch(branchId), ct)
            : await GetAccessAsync(userId, AccessScope.ForBranch(branchId), ct);
        return branchAccess.Has(permission);
    }

    public async Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default)
    {
        if (_scopeContext.Current is not { } scope || !scope.IsValid)
            return AccessErrors.ScopeRequired;
        if (_actor.UserId is not { } userId || !_actor.IsAuthenticated)
            return AccessErrors.NotAuthenticated;
        var access = await GetAccessAsync(userId, scope, ct);
        if (scope.Type == AccessScope.TenantType && access.IsMember)
        {
            // D-153: per-branch breakdown for role-true UI. Only branches of
            // THIS tenant (validator-proven); without a validator the branch
            // feature is not composed and the list stays empty (fail closed).
            var branches = new List<BranchAccessDto>();
            if (_branchValidator is not null)
            {
                foreach (var branch in await GetBranchAccessAsync(userId, ct))
                {
                    if (await _branchValidator.ValidateAsync(scope.Id, branch.BranchId, ct) is not null)
                        branches.Add(branch);
                }
            }
            access = access with { Branches = branches };
        }
        else
        {
            access = access with { Branches = Array.Empty<BranchAccessDto>() };
        }
        // T4-06: the caller's own MFA enrolment state, platform scope
        // only (self read; no permission beyond platform sign-in, the
        // same posture as the rest of /platform/access/me). Unwired
        // port answers false, never an invented enrolled state.
        if (scope.Type == AccessScope.PlatformType && _users is not null)
            access = access with { MfaEnrolled = await _users.IsMfaEnrolledAsync(userId, ct) };
        return AccessResult.Success(access);
    }

    public async Task<IReadOnlyList<BranchAccessDto>> GetBranchAccessAsync(
        Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return Array.Empty<BranchAccessDto>();
        var scopes = await _assignments.ListScopesForUserAsync(userId, ct);
        var result = new List<BranchAccessDto>();
        // D-153 R-04: reported branch permissions are EFFECTIVE permissions,
        // matching guard semantics — Closed branch: permissions [] (roles
        // stay listed so the UI can show the assignment; FE nav keys off
        // permissions), Suspended: only the cleanup set. This one place
        // feeds both /access/me branches[] and /access/my-branches.
        var tenantId = _scopeContext.Current is { Type: AccessScope.TenantType } current
            ? current.Id : (Guid?)null;
        foreach (var scope in scopes.Where(s => s.Type == AccessScope.BranchType).OrderBy(s => s.Id))
        {
            // Fresh, never cached: this list is the revocation surface
            // (/access/me branches[] + my-branches). A membership-generation
            // advance (remove/re-add) must stop a stale branch assignment
            // resolving here immediately, exactly as the fresh guard does;
            // the cached path would keep reporting it until expiry.
            var access = await GetFreshAccessAsync(userId, scope, ct);
            if (!access.IsMember || access.Roles.Count == 0)
                continue;
            var permissions = access.Permissions;
            if (tenantId is { } tid && _branchValidator is not null)
            {
                var info = await _branchValidator.ValidateAsync(tid, scope.Id, ct);
                if (info is null)
                    continue; // foreign/missing branch: never reported
                if (info.IsClosed)
                    permissions = new HashSet<string>(StringComparer.Ordinal);
                else if (info.IsSuspended)
                    permissions = permissions
                        .Where(AccessScopePolicy.SuspendedBranchPermissions.Contains)
                        .ToHashSet(StringComparer.Ordinal);
            }
            result.Add(new BranchAccessDto(scope.Id, access.Roles,
                permissions.Order(StringComparer.Ordinal).ToList()));
        }
        return result;
    }

    public Task<IReadOnlyList<ScopeAssignmentDto>> ListScopeAssignmentsAsync(
        AccessScope scope, CancellationToken ct = default)
        => scope.IsValid
            ? _assignments.ListAssignmentsInScopeAsync(scope, ct)
            : Task.FromResult<IReadOnlyList<ScopeAssignmentDto>>(Array.Empty<ScopeAssignmentDto>());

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
