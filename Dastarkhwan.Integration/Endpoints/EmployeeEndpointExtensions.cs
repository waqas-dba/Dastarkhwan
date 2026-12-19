using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Models;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Endpoints;
using Dastarkhwan.Integration.Onboarding;
using Dastarkhwan.Integration.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// D-154 employee management orchestration, composed in Integration over
/// the modules' public contracts only (Identity provisioner, Tenant
/// trusted membership paths, Access assignment core, Store branch/limit
/// readers). Never IBranchResolver (DI-cycle lesson).
///
/// Levels (backend-enforced):
/// - Owner / Business Manager (tenant level): fresh tenants.members.manage
///   AND access.assignments.manage in tenant scope — all branches, branch
///   roles; Business Manager role itself is granted via the existing
///   tenant assignment API (Owner only in practice: subset + owner guards).
/// - Branch Manager: fresh access.assignments.manage held IN the target
///   branch scope — only own branch(es), branch roles subset of own
///   delegation; deactivate/update only employees solely in own
///   branch(es); multi-branch removal removes only own-branch access.
/// Every lifecycle endpoint (create, update, deactivate, reactivate,
/// remove, remove-from-branch, activation reissue) resolves tenant
/// level as that same pair — never one permission alone (audit F-01).
/// Self-update is display-name only: changing one's own login mobile
/// requires manager authority (A-M1, see UpdateAsync).
/// Seat limit (store.max_employees_per_branch) is pre-checked here and
/// enforced atomically in Access assignment core.
/// </summary>
public static class EmployeeEndpointExtensions
{
    public sealed record EmployeeBranchDto(
        Guid BranchId, string? BranchName, IReadOnlyList<EmployeeRoleDto> Roles);
    public sealed record EmployeeRoleDto(Guid Id, string Name);
    /// <summary>IsTenantPeerManager / IsBranchPeerManager are
    /// actor-relative (review M6 residual): true only for a non-owner
    /// actor looking at someone else, so the UI can hide lifecycle
    /// actions CanManageTargetAsync would deny instead of offering a
    /// guaranteed 403. Tenant peer = holds tenant roles granting BOTH
    /// tenants.members.manage and access.assignments.manage (denied to
    /// every non-owner actor at every level). Branch peer = holds, in
    /// ANY branch, a role named "Branch Manager" or granting
    /// access.assignments.manage (denied to branch-level actors only;
    /// a tenant-level Business Manager may still manage them — hence
    /// two flags, not one). Owner targets carry both false: IsOwner
    /// already carries that rule. Suspended members whose assignment
    /// rows were deleted carry false, matching the guards (reactivate
    /// restores no roles).</summary>
    public sealed record EmployeeDto(
        Guid UserId, string? DisplayName, string? Email, string? Mobile,
        string Status, bool IsOwner, IReadOnlyList<EmployeeBranchDto> Branches,
        bool IsTenantPeerManager = false, bool IsBranchPeerManager = false);
    public sealed record CreateEmployeeRequest(
        string DisplayName, string Email, string Mobile, Guid BranchId, Guid RoleId);
    public sealed record CreateEmployeeResponse(
        EmployeeDto Employee, bool ReusedExistingAccount,
        string? ActivationToken, DateTime? ActivationExpiresAt);
    public sealed record UpdateEmployeeRequest(string? DisplayName, string? Mobile);
    public sealed record ActivationLinkResponse(string ActivationToken, DateTime ActivationExpiresAt);

    private sealed record Deps(
        IAccessCurrentUser Actor, IBranchAccessGuard Guard, IAccessService Access,
        IAccessAssignmentService Assignments, IAccessMaintenance Maintenance,
        IBranchScopeValidator Validator, ITenantMembershipReader Members,
        ITenantMembershipService Memberships, ITenantMembershipQuery MembershipQuery,
        IEmployeeAccountProvisioner Provisioner, IUserContactReader Contacts,
        IUserLookupReader Lookup, IStoreBranchScopeReader Branches,
        IStoreBranchFactsReader BranchFacts, IBranchEmployeeLimitPort Limits);

    private static IResult Problem(string module, string code, string message, int status,
        IReadOnlyDictionary<string, object?>? ext = null)
        => CanonicalProblem.Create(module, code, message, status, ext);
    private static IResult Denied() => Problem("access", "access.denied",
        "You do not have permission to do this.", StatusCodes.Status403Forbidden);
    private static IResult NotFound(string what) => Problem("employee", "not_found",
        $"{what} was not found.", StatusCodes.Status404NotFound);
    private static IResult Validation(string message) => Problem("employee", "validation.failed",
        message, StatusCodes.Status400BadRequest);
    // OB-09: every field error in one round-trip; detail = first message.
    private static IResult Validation(FluentValidation.Results.ValidationResult validation)
        => Problem("employee", "validation.failed",
            validation.Errors[0].ErrorMessage, StatusCodes.Status400BadRequest,
            CanonicalProblem.ErrorsExtension(validation));
    private static IResult Conflict(string code, string message) => Problem("employee", code,
        message, StatusCodes.Status409Conflict);

    private static IResult FromAccessError(AccessError error)
        => Problem("access", error.Code, error.Message, error.Kind switch
        {
            AccessErrorKind.NotFound => StatusCodes.Status404NotFound,
            AccessErrorKind.Conflict => StatusCodes.Status409Conflict,
            AccessErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            AccessErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status400BadRequest
        }, CanonicalProblem.WithFieldErrors(error.Extensions,
            error.FieldErrors?.Select(e => (e.Field, e.Message))));

    private static IResult FromTenantError(TenantError error)
        => Problem("tenant", error.Code, error.Message, error.Kind switch
        {
            TenantErrorKind.NotFound => StatusCodes.Status404NotFound,
            TenantErrorKind.Conflict => StatusCodes.Status409Conflict,
            TenantErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            TenantErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status400BadRequest
        }, CanonicalProblem.ErrorsExtension(
            error.FieldErrors?.Select(e => (e.Field, e.Message))));

    public static IEndpointRouteBuilder MapEmployees(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/tenants/{tenantId:guid}/employees")
            .WithTags("Employees")
            .ScopeToRouteTenant("tenantId")
            .RequireAuthorization();

        // OB-05: inviting/creating an employee requires a verified email.
        group.MapPost("/", CreateAsync).RequireVerifiedEmail()
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapGet("/", ListAsync);
        group.MapPatch("/{userId:guid}", UpdateAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapPost("/{userId:guid}/deactivate", DeactivateAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapPost("/{userId:guid}/reactivate", ReactivateAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapPost("/{userId:guid}/activation-link", ReissueAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapDelete("/{userId:guid}", RemoveAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        group.MapDelete("/{userId:guid}/branches/{branchId:guid}", RemoveFromBranchAsync)
            .RequireRateLimiting(TenantEndpointExtensions.TenantWritePolicy);
        return app;
    }

    // ---- authorization levels ----

    private static async Task<bool> TenantLevelAsync(Deps d, CancellationToken ct)
        => await d.Guard.HasTenantPermissionAsync(TenantPermissionNames.MembersManage, fresh: true, ct)
           && await d.Guard.HasTenantPermissionAsync("access.assignments.manage", fresh: true, ct);

    /// <summary>Branch-manager level: assignments.manage held in that
    /// branch's own scope (a tenant-wide grant alone does not make a
    /// branch manager; tenant level is checked separately).</summary>
    private static async Task<bool> BranchLevelAsync(
        Deps d, Guid actorId, Guid branchId, string permission, bool fresh, CancellationToken ct)
    {
        if (!await d.Guard.HasPermissionForBranchAsync(branchId, permission, fresh, ct))
            return false;
        var branchAccess = fresh
            ? await d.Access.GetFreshAccessAsync(actorId, AccessScope.ForBranch(branchId), ct)
            : await d.Access.GetAccessAsync(actorId, AccessScope.ForBranch(branchId), ct);
        return branchAccess.Has(permission);
    }

    private static async Task<HashSet<string>> EffectivePermissionsAsync(
        Deps d, Guid tenantId, Guid actorId, Guid branchId, CancellationToken ct)
    {
        var tenant = await d.Access.GetFreshAccessAsync(actorId, AccessScope.ForTenant(tenantId), ct);
        var branch = await d.Access.GetFreshAccessAsync(actorId, AccessScope.ForBranch(branchId), ct);
        return tenant.Permissions.Concat(branch.Permissions).ToHashSet(StringComparer.Ordinal);
    }

    // ---- composition helpers ----

    private sealed record BranchAssignments(
        Guid BranchId, IReadOnlyList<ScopeAssignmentDto> Rows);

    private static async Task<IReadOnlyList<BranchAssignments>> LoadAssignmentsAsync(
        Deps d, Guid tenantId, Guid? onlyBranchId, CancellationToken ct)
    {
        var branchIds = onlyBranchId is { } one
            ? new[] { one }
            : (await d.Branches.ListBranchIdsAsync(tenantId, ct)).ToArray();
        var result = new List<BranchAssignments>();
        foreach (var branchId in branchIds)
            result.Add(new BranchAssignments(branchId,
                await d.Access.ListScopeAssignmentsAsync(AccessScope.ForBranch(branchId), ct)));
        return result;
    }

    private static List<EmployeeBranchDto> BranchesFor(
        EmployeeMemberInfo member, IReadOnlyList<BranchAssignments> assignments,
        IReadOnlyDictionary<Guid, string> branchNames)
    {
        var branches = new List<EmployeeBranchDto>();
        if (member.SuspendedAt is not null)
            return branches;
        foreach (var branch in assignments)
        {
            var roles = branch.Rows
                .Where(r => r.UserId == member.UserId
                    && r.MembershipGeneration == member.MembershipGeneration)
                .Select(r => new EmployeeRoleDto(r.RoleId, r.RoleName))
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (roles.Count > 0)
                branches.Add(new EmployeeBranchDto(branch.BranchId,
                    branchNames.GetValueOrDefault(branch.BranchId), roles));
        }
        return branches;
    }

    private static async Task<Dictionary<Guid, string>> BranchNamesAsync(
        Deps d, Guid tenantId, IReadOnlyList<BranchAssignments> assignments, CancellationToken ct)
    {
        var ids = assignments.Select(a => a.BranchId).ToList();
        if (ids.Count == 0) return new Dictionary<Guid, string>();
        var facts = await d.BranchFacts.GetBranchFactsAsync(tenantId, ids, ct);
        return facts.ToDictionary(f => f.BranchId, f => f.Name);
    }

    private static string StatusOf(EmployeeMemberInfo member, EmployeeAccountState? state)
        => member.SuspendedAt is not null || state is { IsActive: false }
            ? "suspended"
            : state is { EmailConfirmed: false } ? "pending" : "active";

    private static async Task<EmployeeDto?> BuildEmployeeAsync(
        Deps d, Guid tenantId, Guid actorId, Guid userId, bool showContacts,
        CancellationToken ct, EmployeeMemberInfo? knownMember = null)
    {
        var member = knownMember ?? (await d.Members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null) return null;
        var assignments = await LoadAssignmentsAsync(d, tenantId, null, ct);
        var names = await BranchNamesAsync(d, tenantId, assignments, ct);
        var contact = await d.Contacts.GetContactAsync(userId, ct);
        var states = await d.Provisioner.GetStatesAsync(new[] { userId }, ct);
        var peer = (await PeerFlagsAsync(
            d, tenantId, actorId, new[] { member }, assignments, ct))[userId];
        return new EmployeeDto(userId, contact?.DisplayName,
            showContacts ? contact?.Email : null,
            showContacts ? contact?.PhoneNumber : null,
            StatusOf(member, states.GetValueOrDefault(userId)),
            member.IsOwner, BranchesFor(member, assignments, names),
            peer.Tenant, peer.Branch);
    }

    private static async Task<int> UsedSeatsAsync(
        Deps d, Guid tenantId, Guid branchId, CancellationToken ct)
    {
        var rows = await d.Access.ListScopeAssignmentsAsync(AccessScope.ForBranch(branchId), ct);
        var used = 0;
        foreach (var userRows in rows.GroupBy(r => r.UserId))
        {
            var member = await d.Members.FindFreshAsync(tenantId, userRows.Key, ct);
            if (member is not null
                && userRows.Any(r => r.MembershipGeneration == member.MembershipGeneration))
                used++;
        }
        return used;
    }

    private static async Task<bool> IsEffectiveHolderAsync(
        Deps d, Guid tenantId, Guid branchId, Guid userId, CancellationToken ct)
    {
        var member = await d.Members.FindFreshAsync(tenantId, userId, ct);
        if (member is null) return false;
        var rows = await d.Access.ListScopeAssignmentsAsync(AccessScope.ForBranch(branchId), ct);
        return rows.Any(r => r.UserId == userId
            && r.MembershipGeneration == member.MembershipGeneration);
    }

    /// <summary>Branches where the employee effectively holds roles.</summary>
    private static async Task<List<Guid>> EmployeeBranchIdsAsync(
        Deps d, Guid tenantId, EmployeeMemberInfo member, CancellationToken ct)
    {
        var assignments = await LoadAssignmentsAsync(d, tenantId, null, ct);
        return assignments
            .Where(b => member.SuspendedAt is null && b.Rows.Any(r =>
                r.UserId == member.UserId
                && r.MembershipGeneration == member.MembershipGeneration))
            .Select(b => b.BranchId).ToList();
    }

    /// <summary>Branch-manager sole-branch rule for deactivate/update:
    /// employee assigned only to branches the actor manages (or to no
    /// branch at all is NOT branch-manager territory).</summary>
    private static async Task<bool> BranchManagerSoleAsync(
        Deps d, Guid tenantId, Guid actorId, EmployeeMemberInfo member, CancellationToken ct)
    {
        var branchIds = await EmployeeBranchIdsAsync(d, tenantId, member, ct);
        if (branchIds.Count == 0) return false;
        foreach (var branchId in branchIds)
            if (!await BranchLevelAsync(d, actorId, branchId, "access.assignments.manage", fresh: true, ct))
                return false;
        return true;
    }

    /// <summary>Branch managers manage Cashier/Waiter/Kitchen only —
    /// never a peer. Peer is judged by permission content, not role
    /// name alone (review M2): any branch role granting
    /// access.assignments.manage makes its holder a peer, so a renamed
    /// or cloned Branch Manager role cannot evade the guard.</summary>
    private static async Task<bool> HoldsBranchManagerRoleAsync(
        Deps d, Guid tenantId, EmployeeMemberInfo member, CancellationToken ct)
    {
        var assignments = await LoadAssignmentsAsync(d, tenantId, null, ct);
        var peers = await BranchPeerUserIdsAsync(
            d, new[] { member }, assignments, ct);
        return peers.Contains(member.UserId);
    }

    /// <summary>Every branch peer among <paramref name="members"/>:
    /// holds, in any branch (current membership generation), a role
    /// named "Branch Manager" or granting access.assignments.manage.
    /// One definition shared by the CanManageTargetAsync guard and
    /// the actor-relative DTO flags, so they cannot diverge.</summary>
    private static async Task<HashSet<Guid>> BranchPeerUserIdsAsync(
        Deps d, IReadOnlyList<EmployeeMemberInfo> members,
        IReadOnlyList<BranchAssignments> assignments, CancellationToken ct)
    {
        var generationByUser = members.ToDictionary(
            m => m.UserId, m => m.MembershipGeneration);
        var peers = new HashSet<Guid>();
        foreach (var branch in assignments)
        {
            var held = branch.Rows.Where(r =>
                generationByUser.TryGetValue(r.UserId, out var generation)
                && r.MembershipGeneration == generation).ToList();
            if (held.Count == 0) continue;
            foreach (var row in held.Where(r => string.Equals(
                         r.RoleName, "Branch Manager", StringComparison.OrdinalIgnoreCase)))
                peers.Add(row.UserId);
            var roles = await d.Access.ListRolesAsync(
                AccessScope.ForBranch(branch.BranchId), ct);
            var managing = roles
                .Where(r => r.Permissions.Contains("access.assignments.manage"))
                .Select(r => r.Id).ToHashSet();
            foreach (var row in held.Where(r => managing.Contains(r.RoleId)))
                peers.Add(row.UserId);
        }
        return peers;
    }

    /// <summary>Tenant-level peer (Business Manager): holds a tenant
    /// role granting BOTH tenants.members.manage and
    /// access.assignments.manage — the tenant-level pair — judged by
    /// permission content over assignment rows (not effective access,
    /// so a suspended member whose rows remain is still detected;
    /// suspend normally deletes the rows and reactivate restores no
    /// roles, so the owner guard is the operative reactivate check).</summary>
    private static async Task<bool> IsTenantLevelPeerAsync(
        Deps d, Guid tenantId, Guid userId, CancellationToken ct)
        => (await TenantPeerUserIdsAsync(d, tenantId, ct)).Contains(userId);

    /// <summary>Every tenant-level peer: held tenant roles jointly
    /// grant BOTH tenants.members.manage and
    /// access.assignments.manage. One definition shared by the
    /// CanManageTargetAsync guard and the DTO flags.</summary>
    private static async Task<HashSet<Guid>> TenantPeerUserIdsAsync(
        Deps d, Guid tenantId, CancellationToken ct)
    {
        var rows = await d.Access.ListScopeAssignmentsAsync(
            AccessScope.ForTenant(tenantId), ct);
        if (rows.Count == 0) return new HashSet<Guid>();
        var roles = await d.Access.ListRolesAsync(AccessScope.ForTenant(tenantId), ct);
        var permissionsByRole = roles.ToDictionary(
            r => r.Id, r => r.Permissions);
        var peers = new HashSet<Guid>();
        foreach (var held in rows.GroupBy(r => r.UserId))
        {
            var permissions = held
                .SelectMany(r => permissionsByRole.TryGetValue(r.RoleId, out var p)
                    ? p : Enumerable.Empty<string>())
                .ToHashSet(StringComparer.Ordinal);
            if (permissions.Contains(TenantPermissionNames.MembersManage)
                && permissions.Contains("access.assignments.manage"))
                peers.Add(held.Key);
        }
        return peers;
    }

    private sealed record PeerFlags(bool Tenant, bool Branch);

    /// <summary>Actor-relative DTO peer flags (see EmployeeDto):
    /// owner actor, self and owner targets always false/false.</summary>
    private static async Task<IReadOnlyDictionary<Guid, PeerFlags>> PeerFlagsAsync(
        Deps d, Guid tenantId, Guid actorId,
        IReadOnlyList<EmployeeMemberInfo> members,
        IReadOnlyList<BranchAssignments>? allAssignments, CancellationToken ct)
    {
        var result = members.ToDictionary(
            m => m.UserId, _ => new PeerFlags(false, false));
        if (await ActorIsOwnerAsync(d, tenantId, actorId, ct))
            return result;
        var tenantPeers = await TenantPeerUserIdsAsync(d, tenantId, ct);
        var branchPeers = await BranchPeerUserIdsAsync(d, members,
            allAssignments ?? await LoadAssignmentsAsync(d, tenantId, null, ct), ct);
        foreach (var member in members)
            if (member.UserId != actorId && !member.IsOwner)
                result[member.UserId] = new PeerFlags(
                    tenantPeers.Contains(member.UserId),
                    branchPeers.Contains(member.UserId));
        return result;
    }

    private static async Task<bool> ActorIsOwnerAsync(
        Deps d, Guid tenantId, Guid actorId, CancellationToken ct)
        => (await d.Members.FindFreshAsync(tenantId, actorId, ct))?.IsOwner == true;

    /// <summary>Review M1/M3 target guard, shared by reissue,
    /// create-reuse, update, deactivate, remove and reactivate:
    /// - owner target: only an owner actor (self excepted);
    /// - tenant-level actor (Business Manager): never a tenant-level
    ///   peer;
    /// - branch-level actor: sole-branch employee only, never a
    ///   branch peer, never a tenant-level peer, and every branch
    ///   role the employee holds must be within the actor's subset.
    /// Self is excepted from peer checks (self lifecycle is blocked
    /// separately where it matters).</summary>
    private static async Task<bool> CanManageTargetAsync(
        Deps d, Guid tenantId, Guid actorId, EmployeeMemberInfo member,
        bool tenantLevel, CancellationToken ct)
    {
        if (actorId == member.UserId)
            return true;
        if (member.IsOwner)
            return await ActorIsOwnerAsync(d, tenantId, actorId, ct);
        if (await ActorIsOwnerAsync(d, tenantId, actorId, ct))
            return true;
        if (await IsTenantLevelPeerAsync(d, tenantId, member.UserId, ct))
            return false;
        if (tenantLevel)
            return true;
        if (!await BranchManagerSoleAsync(d, tenantId, actorId, member, ct)
            || await HoldsBranchManagerRoleAsync(d, tenantId, member, ct))
            return false;
        foreach (var branchId in await EmployeeBranchIdsAsync(d, tenantId, member, ct))
        {
            var effective = await EffectivePermissionsAsync(
                d, tenantId, actorId, branchId, ct);
            var roles = await d.Assignments.GetRolesInScopeAsync(
                AccessScope.ForBranch(branchId), member.UserId, ct);
            if (roles.IsSuccess
                && !roles.Value.SelectMany(r => r.Permissions).All(effective.Contains))
                return false;
        }
        return true;
    }

    // ---- create ----

    private static async Task<IResult> CreateAsync(
        Guid tenantId, CreateEmployeeRequest request, HttpContext http,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        IValidator<CreateEmployeeRequest> createValidator,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (request is null)
            return Validation("Send the employee's details.");
        // Early coded format validation (01 §4.12): identity rules for
        // name/email/PK mobile before branch/role/seat work; the
        // provisioner re-checks authoritatively.
        var shape = await createValidator.ValidateAsync(request, ct);
        if (!shape.IsValid)
            return Validation(shape);
        var branchInfo = await validator.ValidateAsync(tenantId, request.BranchId, ct);
        if (branchInfo is null)
            return NotFound("Branch");
        if (branchInfo.IsClosed)
            return Conflict("employee.branch_closed",
                "This branch is closed. Choose an open branch.");

        var tenantLevel = await TenantLevelAsync(d, ct);
        if (!tenantLevel
            && !await BranchLevelAsync(d, actorId, request.BranchId, "access.assignments.manage", fresh: true, ct))
            return Denied();

        await maintenance.ProvisionScopeAsync(AccessScope.ForBranch(request.BranchId), ct);
        var role = (await access.ListRolesAsync(AccessScope.ForBranch(request.BranchId), ct))
            .FirstOrDefault(r => r.Id == request.RoleId);
        if (role is null)
            return NotFound("Role");
        if (role.IsProtected)
            return Denied();
        // Branch-level actors never grant an assignment-managing role
        // (Branch Manager or any clone/rename of it — permission
        // content, review M2).
        if (!tenantLevel
            && (string.Equals(role.Name, "Branch Manager", StringComparison.OrdinalIgnoreCase)
                || role.Permissions.Contains("access.assignments.manage")))
            return Denied();
        var effective = await EffectivePermissionsAsync(d, tenantId, actorId, request.BranchId, ct);
        if (!role.Permissions.All(effective.Contains))
            return Problem("access", "access.escalation",
                "You can only give or change permissions that you hold yourself.",
                StatusCodes.Status403Forbidden);

        // Seat pre-check before creating an account. An existing
        // effective holder (resumable retry / role addition) is exempt:
        // assignment core never blocks existing holders.
        var limit = await limits.ResolveAsync(request.BranchId, ct);
        if (!limit.IsUnlimited)
        {
            var existing = string.IsNullOrWhiteSpace(request.Email)
                ? null : await lookup.FindByIdentifierAsync(request.Email.Trim(), ct);
            var alreadyHolder = existing is not null
                && await IsEffectiveHolderAsync(d, tenantId, request.BranchId, existing.UserId, ct);
            if (!alreadyHolder)
            {
                var used = await UsedSeatsAsync(d, tenantId, request.BranchId, ct);
                if (used >= limit.Limit)
                    return limit.Limit <= 0
                        ? Problem("access", "access.employees_not_entitled",
                            "Your plan does not include branch employees. Choose a plan under Plan & bills.",
                            StatusCodes.Status403Forbidden,
                            new Dictionary<string, object?> { ["used"] = used, ["limit"] = 0 })
                        : Problem("access", "access.employee_limit_reached",
                            "Your employee limit for this branch has been reached.",
                            StatusCodes.Status409Conflict,
                            new Dictionary<string, object?> { ["used"] = used, ["limit"] = limit.Limit });
            }
        }

        var provisioned = await provisioner.ProvisionAsync(
            request.DisplayName ?? string.Empty, request.Email ?? string.Empty,
            request.Mobile ?? string.Empty, actorId, tenantId, ct);
        string? activationToken = null;
        DateTime? activationExpiresAt = null;
        var reused = true;
        switch (provisioned.Status)
        {
            case EmployeeProvisionStatus.ValidationFailed:
                return Validation(provisioned.Message ?? "Check the employee details.");
            case EmployeeProvisionStatus.ContactConflict:
                return Conflict("employee.contact_conflict",
                    provisioned.Message ?? "The email and mobile do not belong to the same account. Check the details.");
            case EmployeeProvisionStatus.InactiveAccount:
                return Conflict("employee.account_inactive",
                    provisioned.Message ?? "This account cannot be added.");
            case EmployeeProvisionStatus.Created:
                reused = false;
                activationToken = provisioned.ActivationToken;
                activationExpiresAt = provisioned.ActivationExpiresAt;
                break;
            case EmployeeProvisionStatus.ReusedPending:
            {
                // Takeover guard: a link is (re)issued only for a person
                // already a pending member of THIS tenant.
                var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
                    .FirstOrDefault(m => m.UserId == provisioned.UserId);
                if (member is null)
                    return Conflict("employee.account_exists_unconfirmed",
                        "An account with these details exists but is not verified. Ask the person to verify their email, then add them.");
                if (member.SuspendedAt is not null)
                    return Conflict("employee.suspended",
                        "This employee is deactivated. Reactivate them instead of adding them again.");
                // Review M1: reissuing through create-reuse is the
                // same takeover surface as the reissue endpoint —
                // same sole-branch/peer/owner target guard.
                if (!await CanManageTargetAsync(
                        d, tenantId, actorId, member, tenantLevel, ct))
                    return Denied();
                var link = await provisioner.ReissueActivationAsync(
                    provisioned.UserId!.Value, actorId, tenantId, ct);
                activationToken = link?.Token;
                activationExpiresAt = link?.ExpiresAt;
                break;
            }
            case EmployeeProvisionStatus.ReusedActive:
            {
                // No link is issued, but create still assigns a branch
                // role: a non-owner never assigns one to the owner or
                // a tenant-level peer, and a branch-level actor never
                // to a branch peer.
                var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
                    .FirstOrDefault(m => m.UserId == provisioned.UserId);
                if (member is not null && actorId != member.UserId
                    && !await ActorIsOwnerAsync(d, tenantId, actorId, ct)
                    && (member.IsOwner
                        || await IsTenantLevelPeerAsync(d, tenantId, member.UserId, ct)
                        || (!tenantLevel
                            && await HoldsBranchManagerRoleAsync(d, tenantId, member, ct))))
                    return Denied();
                break;
            }
        }
        var userId = provisioned.UserId!.Value;
        var wasMember = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .Any(m => m.UserId == userId && m.SuspendedAt is null);

        var added = await memberships.AddEmployeeMemberTrustedAsync(tenantId, userId, ct);
        if (added.IsFailure)
            return FromTenantError(added.Error!);

        // Merge with existing branch roles (never strip other roles);
        // seat check inside assignment core is the atomic authority.
        var currentRoles = await assignments.GetRolesInScopeAsync(
            AccessScope.ForBranch(request.BranchId), userId, ct);
        var wanted = (currentRoles.IsSuccess
                ? currentRoles.Value.Select(r => r.Id) : Enumerable.Empty<Guid>())
            .Append(request.RoleId).Distinct().ToList();
        var assigned = await assignments.SetRolesInScopeAsync(
            AccessScope.ForBranch(request.BranchId), actorId, effective, userId,
            new SetAccessUserRolesRequest { RoleIds = wanted }, ct);
        if (assigned.IsFailure)
            return FromAccessError(assigned.Error!);

        var employee = await BuildEmployeeAsync(d, tenantId, actorId, userId, showContacts: true, ct);
        http.Response.Headers.CacheControl = "no-store";
        var response = new CreateEmployeeResponse(
            employee!, reused, activationToken, activationExpiresAt);
        return wasMember && reused
            ? Results.Ok(response)
            : Results.Created($"/tenants/{tenantId}/employees/{userId}", response);
    }

    // ---- list ----

    private static async Task<IResult> ListAsync(
        Guid tenantId, Guid? branchId,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (branchId is { } bid && await validator.ValidateAsync(tenantId, bid, ct) is null)
            return NotFound("Branch");

        var tenantRead = await guard.HasTenantPermissionAsync(
            TenantPermissionNames.MembersRead, fresh: false, ct);
        if (!tenantRead)
        {
            // Branch level: branch filter required, own branch only,
            // contacts withheld (tenant members.read only).
            if (branchId is not { } only
                || !await BranchLevelAsync(d, actorId, only, "access.assignments.read", fresh: false, ct))
                return Denied();
        }

        var allMembers = await members.ListEmployeeMembersAsync(tenantId, ct);
        // Peer flags judge branch roles in ANY branch (a peer manager
        // at another branch is still denied to a branch-level actor),
        // so load every branch once and filter for the DTO branches.
        var allAssignments = await LoadAssignmentsAsync(d, tenantId, null, ct);
        var assignmentsByBranch = branchId is { } onlyBranch
            ? allAssignments.Where(a => a.BranchId == onlyBranch).ToList()
            : allAssignments;
        var peerFlags = await PeerFlagsAsync(
            d, tenantId, actorId, allMembers, allAssignments, ct);
        // Branch names need every branch the DTO may reference; when a
        // filter is set that is just the filtered branch.
        var names = await BranchNamesAsync(d, tenantId, assignmentsByBranch, ct);
        var contactMap = await contacts.GetContactsAsync(
            allMembers.Select(m => m.UserId).ToList(), ct);
        var states = await provisioner.GetStatesAsync(
            allMembers.Select(m => m.UserId).ToList(), ct);

        var result = new List<EmployeeDto>();
        foreach (var member in allMembers)
        {
            var employeeBranches = BranchesFor(member, assignmentsByBranch, names);
            if (branchId is not null && employeeBranches.Count == 0)
                continue;
            contactMap.TryGetValue(member.UserId, out var contact);
            var peer = peerFlags[member.UserId];
            result.Add(new EmployeeDto(member.UserId, contact?.DisplayName,
                tenantRead ? contact?.Email : null,
                tenantRead ? contact?.PhoneNumber : null,
                StatusOf(member, states.GetValueOrDefault(member.UserId)),
                member.IsOwner, employeeBranches, peer.Tenant, peer.Branch));
        }
        return Results.Ok(result
            .OrderBy(e => e.DisplayName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.UserId).ToList());
    }

    // ---- update details ----

    private static async Task<IResult> UpdateAsync(
        Guid tenantId, Guid userId, UpdateEmployeeRequest request,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        IValidator<UpdateEmployeeRequest> updateValidator,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (request is null || (request.DisplayName is null && request.Mobile is null))
            return Validation("Send a name or a mobile number to update.");
        var shape = await updateValidator.ValidateAsync(request, ct);
        if (!shape.IsValid)
            return Validation(shape);
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null)
            return NotFound("Employee");
        var tenantLevel = await TenantLevelAsync(d, ct);
        if (!await CanManageTargetAsync(d, tenantId, actorId, member, tenantLevel, ct))
            return Denied();

        // A-M1: CanManageTargetAsync excepts self from peer checks, so
        // without this leg ANY member (e.g. a Cashier) could change
        // their own login mobile through this manager endpoint. The
        // mobile is a sign-in identity: changing it requires manager
        // authority (tenant level, owner, or branch manager of every
        // branch the actor belongs to — the same sole-branch rule
        // branch managers are held to for others). Self may still
        // edit their display name (the FE edit dialog is manager-page
        // only and omits an unchanged/withheld mobile, so no existing
        // journey needs self-mobile here). Resubmitting the current
        // number is not a change and is dropped, not denied.
        var mobile = request.Mobile;
        if (actorId == userId && mobile is not null)
        {
            var current = await contacts.GetContactAsync(userId, ct);
            if (SameMobile(current?.PhoneNumber, mobile))
                mobile = null;
            else if (!tenantLevel
                     && !await ActorIsOwnerAsync(d, tenantId, actorId, ct)
                     && !await BranchManagerSoleAsync(d, tenantId, actorId, member, ct))
                return Problem("employee", "employee.mobile_manager_only",
                    "Your mobile number is used to sign in, so only the owner or a manager can change it. Ask them to update it for you.",
                    StatusCodes.Status403Forbidden);
            if (mobile is null && request.DisplayName is null)
            {
                var unchanged = await BuildEmployeeAsync(
                    d, tenantId, actorId, userId, showContacts: tenantLevel, ct);
                return Results.Ok(unchanged);
            }
        }

        // Shared-account guard: name/mobile are global identity facts.
        // Only pending employees or people whose sole active membership
        // is this tenant may be edited here.
        var states = await provisioner.GetStatesAsync(new[] { userId }, ct);
        var pending = states.TryGetValue(userId, out var state) && !state.EmailConfirmed;
        if (!pending)
        {
            var summaries = await membershipQuery.ListForUserAsync(userId, ct);
            if (summaries.Count(s => s.IsActive) > 1)
                return Conflict("employee.contact_shared",
                    "This person also belongs to another business, so their name and mobile cannot be changed here.");
        }
        var updated = await provisioner.UpdateDetailsAsync(
            userId, request.DisplayName, mobile, actorId, ct);
        if (updated.IsFailure)
        {
            var e = updated.Error!;
            return Problem("employee", e.Code, e.Message, e.Kind switch
            {
                CoreKit.Identity.Common.IdentityErrorKind.Conflict => StatusCodes.Status409Conflict,
                CoreKit.Identity.Common.IdentityErrorKind.NotFound => StatusCodes.Status404NotFound,
                _ => StatusCodes.Status400BadRequest
            });
        }
        var employee = await BuildEmployeeAsync(d, tenantId, actorId, userId, showContacts: tenantLevel, ct);
        return Results.Ok(employee);
    }

    /// <summary>A-M1: PK mobile equality across the spellings the
    /// validator accepts (03…, +92 3…, 0092 3…), so resubmitting the
    /// current number is recognised as no change. Stored mobiles are
    /// already normalized by Identity; this only canonicalises for
    /// comparison, never for storage.</summary>
    private static bool SameMobile(string? current, string candidate)
    {
        static string Canonical(string? value)
        {
            var digits = new string((value ?? string.Empty).Where(char.IsDigit).ToArray());
            if (digits.StartsWith("0092", StringComparison.Ordinal))
                return "0" + digits[4..];
            if (digits.Length == 12 && digits.StartsWith("92", StringComparison.Ordinal))
                return "0" + digits[2..];
            return digits;
        }
        var a = Canonical(current);
        return a.Length > 0 && a == Canonical(candidate);
    }

    // ---- deactivate / reactivate / remove ----

    private static async Task<IResult> DeactivateAsync(
        Guid tenantId, Guid userId,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (actorId == userId)
            return Problem("employee", "employee.self_deactivate",
                "You cannot deactivate yourself.", StatusCodes.Status403Forbidden);
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null)
            return NotFound("Employee");
        var tenantLevel = await TenantLevelAsync(d, ct);
        // Review M3: a Business Manager never deactivates a peer
        // Business Manager or the owner; branch level keeps the
        // sole-branch/peer/subset rule (shared guard).
        if (!await CanManageTargetAsync(d, tenantId, actorId, member, tenantLevel, ct))
            return Denied();
        var result = await memberships.SuspendEmployeeTrustedAsync(tenantId, userId, actorId, ct);
        if (result.IsFailure)
            return FromTenantError(result.Error!);
        await provisioner.RevokeActivationAsync(userId, tenantId, ct);
        var employee = await BuildEmployeeAsync(d, tenantId, actorId, userId, showContacts: tenantLevel, ct);
        return Results.Ok(employee);
    }

    private static async Task<IResult> ReactivateAsync(
        Guid tenantId, Guid userId,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        // Tenant level only — the same fresh members.manage AND
        // assignments.manage pair as create (audit F-01: a
        // members.manage-only custom role must not get lifecycle
        // actions create would deny it); branch managers reissue
        // activation links but do not reactivate suspended employees.
        if (!await TenantLevelAsync(d, ct))
            return Denied();
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null)
            return NotFound("Employee");
        // Review M3: never reactivate the owner (restores owner-role
        // sync) or a tenant-level peer unless the actor is owner.
        if (!await CanManageTargetAsync(d, tenantId, actorId, member, tenantLevel: true, ct))
            return Denied();
        var result = await memberships.ReactivateEmployeeTrustedAsync(tenantId, userId, ct);
        if (result.IsFailure)
            return FromTenantError(result.Error!);
        var employee = await BuildEmployeeAsync(d, tenantId, actorId, userId, showContacts: true, ct);
        return Results.Ok(employee);
    }

    private static async Task<IResult> RemoveAsync(
        Guid tenantId, Guid userId,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (actorId == userId)
            return Problem("employee", "employee.self_remove",
                "You cannot remove yourself.", StatusCodes.Status403Forbidden);
        // Tenant level = the create pair (fresh members.manage AND
        // assignments.manage, audit F-01); no branch-level removal.
        if (!await TenantLevelAsync(d, ct))
            return Denied();
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null)
            return NotFound("Employee");
        // Review M3: a Business Manager never removes a peer
        // Business Manager or the owner.
        if (!await CanManageTargetAsync(d, tenantId, actorId, member, tenantLevel: true, ct))
            return Denied();
        // Membership + assignments removal (existing guarded path:
        // last-owner and owner-caller rules inside). The Identity
        // account remains — it may belong to other businesses.
        var result = await memberships.RemoveMemberAsync(tenantId, userId, ct);
        if (result.IsFailure)
            return FromTenantError(result.Error!);
        await provisioner.RevokeActivationAsync(userId, tenantId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveFromBranchAsync(
        Guid tenantId, Guid userId, Guid branchId,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
            return NotFound("Branch");
        // Tenant level = the create pair (fresh members.manage AND
        // assignments.manage, audit F-01); an assignments.manage-only
        // tenant role is not tenant level here. Branch managers keep
        // the own-branch path below.
        var tenantLevel = await TenantLevelAsync(d, ct);
        if (!tenantLevel
            && !await BranchLevelAsync(d, actorId, branchId, "access.assignments.manage", fresh: true, ct))
            return Denied();
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null)
            return NotFound("Employee");
        // Review M2: owner target only for an owner actor (any
        // level); branch level never strips a branch peer or a
        // tenant-level peer; tenant level never strips a peer.
        if (actorId != userId && !await ActorIsOwnerAsync(d, tenantId, actorId, ct)
            && (member.IsOwner
                || await IsTenantLevelPeerAsync(d, tenantId, userId, ct)
                || (!tenantLevel
                    && await HoldsBranchManagerRoleAsync(d, tenantId, member, ct))))
            return Denied();
        var effective = await EffectivePermissionsAsync(d, tenantId, actorId, branchId, ct);
        var result = await assignments.SetRolesInScopeAsync(
            AccessScope.ForBranch(branchId), actorId, effective, userId,
            new SetAccessUserRolesRequest { RoleIds = new List<Guid>() }, ct);
        if (result.IsFailure)
            return FromAccessError(result.Error!);
        var employee = await BuildEmployeeAsync(d, tenantId, actorId, userId, showContacts: tenantLevel, ct);
        return Results.Ok(employee);
    }

    private static async Task<IResult> ReissueAsync(
        Guid tenantId, Guid userId, HttpContext http,
        IAccessCurrentUser actor, IBranchAccessGuard guard, IAccessService access,
        IAccessAssignmentService assignments, IAccessMaintenance maintenance,
        IBranchScopeValidator validator, ITenantMembershipReader members,
        ITenantMembershipService memberships, ITenantMembershipQuery membershipQuery,
        IEmployeeAccountProvisioner provisioner, IUserContactReader contacts,
        IUserLookupReader lookup, IStoreBranchScopeReader branches,
        IStoreBranchFactsReader branchFacts, IBranchEmployeeLimitPort limits,
        CancellationToken ct)
    {
        var d = new Deps(actor, guard, access, assignments, maintenance, validator, members,
            memberships, membershipQuery, provisioner, contacts, lookup, branches, branchFacts, limits);
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Denied();
        var member = (await members.ListEmployeeMembersAsync(tenantId, ct))
            .FirstOrDefault(m => m.UserId == userId);
        if (member is null || member.SuspendedAt is not null)
            return NotFound("Employee");
        // Tenant level = the create pair (fresh members.manage AND
        // assignments.manage, audit F-01): a members.manage-only
        // custom role falls to the branch-level leg below and is
        // denied unless it also manages the target's branch(es) —
        // it can no longer reissue a pending Branch Manager's link
        // and take over the account.
        var tenantLevel = await TenantLevelAsync(d, ct);
        // Review M1: same target guard as deactivate — branch level
        // sole-branch + never peer/owner/tenant-peer + subset;
        // tenant level never peer/owner. A reissued link is a
        // password-reset for the target account.
        if (!await CanManageTargetAsync(d, tenantId, actorId, member, tenantLevel, ct))
            return Denied();
        var link = await provisioner.ReissueActivationAsync(userId, actorId, tenantId, ct);
        if (link is null)
            return Conflict("employee.not_pending",
                "This employee has already activated their account.");
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new ActivationLinkResponse(link.Token, link.ExpiresAt));
    }
}
