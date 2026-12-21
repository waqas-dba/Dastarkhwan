

namespace CoreKit.Identity.Repositories;

public sealed class UserRepository : IUserRepository
{
    private readonly IdentityDbContext _db;

    public UserRepository(IdentityDbContext db) => _db = db;

    public Task<User?> FindByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task<IReadOnlyList<User>> FindByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        => ids.Count == 0
            ? Array.Empty<User>()
            : await _db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToListAsync(ct);

    public Task<User?> FindByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct = default)
        => _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);

    public Task<User?> FindByNormalizedMobileAsync(string normalizedMobile, CancellationToken ct = default)
        => _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.NormalizedMobile == normalizedMobile, ct);

    public Task<User?> FindForUpdateAsync(Guid id, CancellationToken ct = default)
        => _db.Users
            .FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task<Guid?> FindUnconfirmedActiveIdByEmailAsync(string normalizedEmail, CancellationToken ct = default)
        => _db.Users
            .AsNoTracking()
            .Where(u => u.NormalizedEmail == normalizedEmail && u.IsActive && !u.EmailConfirmed)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> EmailExistsAsync(
        string normalizedEmail, Guid? excludingUserId = null, CancellationToken ct = default)
        => _db.Users.AnyAsync(
            u => u.NormalizedEmail == normalizedEmail &&
                 (excludingUserId == null || u.Id != excludingUserId.Value),
            ct);

    public Task<bool> MobileExistsAsync(
        string normalizedMobile, Guid? excludingUserId = null, CancellationToken ct = default)
        => _db.Users.AnyAsync(
            u => u.NormalizedMobile == normalizedMobile &&
                 (excludingUserId == null || u.Id != excludingUserId.Value),
            ct);

    public async Task<(IReadOnlyList<User> Items, int TotalCount)> ListAsync(
        string? search, bool? isActive, int page, int pageSize, CancellationToken ct = default)
    {
        var users = _db.Users.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToUpperInvariant();

            users = users.Where(u =>
                u.NormalizedEmail.Contains(term) ||
                (u.DisplayName != null && u.DisplayName.ToUpper().Contains(term)));
        }

        if (isActive.HasValue)
            users = users.Where(u => u.IsActive == isActive.Value);

        var totalCount = await users.CountAsync(ct);

        var items = await users
            .OrderBy(u => u.NormalizedEmail)
            .Skip((int)Math.Min(((long)page - 1) * pageSize, int.MaxValue))
            .Take(pageSize)
            .ToListAsync(ct);

        return (items, totalCount);
    }

    public async Task<IReadOnlyList<Guid>> GetActiveUserIdsAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        if (userIds.Count == 0)
            return new List<Guid>();

        return await _db.Users
            .Where(u => userIds.Contains(u.Id) && u.IsActive)
            .Select(u => u.Id)
            .ToListAsync(ct);
    }

    public async Task<bool> CreateAsync(User user, CancellationToken ct = default)
    {
        _db.Users.Add(user);
        return await TrySaveAsync(user, ct);
    }

    public Task<bool> UpdateAsync(User user, CancellationToken ct = default)
        => TrySaveAsync(user, ct);

    public async Task<bool> RegisterFailedLoginAttemptAsync(
        Guid userId, DateTime now, DateTime lockoutEnd, int threshold, CancellationToken ct = default)
    {
        // One atomic UPDATE ... CASE transition. The database itself computes the new counter
        // value and decides whether a lockout is established, preserved, or cleared, against
        // the current row under a row lock, so concurrent requests cannot lose increments and
        // a stale clock or snapshot cannot clear a newer active lockout: every branch
        // condition is evaluated inside this single statement against the current row.
        var affected = await _db.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.AccessFailedCount, u =>
                    u.LockoutEnd != null && u.LockoutEnd <= now
                        ? 1 // previous lockout has expired: fresh failure budget
                        : u.AccessFailedCount + 1)
                .SetProperty(u => u.LockoutEnd, u =>
                    u.LockoutEnd != null && u.LockoutEnd > now
                        ? u.LockoutEnd // active lockout: never extended or replaced by this attempt
                        : (u.LockoutEnd != null && u.LockoutEnd <= now ? 1 : u.AccessFailedCount + 1) >= threshold
                            ? (DateTime?)lockoutEnd
                            : (DateTime?)null),
                ct);

        return affected > 0;
    }

    public async Task<LoginCompletion> TryCompleteSuccessfulLoginAsync(
        Guid userId, int expectedSecurityVersion, DateTime now, CancellationToken ct = default)
    {
        // Authoritative success transition: the same single statement that resets the failure
        // state also refuses to touch an inactive, currently locked, or credential-version
        // stale account, evaluated against the current row. A concurrent failed attempt that
        // establishes a lockout, or a password change that bumps the security version, before
        // this runs makes the statement match zero rows, and the caller must not issue a
        // session. "Not locked" is !(LockoutEnd IS NOT NULL AND LockoutEnd > now), which is
        // null-safe for a cleared lockout.
        var affected = await _db.Users
            .Where(u => u.Id == userId
                && u.IsActive
                && u.SecurityVersion == expectedSecurityVersion
                && !(u.LockoutEnd != null && u.LockoutEnd > now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.AccessFailedCount, 0)
                .SetProperty(u => u.LockoutEnd, (DateTime?)null),
                ct);

        if (affected > 0)
            return LoginCompletion.Completed;

        // The transition was refused. Classify the reason from the current row; this read only
        // labels the refusal, the decision not to complete the login was already made above.
        var current = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.SecurityVersion, u.LockoutEnd })
            .FirstOrDefaultAsync(ct);

        if (current is null)
            return LoginCompletion.UserMissing;
        if (!current.IsActive)
            return LoginCompletion.Inactive;
        if (current.LockoutEnd is { } lockoutEnd && lockoutEnd > now)
            return LoginCompletion.Locked;
        return LoginCompletion.VersionConflict;
    }

    public Task<CredentialUpdateResult> TryChangePasswordAsync(
        Guid userId,
        string? expectedCurrentHash,
        int expectedSecurityVersion,
        string newHash,
        DateTime now,
        bool bumpSecurityVersion,
        bool revokeSessions,
        CancellationToken ct = default,
        bool mustChangePassword = false)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            var affected = await _db.Users
                .Where(u => u.Id == userId
                    && u.PasswordHash == expectedCurrentHash
                    && u.SecurityVersion == expectedSecurityVersion)
                .ExecuteUpdateAsync(s =>
                {
                    s.SetProperty(u => u.PasswordHash, newHash)
                     .SetProperty(u => u.MustChangePassword, mustChangePassword)
                     .SetProperty(u => u.UpdatedAt, (DateTime?)now);

                    if (bumpSecurityVersion)
                        s.SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1);
                }, innerCt);

            if (affected == 0)
            {
                await transaction.RollbackAsync(innerCt);

                var current = await _db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => new { u.PasswordHash, u.SecurityVersion })
                    .FirstOrDefaultAsync(innerCt);

                if (current is null)
                    return CredentialUpdateResult.UserMissing;
                return current.PasswordHash == expectedCurrentHash
                    ? CredentialUpdateResult.VersionConflict
                    : CredentialUpdateResult.HashConflict;
            }

            if (revokeSessions)
                await RefreshTokenRevocation.RevokeAllForUserAsync(_db, userId, RefreshTokenRevokedReasons.PasswordChanged, now, innerCt);

            await transaction.CommitAsync(innerCt);

            return CredentialUpdateResult.Updated;
        }, ct);

    public Task<CredentialUpdateResult> TryDeactivateAsync(
        Guid userId, int expectedSecurityVersion, DateTime now, CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            var affected = await _db.Users
                .Where(u => u.Id == userId
                    && u.IsActive
                    && u.SecurityVersion == expectedSecurityVersion)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.IsActive, false)
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1)
                    .SetProperty(u => u.UpdatedAt, (DateTime?)now),
                    innerCt);

            if (affected == 0)
            {
                await transaction.RollbackAsync(innerCt);

                var exists = await _db.Users
                    .AsNoTracking()
                    .AnyAsync(u => u.Id == userId, innerCt);

                return exists ? CredentialUpdateResult.VersionConflict : CredentialUpdateResult.UserMissing;
            }

            await RefreshTokenRevocation.RevokeAllForUserAsync(_db, userId, RefreshTokenRevokedReasons.UserDeactivated, now, innerCt);

            await transaction.CommitAsync(innerCt);

            return CredentialUpdateResult.Updated;
        }, ct);

    /// <summary>
    /// Atomically deactivates a user AND changes their password in a single transaction.
    /// Returns CredentialUpdateResult indicating success or the type of conflict.
    /// </summary>
    public Task<CredentialUpdateResult> TryDeactivateAndChangePasswordAsync(
        Guid userId,
        int expectedSecurityVersion,
        string? expectedCurrentHash,
        string newHash,
        DateTime now,
        CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (transaction, innerCt) =>
        {
            // Single UPDATE with conditional predicates for both version and password hash.
            // If either predicate fails, affected == 0 and we rollback.
            var affected = await _db.Users
                .Where(u => u.Id == userId
                    && u.IsActive
                    && u.SecurityVersion == expectedSecurityVersion
                    && u.PasswordHash == expectedCurrentHash)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.IsActive, false)
                    .SetProperty(u => u.PasswordHash, newHash)
                    .SetProperty(u => u.MustChangePassword, true)
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1)
                    .SetProperty(u => u.UpdatedAt, (DateTime?)now),
                    innerCt);

            if (affected == 0)
            {
                await transaction.RollbackAsync(innerCt);

                var current = await _db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => new { u.IsActive, u.PasswordHash, u.SecurityVersion })
                    .FirstOrDefaultAsync(innerCt);

                if (current is null)
                    return CredentialUpdateResult.UserMissing;

                if (!current.IsActive)
                    return CredentialUpdateResult.VersionConflict; // Already deactivated (treated as version conflict)

                if (current.SecurityVersion != expectedSecurityVersion)
                    return CredentialUpdateResult.VersionConflict;

                return CredentialUpdateResult.HashConflict;
            }

            await RefreshTokenRevocation.RevokeAllForUserAsync(_db, userId, RefreshTokenRevokedReasons.AdminPasswordChange, now, innerCt);

            await transaction.CommitAsync(innerCt);

            return CredentialUpdateResult.Updated;
        }, ct);

    public async Task<bool> TryRehashPasswordAsync(
        Guid userId, string? expectedCurrentHash, int expectedSecurityVersion, string newHash, DateTime now,
        CancellationToken ct = default)
    {
        // Conditional rehash: requires the expected existing hash and version, and never bumps
        // the version or revokes sessions. If the password changed concurrently the predicate
        // matches zero rows, so a stale rehash can never overwrite a newer password.
        var affected = await _db.Users
            .Where(u => u.Id == userId
                && u.PasswordHash == expectedCurrentHash
                && u.SecurityVersion == expectedSecurityVersion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, newHash)
                .SetProperty(u => u.UpdatedAt, (DateTime?)now),
                ct);

        return affected > 0;
    }

    public async Task<int?> TryBeginPasswordResetAsync(
        Guid userId, DateTime now, int cooldownSeconds, CancellationToken ct = default)
    {
        var cutoff = now.AddSeconds(-Math.Max(cooldownSeconds, 0));
        var affected = await _db.Users
            .Where(u => u.Id == userId && u.IsActive
                && (u.LastPasswordResetRequestedAtUtc == null
                    || u.LastPasswordResetRequestedAtUtc <= cutoff))
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.LastPasswordResetRequestedAtUtc, (DateTime?)now)
                .SetProperty(u => u.PasswordResetGeneration, u => u.PasswordResetGeneration + 1), ct);
        if (affected == 0) return null;
        return await _db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => (int?)u.PasswordResetGeneration).FirstOrDefaultAsync(ct);
    }

    public async Task DeleteAsync(User user, CancellationToken ct = default)
    {
        StageDelete(user);
        await _db.SaveChangesAsync(ct);
    }

    public void StageDelete(User user)
    {
        _db.Users.Remove(user); // role links and refresh tokens are removed by the database (cascade)
    }

    private async Task<bool> TrySaveAsync(User user, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            var normalizedEmail = user.NormalizedEmail;
            var normalizedMobile = user.NormalizedMobile;
            var userId = user.Id;

            _db.ChangeTracker.Clear();

            var emailConflict = await _db.Users.AnyAsync(
                u => u.NormalizedEmail == normalizedEmail && u.Id != userId, ct);

            var mobileConflict = normalizedMobile is not null &&
                await _db.Users.AnyAsync(
                    u => u.NormalizedMobile == normalizedMobile && u.Id != userId, ct);

            if (emailConflict || mobileConflict)
                return false;

            throw;
        }
    }
}