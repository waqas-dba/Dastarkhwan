using CoreKit.Access.Validation;
using FluentValidation;

namespace CoreKit.Access.Services;

internal sealed class AccessRoleService : IAccessRoleService
{
    private readonly AccessGuard _guard;
    private readonly IAccessRoleRepository _roles;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IAccessAuditRecorder _audit;
    private readonly IAccessUnitOfWork _unitOfWork;
    private readonly IAccessCache _cache;
    private readonly AccessCatalog _catalog;
    private readonly AccessOptions _options;
    private readonly TimeProvider _time;
    private readonly IValidator<CreateAccessRoleRequest> _createValidator;
    private readonly IValidator<UpdateAccessRoleRequest> _updateValidator;
    private readonly IValidator<SetAccessRolePermissionsRequest> _setPermissionsValidator;

    public AccessRoleService(
        AccessGuard guard,
        IAccessRoleRepository roles,
        IAccessAssignmentRepository assignments,
        IAccessAuditRecorder audit,
        IAccessUnitOfWork unitOfWork,
        IAccessCache cache,
        AccessCatalog catalog,
        IOptions<AccessOptions> options,
        TimeProvider time,
        IValidator<CreateAccessRoleRequest>? createValidator = null,
        IValidator<UpdateAccessRoleRequest>? updateValidator = null,
        IValidator<SetAccessRolePermissionsRequest>? setPermissionsValidator = null)
    {
        _guard = guard;
        _roles = roles;
        _assignments = assignments;
        _audit = audit;
        _unitOfWork = unitOfWork;
        _cache = cache;
        _catalog = catalog;
        _options = options.Value;
        _time = time;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validators (AddAccess).
        _createValidator = createValidator ?? new CreateAccessRoleRequestValidator();
        _updateValidator = updateValidator ?? new UpdateAccessRoleRequestValidator();
        _setPermissionsValidator = setPermissionsValidator ?? new SetAccessRolePermissionsRequestValidator();
    }

    public async Task<AccessResult<IReadOnlyList<AccessPermissionDto>>> ListPermissionsAsync(CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesRead, ct);
        if (call.IsFailure)
            return call.Error!;

        var permissions = _catalog.ForScope(call.Value.Scope)
            .Select(p => new AccessPermissionDto
                { Name = p.Name, Description = p.Description, IsEnforced = p.IsEnforced })
            .ToList();

        return AccessResult.Success<IReadOnlyList<AccessPermissionDto>>(permissions);
    }

    public async Task<AccessResult<IReadOnlyList<AccessRoleDto>>> ListAsync(CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesRead, ct);
        if (call.IsFailure)
            return call.Error!;

        var scope = call.Value.Scope;
        var roles = await _roles.ListAsync(scope, ct);
        var counts = await _assignments.CountByRoleAsync(scope, ct);
        return AccessResult.Success<IReadOnlyList<AccessRoleDto>>(
            roles.Select(r => AccessMapper.ToDto(r, counts.GetValueOrDefault(r.Id))).ToList());
    }

    public async Task<AccessResult<AccessRoleDto>> GetAsync(Guid id, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesRead, ct);
        if (call.IsFailure)
            return call.Error!;

        var role = await _roles.FindAsync(call.Value.Scope, id, ct);
        if (role is null)
            return AccessErrors.NotFound("Role");

        return AccessResult.Success(AccessMapper.ToDto(role, await _assignments.CountForRoleAsync(id, ct)));
    }

    public async Task<AccessResult<AccessRoleDto>> CreateAsync(CreateAccessRoleRequest request, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesManage, ct);
        if (call.IsFailure)
            return call.Error!;

        var (scope, _, access) = call.Value;

        // Shape validation (FluentValidation Stage 4) after the authorization gate
        // above: CreateAccessRoleRequestValidator lifts AccessValidation's name and
        // description checks verbatim, in the same order with the same messages.
        // Permission entries stay with ValidatePermissions below: existence in the
        // catalog and allowance in this scope are catalog/business checks fused
        // into that helper's single pass, and splitting its empty-entry check out
        // would change which error surfaces first.
        var validation = await _createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return AccessErrors.Validation(validation.Errors[0].ErrorMessage);

        // The validator has already proven these pass; the helpers are re-run only
        // to obtain the cleaned (trimmed) values the rest of the method uses.
        AccessValidation.ValidateName(request.Name, out var name);
        AccessValidation.ValidateDescription(request.Description, out var description);

        var permissionError = AccessValidation.ValidatePermissions(request.Permissions, _catalog, out var permissions, scope);
        if (permissionError is not null)
            return permissionError;

        if (!AccessGuard.Holds(access, permissions))
            return AccessErrors.Escalation;

        var normalizedName = AccessValidation.NormalizeName(name!);
        // Audit A-17: protected system role names are reserved even when
        // provisioning has not created the system role yet.
        if (IsReservedRoleName(scope, normalizedName))
            return AccessErrors.Conflict("That role name is reserved for the system role.");
        AccessError? preCheckError = null;
        AccessRole? role = null;
        var outcome = await _unitOfWork.SaveWithAdvisoryLockAsync(
            $"access:roles:{scope.Type}:{scope.Id:N}",
            async innerCt =>
            {
                if (await _roles.CountAsync(scope, innerCt) >= _options.MaxRolesPerScope)
                {
                    preCheckError = AccessErrors.Conflict($"At most {_options.MaxRolesPerScope} roles are allowed.");
                    return;
                }

                if (await _roles.NameExistsAsync(scope, normalizedName, null, innerCt))
                {
                    preCheckError = AccessErrors.Conflict("A role with this name already exists.");
                    return;
                }

                role = new AccessRole
                {
                    Id = Guid.NewGuid(),
                    ScopeType = scope.Type,
                    ScopeId = scope.Id,
                    Name = name!,
                    NormalizedName = normalizedName,
                    Description = description,
                    CreatedAt = Now(),
                    ConcurrencyStamp = Guid.NewGuid()
                };
                foreach (var permission in permissions)
                    role.Permissions.Add(new AccessRolePermission { RoleId = role.Id, Permission = permission });

                _roles.Add(role);
                _audit.Record(scope, AccessAuditActions.RoleCreated, $"role: {role.Name}; permissions: {permissions.Count}");
            },
            ct);

        if (preCheckError is not null)
            return preCheckError;

        if (outcome.ToError() is { } saveError)
            return saveError;

        return AccessResult.Success(AccessMapper.ToDto(role!, 0));
    }

    public async Task<AccessResult<AccessRoleDto>> UpdateAsync(Guid id, UpdateAccessRoleRequest request, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesManage, ct);
        if (call.IsFailure)
            return call.Error!;

        var (scope, _, access) = call.Value;

        // Shape validation (FluentValidation Stage 4) after the authorization gate
        // above, at the same position the conditional helper calls occupied:
        // UpdateAccessRoleRequestValidator applies the name/description rules only
        // when the property is present, with the same limits and messages.
        var validation = await _updateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return AccessErrors.Validation(validation.Errors[0].ErrorMessage);

        // The validator has already proven these pass; the helpers are re-run only
        // to obtain the cleaned (trimmed) values the rest of the method uses.
        string? newName = null;
        if (request.Name is not null)
            AccessValidation.ValidateName(request.Name, out newName);

        string? newDescription = null;
        if (request.Description is not null)
            AccessValidation.ValidateDescription(request.Description, out newDescription);

        var role = await _roles.FindForUpdateAsync(scope, id, ct);
        if (role is null)
            return AccessErrors.NotFound("Role");

        if (request.ConcurrencyStamp == Guid.Empty)
            return AccessErrors.ConcurrencyStampRequired;
        if (request.ConcurrencyStamp != role.ConcurrencyStamp)
            return AccessErrors.SaveConflict;

        if (!AccessGuard.Holds(access, role.Permissions.Select(p => p.Permission)))
            return AccessErrors.Escalation;

        if (newName is not null
            && !IsProtectedRole(scope, role)
            && IsReservedRoleName(scope, AccessValidation.NormalizeName(newName)))
            return AccessErrors.Conflict("That role name is reserved for the system role.");

        if (newName is not null
            && IsProtectedRole(scope, role)
            && AccessValidation.NormalizeName(newName) != role.NormalizedName)
            return AccessErrors.Conflict($"The built-in {role.Name} role cannot be renamed.");

        var changes = new List<string>();
        if (newName is not null && newName != role.Name)
        {
            var normalized = AccessValidation.NormalizeName(newName);
            if (normalized != role.NormalizedName && await _roles.NameExistsAsync(scope, normalized, id, ct))
                return AccessErrors.Conflict("A role with this name already exists.");
            changes.Add($"name: {role.Name} -> {newName}");
        }
        if (request.Description is not null && newDescription != role.Description)
            changes.Add("description changed");

        var memberCount = await _assignments.CountForRoleAsync(id, ct);
        if (changes.Count == 0)
            return AccessResult.Success(AccessMapper.ToDto(role, memberCount));

        if (newName is not null)
        {
            role.Name = newName;
            role.NormalizedName = AccessValidation.NormalizeName(newName);
        }
        if (request.Description is not null)
            role.Description = newDescription;

        role.UpdatedAt = Now();
        role.ConcurrencyStamp = Guid.NewGuid();

        _audit.Record(scope, AccessAuditActions.RoleUpdated, $"role: {role.Name}; " + string.Join("; ", changes));

        _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, null);
        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        _cache.InvalidateScope(scope);
        return AccessResult.Success(AccessMapper.ToDto(role, memberCount));
    }

    public async Task<AccessResult<AccessRoleDto>> SetPermissionsAsync(
        Guid id, SetAccessRolePermissionsRequest request, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesManage, ct);
        if (call.IsFailure)
            return call.Error!;

        var (scope, _, access) = call.Value;

        // Service-boundary validation point (FluentValidation Stage 4). The
        // validator is deliberately rule-free (see
        // SetAccessRolePermissionsRequestValidator): the permission checks below
        // (ValidatePermissions — catalog existence and scope allowance) and the
        // concurrency-stamp check after the role load are retained verbatim.
        var validation = await _setPermissionsValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return AccessErrors.Validation(validation.Errors[0].ErrorMessage);

        var permissionError = AccessValidation.ValidatePermissions(request.Permissions, _catalog, out var wanted, scope);
        if (permissionError is not null)
            return permissionError;

        var role = await _roles.FindForUpdateAsync(scope, id, ct);
        if (role is null)
            return AccessErrors.NotFound("Role");

        if (request.ConcurrencyStamp == Guid.Empty)
            return AccessErrors.ConcurrencyStampRequired;
        if (request.ConcurrencyStamp != role.ConcurrencyStamp)
            return AccessErrors.SaveConflict;

        if (IsProtectedRole(scope, role))
            return AccessErrors.Conflict($"The built-in {role.Name} role is managed by the system; its permissions cannot be changed.");

        var current = role.Permissions.Select(p => p.Permission).ToList();
        if (!AccessGuard.Holds(access, current.Concat(wanted)))
            return AccessErrors.Escalation;

        var memberCount = await _assignments.CountForRoleAsync(id, ct);
        var added = wanted.Except(current).ToList();
        var removed = current.Except(wanted).ToList();
        if (added.Count == 0 && removed.Count == 0)
            return AccessResult.Success(AccessMapper.ToDto(role, memberCount));

        foreach (var link in role.Permissions.Where(p => removed.Contains(p.Permission)).ToList())
            role.Permissions.Remove(link);
        foreach (var permission in added)
            role.Permissions.Add(new AccessRolePermission { RoleId = role.Id, Permission = permission });

        role.UpdatedAt = Now();
        role.ConcurrencyStamp = Guid.NewGuid();

        _audit.Record(
            scope,
            AccessAuditActions.RolePermissionsChanged,
            $"role: {role.Name}; added: {string.Join(", ", added)}; removed: {string.Join(", ", removed)}");

        _unitOfWork.StageCacheInvalidation(scope.Type, scope.Id, null);
        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        _cache.InvalidateScope(scope);
        return AccessResult.Success(AccessMapper.ToDto(role, memberCount));
    }

    public async Task<AccessResult> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var call = await _guard.RequireAsync(AccessPermissionNames.RolesManage, ct);
        if (call.IsFailure)
            return call.Error!;

        var (scope, _, access) = call.Value;

        var role = await _roles.FindForUpdateAsync(scope, id, ct);
        if (role is null)
            return AccessErrors.NotFound("Role");

        if (!AccessGuard.Holds(access, role.Permissions.Select(p => p.Permission)))
            return AccessErrors.Escalation;

        if (IsProtectedRole(scope, role))
            return AccessErrors.Conflict($"The built-in {role.Name} role cannot be deleted.");

        var memberCount = await _assignments.CountForRoleAsync(id, ct);
        if (memberCount > 0)
            return AccessErrors.Conflict($"The role is held by {memberCount} person(s). Remove it from them first.");

        _roles.Remove(role);
        _audit.Record(scope, AccessAuditActions.RoleDeleted, $"role: {role.Name}");

        if ((await _unitOfWork.SaveAsync(ct)).ToError() is { } saveError)
            return saveError;

        return AccessResult.Success();
    }

    // The protected-role rule lives in AccessMapper.IsProtected (B8) so the
    // DTO flag and these guards can never disagree. The role row carries its
    // own scope type; the caller's scope is the same scope the role was
    // loaded from.
    private static bool IsReservedRoleName(AccessScope scope, string normalizedName)
        => (scope.Type == AccessScope.TenantType
                && normalizedName == AccessValidation.NormalizeName(AccessPlatformInvariants.TenantOwnerRoleName))
            || (scope.Type == AccessScope.PlatformType
                && normalizedName == AccessValidation.NormalizeName(AccessPlatformInvariants.AdministratorRoleName));

    private static bool IsProtectedRole(AccessScope scope, AccessRole role)
        => AccessMapper.IsProtected(role);

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
