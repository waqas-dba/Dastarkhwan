using CoreKit.Access.Abstractions;
using CoreKit.Access.Constants;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Models;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// T4-03/T4-04 platform staff management, composed in Integration over
/// the modules' public contracts only (the D-154 employee precedent):
/// Identity user administration + verification mail, Access platform
/// membership + role assignments. Mapped INSIDE the host-restricted
/// PlatformBearer group (PipelineComposition.MapPlatformRoutes).
///
/// - GET /platform/access/members — the member list the portal never
///   had (staff were managed by copying GUIDs between screens):
///   paged/searchable, roles + active/confirmed/MFA flags composed
///   here so Access never reads Identity tables. Gated on
///   access.assignments.read AND identity.users.read (REV-R2-03): the
///   rows carry email/mobile/MFA/MustChangePassword, which an
///   assignments-only reader has no business seeing.
/// - POST /platform/staff — one orchestrated create (account +
///   membership + roles + verification mail) instead of 3-4 fragment
///   calls with silent partial states. Requires ALL of
///   identity.users.create, platform.members.manage and
///   access.assignments.manage (existing keys; the endpoint filters
///   refuse before anything is created, and each service re-checks its
///   own leg). Idempotent roll-forward: re-POSTing the same email
///   completes missing legs (membership/roles merged, never stripped;
///   verification mail re-sent while unconfirmed) instead of failing
///   on the duplicate account. The fragment endpoints stay for support
///   operations.
/// </summary>
public static class PlatformStaffEndpointExtensions
{
    public sealed record CreatePlatformStaffRequest(
        string Email, string Mobile, string? DisplayName, string Password,
        List<Guid>? RoleIds);
    public sealed record PlatformStaffRoleDto(Guid Id, string Name);
    public sealed record PlatformStaffUserDto(
        Guid UserId, string? DisplayName, string? Email, string? Mobile,
        bool IsActive, bool EmailConfirmed, bool MfaEnrolled,
        bool MustChangePassword, bool IsPlatformMember);
    /// <summary>What still has to happen before this person can sign in
    /// to the platform portal, in plain words for the done screen —
    /// the honest replacement for the old bare "User created."
    /// VerificationEmailSent keeps its wire name for contract
    /// compatibility; its meaning is "the verification email was
    /// accepted by the durable queue" (final auth review 2026-12-23,
    /// M2) — queued, not sent and not delivered, which is the
    /// strongest truth available at create time.</summary>
    public sealed record PlatformStaffNextSteps(
        bool EmailVerificationRequired, bool VerificationEmailSent,
        bool MustChangePassword, bool MfaEnrolled,
        IReadOnlyList<string> Messages);
    public sealed record CreatePlatformStaffResponse(
        PlatformStaffUserDto User, IReadOnlyList<PlatformStaffRoleDto> Roles,
        bool CreatedAccount, PlatformStaffNextSteps NextSteps);
    public sealed record PlatformMemberListItemDto(
        Guid UserId, string? DisplayName, string? Email, string? Mobile,
        bool IsActive, bool EmailConfirmed, bool MfaEnrolled,
        bool MustChangePassword, DateTime JoinedAt, DateTime? RevokedAt,
        IReadOnlyList<PlatformStaffRoleDto> Roles);
    public sealed record PlatformMemberListResponse(
        IReadOnlyList<PlatformMemberListItemDto> Items,
        int Page, int PageSize, int TotalCount)
    {
        public int TotalPages => PageSize <= 0
            ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    }

    private static IResult Problem(string code, string message, int status,
        IReadOnlyDictionary<string, object?>? ext = null)
        => CanonicalProblem.Create("platform-staff", code, message, status, ext);
    private static IResult Validation(string message)
        => Problem("validation.failed", message, StatusCodes.Status400BadRequest);
    // OB-09: every field error in one round-trip; detail = first message.
    private static IResult Validation(FluentValidation.Results.ValidationResult validation)
        => Problem("validation.failed", validation.Errors[0].ErrorMessage,
            StatusCodes.Status400BadRequest, CanonicalProblem.ErrorsExtension(validation));
    private static IResult Conflict(string code, string message)
        => Problem(code, message, StatusCodes.Status409Conflict);

    private static IResult FromAccessError(AccessError error, string? prefix = null)
        => CanonicalProblem.Create("access", error.Code,
            prefix is null ? error.Message : prefix + error.Message,
            error.Kind switch
            {
                AccessErrorKind.NotFound => StatusCodes.Status404NotFound,
                AccessErrorKind.Conflict => StatusCodes.Status409Conflict,
                AccessErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
                AccessErrorKind.Forbidden => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status400BadRequest
            }, CanonicalProblem.WithFieldErrors(error.Extensions,
                error.FieldErrors?.Select(e => (e.Field, e.Message))));

    private static IResult FromIdentityError(CoreKit.Identity.Common.IdentityError error)
        => CanonicalProblem.Create("identity", error.Code, error.Message,
            error.Kind switch
            {
                CoreKit.Identity.Common.IdentityErrorKind.NotFound => StatusCodes.Status404NotFound,
                CoreKit.Identity.Common.IdentityErrorKind.Conflict => StatusCodes.Status409Conflict,
                CoreKit.Identity.Common.IdentityErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
                CoreKit.Identity.Common.IdentityErrorKind.Forbidden => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status400BadRequest
            }, CanonicalProblem.ErrorsExtension(
                error.FieldErrors?.Select(e => (e.Field, e.Message))));

    public static IEndpointRouteBuilder MapPlatformStaff(this IEndpointRouteBuilder app)
    {
        app.MapGet("/access/members", ListMembersAsync)
            .WithTags("Platform.Staff")
            .RequirePlatformScopePermission(AccessPermissionNames.AssignmentsRead)
            .RequirePlatformScopePermission(IdentityAccessPermissionNames.UsersRead);

        app.MapPost("/staff", CreateStaffAsync)
            .WithTags("Platform.Staff")
            .RequirePlatformScopePermission(IdentityAccessPermissionNames.UsersCreate)
            .RequirePlatformScopePermission(AccessPermissionNames.PlatformMembersManage)
            .RequirePlatformScopePermission(AccessPermissionNames.AssignmentsManage)
            .RequireRateLimiting(AccessEndpointExtensions.AccessWritePolicy);
        return app;
    }

    // ---- T4-03 member list ----

    private static async Task<IResult> ListMembersAsync(
        string? search, int? page, int? pageSize, bool? includeRevoked,
        IPlatformMembershipService members, IAccessService access,
        IPlatformStaffDirectory directory, CancellationToken ct)
    {
        var safePage = Math.Max(page ?? 1, 1);
        var safeSize = Math.Clamp(pageSize ?? 20, 1, 100);

        var rows = await members.ListMembersAsync(includeRevoked ?? false, ct);
        var summaries = await directory.GetSummariesAsync(
            rows.Select(r => r.UserId).ToList(), ct);
        var assignments = await access.ListScopeAssignmentsAsync(
            AccessScope.ForPlatform(AccessScope.PlatformId), ct);
        var rolesByUser = assignments
            .GroupBy(a => a.UserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var items = rows.Select(row =>
        {
            summaries.TryGetValue(row.UserId, out var summary);
            // Only current-generation assignments are effective; a
            // revoked member's generation moved on, so their stale rows
            // correctly report no roles.
            var roles = rolesByUser.TryGetValue(row.UserId, out var held)
                ? held.Where(a => a.MembershipGeneration == row.MembershipGeneration)
                    .Select(a => new PlatformStaffRoleDto(a.RoleId, a.RoleName))
                    .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<PlatformStaffRoleDto>();
            return new PlatformMemberListItemDto(
                row.UserId, summary?.DisplayName, summary?.Email, summary?.Mobile,
                summary?.IsActive ?? false, summary?.EmailConfirmed ?? false,
                summary?.MfaEnrolled ?? false, summary?.MustChangePassword ?? false,
                row.JoinedAt, row.RevokedAt, roles);
        }).ToList();

        var term = search?.Trim();
        if (!string.IsNullOrEmpty(term))
            items = items.Where(i =>
                    (i.DisplayName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Email?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Mobile?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();

        items = items
            .OrderBy(i => i.DisplayName ?? i.Email ?? string.Empty,
                StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.UserId)
            .ToList();

        return Results.Ok(new PlatformMemberListResponse(
            items.Skip((safePage - 1) * safeSize).Take(safeSize).ToList(),
            safePage, safeSize, items.Count));
    }

    // ---- T4-04 staff creation ----

    private static async Task<IResult> CreateStaffAsync(
        CreatePlatformStaffRequest request,
        IAccessCurrentUser actor, IUserService users,
        IEmailVerificationService verification, IPlatformMembershipService members,
        IAccessAssignmentService assignments, IAccessService access,
        IPlatformStaffDirectory directory, IUserLookupReader lookup,
        IValidator<CreatePlatformStaffRequest> validator,
        CancellationToken ct)
    {
        if (actor.UserId is not { } actorId || actorId == Guid.Empty)
            return Problem("access.denied",
                "You do not have permission to do this.", StatusCodes.Status403Forbidden);
        if (request is null)
            return Validation("Send the staff member's details.");
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Validation(validation);

        var email = request.Email.Trim();
        var normalizedMobile = MobileValidator.Normalize(request.Mobile.Trim());
        if (normalizedMobile is null)
            return Validation("Enter a valid mobile number.");
        var wantedRoleIds = request.RoleIds!
            .Where(id => id != Guid.Empty).Distinct().ToList();

        // Role existence + subset pre-checks BEFORE any account exists,
        // so the common failures never leave a partial staff record.
        // SetRolesAsync re-checks both authoritatively under its lock.
        var platformScope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var platformRoles = await access.ListRolesAsync(platformScope, ct);
        var wantedRoles = platformRoles.Where(r => wantedRoleIds.Contains(r.Id)).ToList();
        if (wantedRoles.Count != wantedRoleIds.Count)
            return Problem("not_found", "One or more roles were not found.",
                StatusCodes.Status404NotFound);
        var actorAccess = await access.GetFreshAccessAsync(actorId, platformScope, ct);
        if (!wantedRoles.SelectMany(r => r.Permissions).All(actorAccess.Permissions.Contains))
            return Problem("access.escalation",
                "You can only give or change permissions that you hold yourself.",
                StatusCodes.Status403Forbidden);

        // Resolve an existing account for roll-forward. Email and mobile
        // must belong to the SAME account (the D-154 contact rule).
        var byEmail = await lookup.FindByIdentifierAsync(email, ct);
        var byMobile = await lookup.FindByIdentifierAsync(normalizedMobile, ct);
        if (byEmail is not null && byMobile is not null && byEmail.UserId != byMobile.UserId)
            return Conflict("platform-staff.contact_conflict",
                "The email and mobile do not belong to the same account. Check the details.");
        if (byEmail is null && byMobile is not null)
            return Conflict("platform-staff.contact_conflict",
                "A user with this mobile number already exists with a different email.");

        Guid userId;
        var createdAccount = false;
        var createdVerificationQueued = false;
        PlatformStaffUserSummary? summary = null;
        if (byEmail is not null)
        {
            userId = byEmail.UserId;
            summary = (await directory.GetSummariesAsync(new[] { userId }, ct))
                .GetValueOrDefault(userId);
            if (summary is null || !summary.IsActive)
                return Conflict("platform-staff.account_inactive",
                    "This account is deactivated. Reactivate it from Users first, then add them as staff.");
            if (summary.Mobile is not null && summary.Mobile != normalizedMobile)
                return Conflict("platform-staff.contact_conflict",
                    "The email and mobile do not belong to the same account. Check the details.");
            // Takeover guard (REV-R2-01): MustChangePassword is NOT
            // proof an admin created this account — pending D-154
            // employees share that flag, and their activation link is
            // held by a tenant manager, so rolling one forward into
            // platform roles would hand the portal across tenants to
            // whoever holds the link. An open activation token refuses
            // outright; otherwise roll-forward of an existing account
            // requires a confirmed email or existing platform
            // membership. (A just-created account below needs neither:
            // its provenance is this request.)
            if (summary.HasOpenActivationToken)
                return Conflict("platform-staff.pending_employee",
                    "This account is a pending employee account and cannot be given " +
                    "platform access. Ask the person to finish activation first, " +
                    "then add them as staff.");
            if (!summary.EmailConfirmed && !await members.IsMemberAsync(userId, ct))
                return Conflict("platform-staff.account_exists_unconfirmed",
                    "An account with this email exists but is not verified. " +
                    "Ask the person to verify their email first, then add them as staff.");
        }
        else
        {
            var created = await users.CreateAsync(new CreateUserRequest
            {
                Email = email,
                Mobile = normalizedMobile,
                DisplayName = request.DisplayName,
                Password = request.Password,
                IsActive = true
            }, ct);
            if (created.IsFailure)
                return FromIdentityError(created.Error!);
            userId = created.Value.Id;
            createdAccount = true;
            // M2: the actual queued outcome from UserService, never
            // assumed — a swallowed queue failure must surface here.
            createdVerificationQueued = created.Value.VerificationEmailQueued ?? false;
        }

        // Provenance is established above (just-created account, or the
        // confirmed/member/no-open-token guard), so use the verified
        // leg — the guarded fragment leg would refuse a just-created
        // unconfirmed account. SetRolesAsync re-checks the open-token
        // leg itself (REV-R2-01).
        var added = await members.AddMemberWithVerifiedProvenanceAsync(userId, ct);
        if (!added.IsSuccess)
            return FromAccessError(added.Error!,
                "The account exists but platform membership could not be added. " +
                "Fix the cause and send the same request again to finish. ");

        // Merge with roles already held (roll-forward never strips).
        var memberRow = (await members.ListMembersAsync(false, ct))
            .FirstOrDefault(m => m.UserId == userId);
        var currentRoleIds = memberRow is null
            ? new List<Guid>()
            : (await access.ListScopeAssignmentsAsync(platformScope, ct))
                .Where(a => a.UserId == userId
                    && a.MembershipGeneration == memberRow.MembershipGeneration)
                .Select(a => a.RoleId).ToList();
        var mergedRoleIds = currentRoleIds.Concat(wantedRoleIds).Distinct().ToList();
        var assigned = await assignments.SetRolesAsync(userId,
            new SetAccessUserRolesRequest { RoleIds = mergedRoleIds }, ct);
        if (assigned.IsFailure)
            return FromAccessError(assigned.Error!,
                "The account and platform membership exist but roles could not be assigned. " +
                "Fix the cause and send the same request again to finish. ");

        summary = (await directory.GetSummariesAsync(new[] { userId }, ct))
            .GetValueOrDefault(userId) ?? summary;

        // Verification mail: a just-created account's mail was queued
        // (or not) by UserService.CreateAsync (T4-01) and the outcome
        // is propagated on its DTO (M2); a rolled-forward unconfirmed
        // account gets an explicit re-send here. Either way the flag
        // means queued, never sent/delivered.
        var verificationRequired = summary is { EmailConfirmed: false };
        var verificationSent = false;
        if (verificationRequired && createdAccount)
            verificationSent = createdVerificationQueued;
        else if (verificationRequired)
        {
            try
            {
                verificationSent = (await verification.SendAsync(userId, ct)).IsSuccess;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                verificationSent = false;
            }
        }

        var messages = new List<string>();
        if (verificationRequired)
            messages.Add(verificationSent
                ? "A verification email is on its way. They must verify their email before " +
                  "signing in. If it does not arrive, ask them to use resend-verification " +
                  "on the sign-in page."
                : "Their email is not verified and the verification email could not be " +
                  "queued just now. Ask them to use resend-verification on the sign-in page.");
        if (summary is { MustChangePassword: true })
            messages.Add("They must change the password you set when they first sign in.");
        if (summary is { MfaEnrolled: false })
            messages.Add("Authenticator (MFA) is not set up yet. Where MFA is required, " +
                         "a different platform admin must issue them an enrollment token from Users.");
        if (messages.Count == 0)
            messages.Add("They can sign in to the platform portal now.");

        var response = new CreatePlatformStaffResponse(
            new PlatformStaffUserDto(
                userId, summary?.DisplayName, summary?.Email ?? email,
                summary?.Mobile ?? normalizedMobile,
                summary?.IsActive ?? true, summary?.EmailConfirmed ?? false,
                summary?.MfaEnrolled ?? false, summary?.MustChangePassword ?? false,
                IsPlatformMember: true),
            assigned.Value
                .Select(r => new PlatformStaffRoleDto(r.Id, r.Name))
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            createdAccount,
            new PlatformStaffNextSteps(
                verificationRequired, verificationSent,
                summary?.MustChangePassword ?? false,
                summary?.MfaEnrolled ?? false,
                messages));
        return createdAccount
            ? Results.Created($"/platform/access/members/{userId}", response)
            : Results.Ok(response);
    }
}
