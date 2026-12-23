using CoreKit.Identity.Common;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Security;
using CoreKit.Identity.Validation;
using CoreKit.Identity.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using FluentValidation;

namespace CoreKit.Identity.Services;

/// <summary>
/// Identity user management. Authorization for user-management operations is delegated to the host
/// through <see cref="IIdentityAdminAuthorizer"/>; platform roles and membership are owned by Access.
/// Identity keeps the user record, credentials and the last-active-administrator protection.
/// </summary>
public sealed class UserService : IUserService
{
    private readonly IUserRepository _userRepository;
    private readonly IdentityDbContext _db;
    private readonly CoreKit.Identity.Contracts.IIdentityAdminAuthorizer _authorizer;
    private readonly IAdministratorGuard _administratorGuard;
    private readonly IPasswordHasher _hasher;
    private readonly ICurrentUserService _currentUser;
    private readonly TimeProvider _time;
    private readonly CoreKit.Identity.Contracts.IUserDeletionGuard _deletionGuard;
    private readonly IIdentityEventPublisher _eventPublisher;
    private readonly IMemoryCache? _cache;
    private readonly IPlatformMemberProvider? _platformMembers;
    private readonly IValidator<CreateUserRequest> _createValidator;
    private readonly IValidator<UpdateUserRequest> _updateValidator;
    private readonly IIdentityAuditRecorder _audit;
    private readonly CoreKit.Identity.Interfaces.IEmailVerificationService? _verifier;
    private readonly ILogger<UserService>? _logger;

    public UserService(
        IUserRepository userRepository,
        IdentityDbContext db,
        CoreKit.Identity.Contracts.IIdentityAdminAuthorizer authorizer,
        IAdministratorGuard administratorGuard,
        IPasswordHasher hasher,
        ICurrentUserService currentUser,
        TimeProvider time,
        CoreKit.Identity.Contracts.IUserDeletionGuard deletionGuard,
        IIdentityEventPublisher eventPublisher,
        IMemoryCache? cache = null,
        IValidator<CreateUserRequest>? createValidator = null,
        IValidator<UpdateUserRequest>? updateValidator = null,
        IPlatformMemberProvider? platformMembers = null,
        IIdentityAuditRecorder? audit = null,
        CoreKit.Identity.Interfaces.IEmailVerificationService? verifier = null,
        ILogger<UserService>? logger = null)
    {
        _userRepository = userRepository;
        _db = db;
        _authorizer = authorizer;
        _administratorGuard = administratorGuard;
        _hasher = hasher;
        _currentUser = currentUser;
        _time = time;
        _deletionGuard = deletionGuard;
        _eventPublisher = eventPublisher;
        _cache = cache;
        // Optional (D-146A): platform membership lives in Access; when the
        // host composes the provider, user DTOs carry IsPlatformMember.
        _platformMembers = platformMembers;
        _audit = audit ?? NoOpIdentityAuditRecorder.Instance;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validators (AddIdentity).
        _createValidator = createValidator ?? new CreateUserRequestValidator();
        _updateValidator = updateValidator ?? new UpdateUserRequestValidator();
        // T4-01 optional: queues the verification email on admin create
        // (registration precedent). Hand-built instances without it keep
        // the old no-mail behaviour; production composition supplies it.
        _verifier = verifier;
        _logger = logger;
    }

    public async Task<IdentityResult<PagedResult<UserDto>>> ListAsync(UserListQuery query, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.ReadUsers, ct))
            return IdentityErrors.AccessDenied("You cannot view users.");

        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var (items, totalCount) = await _userRepository.ListAsync(query.Search, query.IsActive, page, pageSize, ct);

        var dtos = items.Select(u => IdentityMapper.ToDto(u)).ToList();
        await EnrichPlatformMembershipAsync(dtos, ct);

        return Common.IdentityResult.Success(new PagedResult<UserDto>
        {
            Items = dtos,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        });
    }

    public async Task<IdentityResult<UserDto>> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.ReadUsers, ct))
            return IdentityErrors.AccessDenied("You cannot view users.");

        return await LoadDtoAsync(id, ct);
    }

    private async Task<IdentityResult<UserDto>> LoadDtoAsync(Guid id, CancellationToken ct)
    {
        var user = await _userRepository.FindByIdAsync(id, ct);

        if (user is null)
            return IdentityErrors.NotFound("User");

        var dto = IdentityMapper.ToDto(user);
        await EnrichPlatformMembershipAsync(new[] { dto }, ct);
        return Common.IdentityResult.Success(dto);
    }

    /// <summary>Stamps IsPlatformMember (D-146A) from the host-composed
    /// membership provider; a no-op when none is wired (DTOs then report
    /// false, the pre-D-146A shape).</summary>
    private async Task EnrichPlatformMembershipAsync(IReadOnlyList<UserDto> dtos, CancellationToken ct)
    {
        if (_platformMembers is null || dtos.Count == 0)
            return;
        var memberIds = await _platformMembers.GetPlatformMemberIdsAsync(
            dtos.Select(d => d.Id).ToArray(), ct);
        foreach (var dto in dtos)
            dto.IsPlatformMember = memberIds.Contains(dto.Id);
    }

    public async Task<IdentityResult<UserDto>> CreateAsync(CreateUserRequest request, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.CreateUsers, ct))
            return IdentityErrors.AccessDenied("You cannot create users.");

        // Shape validation after the authorization gate above. CreateUserRequestValidator
        // lifts the former manual checks verbatim (email, mobile required/valid,
        // password policy against the request email, display-name length), in the
        // same order with the same messages, reusing the same static helpers.
        var validation = await _createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation);

        var email = request.Email?.Trim() ?? string.Empty;
        var normalizedMobile = MobileValidator.Normalize(request.Mobile?.Trim() ?? string.Empty)!;
        DisplayNameValidator.Validate(request.DisplayName, out var displayName);

        var normalizedEmail = IdentityNormalizer.NormalizeEmail(email);

        if (await _userRepository.EmailExistsAsync(normalizedEmail, ct: ct))
            return IdentityErrors.Conflict("A user with this email already exists.");

        if (await _userRepository.MobileExistsAsync(normalizedMobile, ct: ct))
            return IdentityErrors.Conflict("A user with this mobile number already exists.");

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = normalizedEmail,
            Mobile = normalizedMobile,
            NormalizedMobile = normalizedMobile,
            PasswordHash = _hasher.Hash(request.Password),
            DisplayName = displayName,
            IsActive = request.IsActive,
            EmailConfirmed = false,
            // Audit A-12: admin-known credential is one-time.
            MustChangePassword = true,
            CreatedAt = Now()
        };

        if (!await _userRepository.CreateAsync(user, ct))
            return IdentityErrors.Conflict("A user with this email or mobile number already exists.");

        await _audit.RecordAsync(IdentityAuditEventTypes.AdminUserCreated, user.Id,
            $"actor:{_currentUser.UserId}", ct);

        // T4-01: an admin-created account starts email-unconfirmed, and
        // Production refuses unconfirmed sign-in — without this mail the
        // new platform staff member could never complete first sign-in
        // (and the 30-day retention sweep deleted the account). Queue
        // the existing verification mail durably (CTO-06), exactly as
        // registration does; a queue failure is logged, never fails the
        // create (the person can use resend-verification, and
        // POST /platform/staff re-sends on roll-forward). The actual
        // queued outcome is reported on the returned DTO (M2): a
        // caller must never have to assume the mail was queued.
        var verificationQueued = false;
        if (user.IsActive && _verifier is not null)
        {
            try
            {
                var sent = await _verifier.SendAsync(user.Id, ct);
                verificationQueued = sent.IsSuccess;
                if (sent.IsFailure)
                    _logger?.LogWarning(
                        "Verification email for admin-created user {UserId} was not queued: {Code}.",
                        user.Id, sent.Error!.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError(ex,
                    "Verification email for admin-created user {UserId} could not be queued " +
                    "({ErrorKind}); the user can use resend-verification.",
                    user.Id, ex.GetType().Name);
            }
        }

        var created = await LoadDtoAsync(user.Id, ct);
        if (created.IsSuccess)
            created.Value.VerificationEmailQueued = verificationQueued;
        return created;
    }

    public async Task<IdentityResult<UserDto>> UpdateAsync(Guid id, UpdateUserRequest request, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.UpdateUsers, ct))
            return IdentityErrors.AccessDenied("You cannot update users.");

        if (_currentUser.UserId is not { } actorId)
            return IdentityErrors.AccessDenied("You cannot update users.");

        var user = await _userRepository.FindForUpdateAsync(id, ct);

        if (user is null)
            return IdentityErrors.NotFound("User");

        // Shape validation after the authorization gate and the user load above
        // (a missing user still answers NotFound first, as before).
        // UpdateUserRequestValidator lifts the former manual checks: a present email
        // is rejected (immutable after creation), a present mobile must normalize,
        // a present display name must satisfy DisplayNameValidator, and a present
        // password must satisfy PasswordPolicy's required/length rules.
        var validation = await _updateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return IdentityErrors.Validation(validation);

        string? cleanedMobile = null;
        string? normalizedMobile = null;
        if (request.Mobile is { } mobile && mobile != user.Mobile)
        {
            normalizedMobile = MobileValidator.Normalize(mobile)!;

            if (await _userRepository.MobileExistsAsync(normalizedMobile, id, ct))
                return IdentityErrors.Conflict("A user with this mobile number already exists.");

            cleanedMobile = normalizedMobile;
        }

        string? cleanedDisplayName = null;
        var hasDisplayNameChange = request.DisplayName is not null;
        if (hasDisplayNameChange)
        {
            // Length already validated above; this call only cleans (trim / empty-to-null).
            DisplayNameValidator.Validate(request.DisplayName, out cleanedDisplayName);
        }

        if (request.IsActive is { } targetActive && targetActive != user.IsActive && actorId == id)
            return IdentityErrors.Forbidden("You cannot deactivate your own account.");

        string? newPasswordHash = null;
        if (request.Password is not null)
        {
            var passwordError = PasswordPolicy.Validate(request.Password, user.Email);

            if (passwordError is not null)
                return IdentityErrors.Validation(passwordError);

            newPasswordHash = _hasher.Hash(request.Password);
        }

        var now = Now();
        var deactivating = request.IsActive == false && user.IsActive;
        var reactivating = request.IsActive == true && !user.IsActive;
        var hasScalarChanges = cleanedMobile is not null || hasDisplayNameChange || reactivating;

        CoreKit.Identity.Common.IdentityError? txError = null;
        if (!hasScalarChanges && !deactivating)
        {
            if (newPasswordHash is not null)
            {
                var reset = await _userRepository.TryChangePasswordAsync(
                    id,
                    user.PasswordHash,
                    user.SecurityVersion,
                    newPasswordHash,
                    now,
                    bumpSecurityVersion: true,
                    revokeSessions: true,
                    ct,
                    mustChangePassword: true);

                if (reset != CredentialUpdateResult.Updated)
                    return IdentityErrors.Conflict("The account was changed by another request. Please try again.");
            }
        }
        else
        {
            await ExecuteInTransactionAsync(async innerCt =>
            {
                txError = null;

                if (deactivating && await _administratorGuard.IsLastActiveAdministratorAsync(id, innerCt))
                {
                    txError = IdentityErrors.Conflict("The last active administrator cannot be deactivated.");
                    return false;
                }

                if (hasScalarChanges)
                {
                    if (cleanedMobile is not null)
                    {
                        user.Mobile = cleanedMobile;
                        user.NormalizedMobile = normalizedMobile!;
                    }

                    if (hasDisplayNameChange)
                        user.DisplayName = cleanedDisplayName;

                    if (reactivating)
                    {
                        user.IsActive = true;
                        // Audit A-05: reactivation voids a pending deletion
                        // request — it must never execute against a live
                        // account later.
                        var pending = await _db.AccountDeletionRequests
                            .Where(x => x.UserId == id
                                && x.Status == AccountDeletionRequestStatus.Pending)
                            .ToListAsync(innerCt);
                        foreach (var p in pending)
                            p.Status = AccountDeletionRequestStatus.Cancelled;
                    }

                    user.UpdatedAt = now;

                    if (!await _userRepository.UpdateAsync(user, innerCt))
                    {
                        txError = IdentityErrors.Conflict("A user with this email or mobile number already exists.");
                        return false;
                    }
                }

                if (deactivating && newPasswordHash is not null)
                {
                    var combined = await _userRepository.TryDeactivateAndChangePasswordAsync(
                        id,
                        user.SecurityVersion,
                        user.PasswordHash,
                        newPasswordHash,
                        now,
                        innerCt);

                    if (combined != CredentialUpdateResult.Updated)
                    {
                        txError = IdentityErrors.Conflict("The account was changed by another request. Please try again.");
                        return false;
                    }
                }
                else if (deactivating)
                {
                    var deactivated = await _userRepository.TryDeactivateAsync(id, user.SecurityVersion, now, innerCt);

                    if (deactivated != CredentialUpdateResult.Updated)
                    {
                        txError = IdentityErrors.Conflict("The account was changed by another request. Please try again.");
                        return false;
                    }
                }
                else if (newPasswordHash is not null)
                {
                    var reset = await _userRepository.TryChangePasswordAsync(
                        id,
                        user.PasswordHash,
                        user.SecurityVersion,
                        newPasswordHash,
                        now,
                        bumpSecurityVersion: true,
                        revokeSessions: true,
                        innerCt,
                        mustChangePassword: true);

                    if (reset != CredentialUpdateResult.Updated)
                    {
                        txError = IdentityErrors.Conflict("The account was changed by another request. Please try again.");
                        return false;
                    }
                }

                return true;
            }, ct);
        }

        if (txError is not null)
            return txError;

        if (deactivating || newPasswordHash is not null)
            _cache?.Remove(SecurityVersionCacheKeys.For(id));

        await _audit.RecordAsync(
            newPasswordHash is not null
                ? IdentityAuditEventTypes.AdminPasswordReset
                : IdentityAuditEventTypes.AdminUserUpdated,
            id, $"actor:{actorId}", ct);
        return await LoadDtoAsync(id, ct);
    }

    public async Task<Common.IdentityResult> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(CoreKit.Identity.Contracts.IdentityAdminOperation.DeleteUsers, ct))
            return IdentityErrors.AccessDenied("You cannot delete users.");

        if (_currentUser.UserId == id)
            return IdentityErrors.Forbidden("You cannot delete your own account.");

        var user = await _userRepository.FindForUpdateAsync(id, ct);

        if (user is null)
            return IdentityErrors.NotFound("User");

        CoreKit.Identity.Common.IdentityError? txError = null;
        await ExecuteInTransactionAsync(async innerCt =>
        {
            txError = null;

            if (await _administratorGuard.IsLastActiveAdministratorAsync(id, innerCt))
            {
                txError = IdentityErrors.Conflict("The last active administrator cannot be deleted.");
                return false;
            }

            if (!await _deletionGuard.CanDeleteUserAsync(id, innerCt))
            {
                txError = IdentityErrors.Conflict("Cannot delete a user who is an owner of an active tenant. Transfer ownership first.");
                return false;
            }

            _userRepository.StageDelete(user);

            var now = Now();
            await _eventPublisher.PublishAsync(new IdentityUserDeleted(id, now), innerCt);

            await _db.SaveChangesAsync(innerCt);
            return true;
        }, ct);

        if (txError is not null)
            return txError;

        _cache?.Remove(SecurityVersionCacheKeys.For(id));
        await _audit.RecordAsync(IdentityAuditEventTypes.AdminUserDeleted, id,
            $"actor:{_currentUser.UserId}", ct);
        return Common.IdentityResult.Success();
    }

    private async Task ExecuteInTransactionAsync(Func<CancellationToken, Task<bool>> work, CancellationToken ct)
    {
        if (_db.Database.CurrentTransaction is not null)
        {
            await work(ct);
            return;
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            if (await work(ct))
                await transaction.CommitAsync(ct);
            else
                await transaction.RollbackAsync(ct);
        });
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
