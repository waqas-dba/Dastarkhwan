using CoreKit.Identity.Common;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Services;

/// <summary>
/// The deactivation→deletion pipeline (B-21(b), D-128). Request leg
/// (self-service): the authenticated user files a request and their account
/// is deactivated in the same operation — the repository's guarded
/// deactivation bumps the security version and revokes every refresh token,
/// so the request itself ends the user's sessions. Execution leg (platform):
/// an administrator holding DeleteUsers executes a Pending request, which
/// hard-deletes the user through the SAME protections as the administrative
/// delete (last active administrator, last tenant owner via
/// <see cref="IUserDeletionGuard"/>) and publishes IdentityUserDeleted so
/// Tenant and Access clean up, exactly like UserService.DeleteAsync.
/// Both legs are audited (identity.account_deletion_requested /
/// identity.account_deletion_executed) on a best-effort basis — an audit
/// failure never changes the outcome (the D-064 discipline).
/// </summary>
public sealed class AccountDeletionService : IAccountDeletionService
{
    private readonly IdentityDbContext _db;
    private readonly IUserRepository _userRepository;
    private readonly ICurrentUserService _currentUser;
    private readonly IAdministratorGuard _administratorGuard;
    private readonly IUserDeletionGuard _deletionGuard;
    private readonly IIdentityAdminAuthorizer _authorizer;
    private readonly IIdentityEventPublisher _eventPublisher;
    private readonly IIdentityAuditRecorder _audit;
    private readonly TimeProvider _time;
    private readonly IMemoryCache? _cache;
    private readonly IPasswordHasher _hasher;

    public AccountDeletionService(
        IdentityDbContext db,
        IUserRepository userRepository,
        ICurrentUserService currentUser,
        IAdministratorGuard administratorGuard,
        IUserDeletionGuard deletionGuard,
        IIdentityAdminAuthorizer authorizer,
        IIdentityEventPublisher eventPublisher,
        IIdentityAuditRecorder audit,
        TimeProvider time,
        IMemoryCache? cache = null,
        IPasswordHasher? hasher = null)
    {
        _db = db;
        _userRepository = userRepository;
        _currentUser = currentUser;
        _administratorGuard = administratorGuard;
        _deletionGuard = deletionGuard;
        _authorizer = authorizer;
        _eventPublisher = eventPublisher;
        _audit = audit;
        _time = time;
        _cache = cache;
        _hasher = hasher ?? new CoreKit.Identity.Security.PasswordHasher();
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    public async Task<IdentityResult<AccountDeletionRequestDto>> RequestAsync(
        AccountDeletionRequestInput input, CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.AccessDenied("You must be signed in to request account deletion.");

        var user = await _userRepository.FindByIdAsync(userId, ct);
        if (user is null)
            return IdentityErrors.NotFound("User");

        // Google-only account: no password step-up exists to present.
        // Refuse plainly (set a password first) rather than weakening
        // the A-08 step-up to session-only for deletion.
        if (user.PasswordHash is null)
            return IdentityErrors.PasswordNotSet;

        // Audit A-08: password step-up — a stolen access token alone must
        // not deactivate/file deletion for the account.
        if (input is null || string.IsNullOrEmpty(input.Password)
            || _hasher.Verify(user.PasswordHash, input.Password) == PasswordCheckResult.Failed)
            return IdentityErrors.WrongCurrentPassword;

        var pending = await PendingForAsync(userId, ct);
        if (pending is not null && !user.IsActive)
            return Common.IdentityResult.Success(ToDto(pending));

        if (user.IsActive && await _administratorGuard.IsLastActiveAdministratorAsync(userId, ct))
            return IdentityErrors.Conflict("The last active administrator cannot request account deletion.");

        // Audit A-05: request row + deactivation commit in ONE transaction;
        // a conflict leaves neither behind (no stuck Pending on a live
        // account). A pre-existing Pending on a reactivated account is
        // reconciled by deactivating again under the same request.
        var now = Now();
        var request = pending ?? new AccountDeletionRequest
        {
            Id = Guid.NewGuid(), UserId = userId,
            Status = AccountDeletionRequestStatus.Pending, RequestedAt = now
        };
        CoreKit.Identity.Common.IdentityError? txError = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            txError = null;
            if (pending is null)
            {
                _db.AccountDeletionRequests.Add(request);
                await _db.SaveChangesAsync(ct);
            }
            if (user.IsActive)
            {
                var deactivated = await _userRepository.TryDeactivateAsync(
                    userId, user.SecurityVersion, now, ct);
                if (deactivated != CredentialUpdateResult.Updated)
                {
                    txError = IdentityErrors.Conflict(
                        "The account was changed by another request. Please try again.");
                    await transaction.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return;
                }
            }
            await transaction.CommitAsync(ct);
        });
        if (txError is not null)
            return txError;
        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        await _audit.RecordAsync(IdentityAuditEventTypes.AccountDeletionRequested, userId, null, ct);
        return Common.IdentityResult.Success(ToDto(request));
    }

    public async Task<IdentityResult<AccountDeletionRequestDto>> CancelOwnAsync(CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.AccessDenied("You must be signed in to cancel account deletion.");
        var pending = await PendingForAsync(userId, ct);
        if (pending is null)
            return IdentityErrors.NotFound("Pending account deletion request");
        pending.Status = AccountDeletionRequestStatus.Cancelled;
        await _db.SaveChangesAsync(ct);
        await _audit.RecordAsync(IdentityAuditEventTypes.AccountDeletionCancelled, userId, null, ct);
        return Common.IdentityResult.Success(ToDto(pending));
    }

    public async Task<IdentityResult<AccountDeletionRequestDto>> GetOwnAsync(CancellationToken ct = default)
    {
        if (_currentUser.UserId is not { } userId)
            return IdentityErrors.AccessDenied("You must be signed in to view your deletion request.");
        var latest = await _db.AccountDeletionRequests.AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.RequestedAt).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        return latest is null
            ? IdentityErrors.NotFound("Account deletion request")
            : Common.IdentityResult.Success(ToDto(latest));
    }

    public async Task<IdentityResult<IReadOnlyList<AccountDeletionRequestDto>>> ListPendingAsync(CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(IdentityAdminOperation.ReadUsers, ct))
            return IdentityErrors.AccessDenied("You cannot view deletion requests.");
        var rows = await _db.AccountDeletionRequests.AsNoTracking()
            .Where(x => x.Status == AccountDeletionRequestStatus.Pending)
            .OrderBy(x => x.RequestedAt).ThenBy(x => x.Id)
            .ToListAsync(ct);
        return Common.IdentityResult.Success<IReadOnlyList<AccountDeletionRequestDto>>(
            rows.Select(ToDto).ToArray());
    }

    public async Task<IdentityResult<AccountDeletionRequestDto>> ExecuteAsync(Guid userId, CancellationToken ct = default)
    {
        if (!await _authorizer.IsAllowedAsync(IdentityAdminOperation.DeleteUsers, ct))
            return IdentityErrors.AccessDenied("You cannot execute account deletions.");

        if (_currentUser.UserId is not { } actorId)
            return IdentityErrors.AccessDenied("You cannot execute account deletions.");

        if (actorId == userId)
            return IdentityErrors.Forbidden("You cannot execute your own account deletion.");

        var request = await PendingForAsync(userId, ct);
        if (request is null)
            return IdentityErrors.NotFound("Pending account deletion request");

        var user = await _userRepository.FindForUpdateAsync(userId, ct);
        if (user is null)
            return IdentityErrors.NotFound("User");
        // The filing leg deactivated via ExecuteUpdate, which bypasses the
        // change tracker: a tracked snapshot can still read IsActive=true.
        // Reload so the A-05 stale-request guard sees database truth.
        if (_db.Entry(user).State != EntityState.Detached)
            await _db.Entry(user).ReloadAsync(ct);
        // Audit A-05: never execute against a reactivated (live) account.
        if (user.IsActive)
            return IdentityErrors.Conflict(
                "The account is active again; the deletion request is stale and must be cancelled or re-filed.");

        CoreKit.Identity.Common.IdentityError? txError = null;
        AccountDeletionRequestDto? executed = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            txError = null;

            if (await _administratorGuard.IsLastActiveAdministratorAsync(userId, ct))
            {
                txError = IdentityErrors.Conflict("The last active administrator cannot be deleted.");
                await transaction.RollbackAsync(ct);
                return;
            }

            // §9 last-owner protection: a user who still owns an active
            // tenant cannot be deleted — ownership moves first.
            if (!await _deletionGuard.CanDeleteUserAsync(userId, ct))
            {
                txError = IdentityErrors.Conflict(
                    "Cannot delete a user who is an owner of an active tenant. Transfer ownership first.");
                await transaction.RollbackAsync(ct);
                return;
            }

            var now = Now();
            _userRepository.StageDelete(user);
            await _eventPublisher.PublishAsync(new IdentityUserDeleted(userId, now), ct);

            request.Status = AccountDeletionRequestStatus.Executed;
            request.ExecutedAt = now;
            request.ExecutedByUserId = actorId;

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            executed = ToDto(request);
        });

        if (txError is not null)
            return txError;

        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        await _audit.RecordAsync(IdentityAuditEventTypes.AccountDeletionExecuted, userId, null, ct);
        return Common.IdentityResult.Success(executed!);
    }

    private Task<AccountDeletionRequest?> PendingForAsync(Guid userId, CancellationToken ct)
        => _db.AccountDeletionRequests
            .FirstOrDefaultAsync(x => x.UserId == userId
                && x.Status == AccountDeletionRequestStatus.Pending, ct);

    private static AccountDeletionRequestDto ToDto(AccountDeletionRequest row) => new(
        row.Id, row.UserId, row.Status, row.RequestedAt, row.ExecutedAt, row.ExecutedByUserId);
}
