using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Models;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// D-153 branch-access API, composed in Integration over the modules'
/// public contracts (Access assignments, Store branch resolver, Tenant
/// membership, Identity contacts). Same canonical problem envelope and
/// permission names as the tenant Access API; branch roles are ordinary
/// Access role rows in branch scope, so DTO shapes match /access/roles.
/// </summary>
public static class BranchAccessEndpointExtensions
{
    public sealed record MyBranchDto(
        Guid BranchId, string Name, string Status, bool IsMain, string AccessLevel,
        IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

    public sealed record BranchStaffRoleDto(Guid Id, string Name);

    /// <summary>D-153 R-02 picker row: existing tenant members a branch
    /// manager may staff. Deliberately NO email/mobile — contacts stay
    /// behind tenant tenants.members.read (staff list).</summary>
    public sealed record AssignableMemberDto(Guid UserId, string? DisplayName, bool IsTenantOwner);

    public sealed record BranchStaffDto(
        Guid UserId, string? DisplayName, IReadOnlyList<BranchStaffRoleDto> Roles,
        bool IsTenantOwner, string? Email = null, string? Mobile = null);

    private static IResult Denied()
        => CanonicalProblem.Create("access", "access.denied",
            "You do not have permission to do this.", StatusCodes.Status403Forbidden);

    private static IResult BranchNotFound()
        => CanonicalProblem.Create("access", "not_found",
            "Branch was not found.", StatusCodes.Status404NotFound);

    private static IResult ScopeRequired()
        => CanonicalProblem.Create("access", "access.scope_required",
            "This request needs a tenant, but none was identified.", StatusCodes.Status403Forbidden);

    private static IResult FromAccessError(AccessError error)
        => CanonicalProblem.Create("access", error.Code, error.Message, error.Kind switch
        {
            AccessErrorKind.NotFound => StatusCodes.Status404NotFound,
            AccessErrorKind.Conflict => StatusCodes.Status409Conflict,
            AccessErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            AccessErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status400BadRequest
        }, CanonicalProblem.WithFieldErrors(error.Extensions,
            error.FieldErrors?.Select(e => (e.Field, e.Message))));

    public sealed record EmployeeUsageDto(
        Guid BranchId, int Used, int? Limit, bool IsUnlimited,
        bool IsConfigured, int? Remaining, bool IsOverLimit);

    public static IEndpointRouteBuilder MapBranchAccess(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/access").WithTags("Access.Branches").RequireAuthorization();

        group.MapGet("/my-branches", async (
            ICurrentTenant tenant, IAccessCurrentUser actor, IBranchAccessGuard guard,
            IAccessService access, IBranchResolver branches, CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId || actor.UserId is not { } userId)
                return ScopeRequired();
            var all = await branches.ListBranchesAsync(tenantId, ct);
            if (await guard.HasTenantPermissionAsync("store.view", fresh: false, ct))
            {
                var tenantAccess = await access.GetAccessAsync(userId, AccessScope.ForTenant(tenantId), ct);
                return Results.Ok(all.Select(b => new MyBranchDto(
                    b.BranchId, b.Name, b.Status.ToString(), b.IsMain, "tenant",
                    tenantAccess.Roles,
                    tenantAccess.Permissions.Order(StringComparer.Ordinal).ToList())).ToList());
            }
            var mine = (await access.GetBranchAccessAsync(userId, ct))
                .ToDictionary(b => b.BranchId);
            return Results.Ok(all
                .Where(b => mine.ContainsKey(b.BranchId))
                .Select(b => new MyBranchDto(
                    b.BranchId, b.Name, b.Status.ToString(), b.IsMain, "branch",
                    mine[b.BranchId].Roles, mine[b.BranchId].Permissions)).ToList());
        });

        group.MapGet("/branches/{branchId:guid}/roles", async (
            Guid branchId, ICurrentTenant tenant, IBranchAccessGuard guard,
            IAccessService access, IAccessMaintenance maintenance,
            IBranchScopeValidator validator, CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            if (!await guard.HasPermissionForBranchAsync(branchId, "access.roles.read", fresh: false, ct))
                return Denied();
            await maintenance.ProvisionScopeAsync(AccessScope.ForBranch(branchId), ct);
            return Results.Ok(await access.ListRolesAsync(AccessScope.ForBranch(branchId), ct));
        });

        group.MapGet("/branches/{branchId:guid}/users/{userId:guid}/roles", async (
            Guid branchId, Guid userId, ICurrentTenant tenant, IBranchAccessGuard guard,
            IAccessAssignmentService assignments, IBranchScopeValidator validator,
            CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            if (!await guard.HasPermissionForBranchAsync(branchId, "access.assignments.read", fresh: false, ct))
                return Denied();
            var result = await assignments.GetRolesInScopeAsync(AccessScope.ForBranch(branchId), userId, ct);
            return result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : FromAccessError(result.Error!);
        });

        group.MapPut("/branches/{branchId:guid}/users/{userId:guid}/roles", async (
            Guid branchId, Guid userId, SetAccessUserRolesRequest request,
            ICurrentTenant tenant, IAccessCurrentUser actor, IBranchAccessGuard guard,
            IAccessService access, IAccessAssignmentService assignments,
            IAccessMaintenance maintenance, IBranchScopeValidator validator,
            ITenantMembershipReader members,
            CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId || actor.UserId is not { } actorId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            // Fresh: assignment management is a fresh-authority permission.
            if (!await guard.HasPermissionForBranchAsync(
                    branchId, "access.assignments.manage", fresh: true, ct))
                return Denied();
            await maintenance.ProvisionScopeAsync(AccessScope.ForBranch(branchId), ct);
            // Review M2 peer/level guards (the create-endpoint rules
            // must not be bypassable here): judged by permission
            // content, not role name.
            var actorIsOwner = (await members.FindFreshAsync(tenantId, actorId, ct))
                ?.IsOwner == true;
            var target = (await members.ListEmployeeMembersAsync(tenantId, ct))
                .FirstOrDefault(m => m.UserId == userId);
            if (target is { IsOwner: true } && !actorIsOwner && actorId != userId)
                return Denied();
            var tenantActor = await guard.HasTenantPermissionAsync(
                "access.assignments.manage", fresh: true, ct);
            if (!tenantActor)
            {
                // Branch-level actor: the grant must be held in this
                // branch's own scope, and they may neither grant nor
                // strip an assignment-managing role (Branch Manager
                // or any clone) — net change only, so keeping an
                // existing role in the set is not a grant.
                var ownBranch = await access.GetFreshAccessAsync(
                    actorId, AccessScope.ForBranch(branchId), ct);
                if (!ownBranch.Has("access.assignments.manage"))
                    return Denied();
                var branchRoles = await access.ListRolesAsync(
                    AccessScope.ForBranch(branchId), ct);
                var managingIds = branchRoles
                    .Where(r => r.Permissions.Contains("access.assignments.manage")
                        || string.Equals(r.Name, "Branch Manager",
                            StringComparison.OrdinalIgnoreCase))
                    .Select(r => r.Id).ToHashSet();
                var current = await assignments.GetRolesInScopeAsync(
                    AccessScope.ForBranch(branchId), userId, ct);
                var currentIds = current.IsSuccess
                    ? current.Value.Select(r => r.Id).ToHashSet()
                    : new HashSet<Guid>();
                var wantedIds = (request?.RoleIds ?? new List<Guid>()).ToHashSet();
                if (wantedIds.Except(currentIds).Any(managingIds.Contains)
                    || currentIds.Except(wantedIds).Any(managingIds.Contains))
                    return Denied();
            }
            // A non-owner never touches a tenant-level peer's branch
            // roles (Business Manager peer rule, review M3).
            if (!actorIsOwner && actorId != userId)
            {
                var tenantRows = await access.ListScopeAssignmentsAsync(
                    AccessScope.ForTenant(tenantId), ct);
                var heldTenantIds = tenantRows.Where(r => r.UserId == userId)
                    .Select(r => r.RoleId).ToHashSet();
                if (heldTenantIds.Count > 0)
                {
                    var tenantRoles = await access.ListRolesAsync(
                        AccessScope.ForTenant(tenantId), ct);
                    var tenantPerms = tenantRoles
                        .Where(r => heldTenantIds.Contains(r.Id))
                        .SelectMany(r => r.Permissions).ToHashSet(StringComparer.Ordinal);
                    if (tenantPerms.Contains("tenants.members.manage")
                        && tenantPerms.Contains("access.assignments.manage"))
                        return Denied();
                }
            }
            // Subset rule against the actor's fresh tenant ∪ branch set.
            var tenantAccess = await access.GetFreshAccessAsync(actorId, AccessScope.ForTenant(tenantId), ct);
            var branchAccess = await access.GetFreshAccessAsync(actorId, AccessScope.ForBranch(branchId), ct);
            var effective = tenantAccess.Permissions
                .Concat(branchAccess.Permissions).ToHashSet(StringComparer.Ordinal);
            var result = await assignments.SetRolesInScopeAsync(
                AccessScope.ForBranch(branchId), actorId, effective, userId,
                request ?? new SetAccessUserRolesRequest(), ct);
            return result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : FromAccessError(result.Error!);
        }).RequireRateLimiting(AccessEndpointExtensions.AccessWritePolicy);

        group.MapGet("/branches/{branchId:guid}/staff", async (
            Guid branchId, ICurrentTenant tenant, IBranchAccessGuard guard,
            IAccessService access, ITenantMembershipReader members,
            IUserContactReader contacts, IBranchScopeValidator validator,
            CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            if (!await guard.HasPermissionForBranchAsync(branchId, "access.assignments.read", fresh: false, ct))
                return Denied();
            var showContacts = await guard.HasTenantPermissionAsync(
                "tenants.members.read", fresh: false, ct);
            var rows = await access.ListScopeAssignmentsAsync(AccessScope.ForBranch(branchId), ct);
            var staff = new List<BranchStaffDto>();
            foreach (var userRows in rows.GroupBy(r => r.UserId))
            {
                var member = await members.FindFreshAsync(tenantId, userRows.Key, ct);
                if (member is null)
                    continue;
                var roles = userRows
                    .Where(r => r.MembershipGeneration == member.MembershipGeneration)
                    .Select(r => new BranchStaffRoleDto(r.RoleId, r.RoleName))
                    .ToList();
                if (roles.Count == 0)
                    continue;
                var contact = await contacts.GetContactAsync(userRows.Key, ct);
                staff.Add(new BranchStaffDto(
                    userRows.Key, contact?.DisplayName, roles, member.IsOwner,
                    showContacts ? contact?.Email : null,
                    showContacts ? contact?.PhoneNumber : null));
            }
            return Results.Ok(staff);
        });

        // D-154 per-branch employee seat usage, gated like the staff
        // list (assignments.read tenant-or-that-branch). Used = distinct
        // effective holders (current member, current generation);
        // pending employees count, suspended/removed do not.
        group.MapGet("/branches/{branchId:guid}/employee-usage", async (
            Guid branchId, ICurrentTenant tenant, IBranchAccessGuard guard,
            IAccessService access, ITenantMembershipReader members,
            IBranchScopeValidator validator, IBranchEmployeeLimitPort limits,
            CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            if (!await guard.HasPermissionForBranchAsync(branchId, "access.assignments.read", fresh: false, ct))
                return Denied();
            var rows = await access.ListScopeAssignmentsAsync(AccessScope.ForBranch(branchId), ct);
            var used = 0;
            foreach (var userRows in rows.GroupBy(r => r.UserId))
            {
                var member = await members.FindFreshAsync(tenantId, userRows.Key, ct);
                if (member is not null
                    && userRows.Any(r => r.MembershipGeneration == member.MembershipGeneration))
                    used++;
            }
            var limit = await limits.ResolveAsync(branchId, ct);
            return Results.Ok(new EmployeeUsageDto(
                branchId, used,
                limit.IsUnlimited ? null : limit.Limit,
                limit.IsUnlimited, limit.IsConfigured,
                limit.IsUnlimited ? null : Math.Max(0, limit.Limit - used),
                !limit.IsUnlimited && used > limit.Limit));
        });

        // D-153 R-02: Branch Manager staffing of EXISTING tenant members.
        // Gated like the assignment write it feeds (fresh
        // access.assignments.manage, tenant-or-that-branch); adding a NEW
        // tenant member stays tenant tenants.members.manage via lookup/add.
        group.MapGet("/branches/{branchId:guid}/assignable-members", async (
            Guid branchId, ICurrentTenant tenant, IBranchAccessGuard guard,
            ITenantMembershipReader members, IUserContactReader contacts,
            IBranchScopeValidator validator, CancellationToken ct) =>
        {
            if (!tenant.IsResolved || tenant.Id is not { } tenantId)
                return ScopeRequired();
            if (await validator.ValidateAsync(tenantId, branchId, ct) is null)
                return BranchNotFound();
            if (!await guard.HasPermissionForBranchAsync(
                    branchId, "access.assignments.manage", fresh: true, ct))
                return Denied();
            var rows = await members.ListMembersAsync(tenantId, ct);
            var contactMap = await contacts.GetContactsAsync(
                rows.Select(r => r.UserId).ToList(), ct);
            return Results.Ok(rows
                .Select(r => new AssignableMemberDto(
                    r.UserId,
                    contactMap.TryGetValue(r.UserId, out var c) ? c.DisplayName : null,
                    r.IsOwner))
                .OrderBy(r => r.DisplayName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList());
        });

        return app;
    }
}
