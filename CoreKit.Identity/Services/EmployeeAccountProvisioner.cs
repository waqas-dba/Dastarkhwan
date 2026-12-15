using CoreKit.Identity.Contracts;
using CoreKit.Identity.Repositories;
using Microsoft.Extensions.Caching.Memory;

namespace CoreKit.Identity.Services;

/// <summary>
/// D-154 employee account provisioning. Depends only on Identity's own
/// context/hasher/audit — no Tenant/Access/Store references, so it
/// cannot close a DI cycle. Dedupe is exact normalized email+mobile;
/// a creator-shown activation link is issued only for an account this
/// flow just created, or reissued for a pending member of the same
/// tenant (orchestration-checked) — never for a pre-existing
/// unconfirmed account (account-takeover guard).
/// </summary>
public sealed class EmployeeAccountProvisioner : IEmployeeAccountProvisioner
{
    public static readonly TimeSpan ActivationLifetime = TimeSpan.FromHours(72);

    private readonly IdentityDbContext _db;
    private readonly IPasswordHasher _hasher;
    private readonly IIdentityAuditRecorder _audit;
    private readonly TimeProvider _time;
    private readonly IMemoryCache? _cache;
    private readonly IEmployeeActivationMembershipGuard? _membershipGuard;
    private readonly IIdentitySystemScope? _systemScope;

    public EmployeeAccountProvisioner(
        IdentityDbContext db, IPasswordHasher hasher,
        IIdentityAuditRecorder audit, TimeProvider time,
        IMemoryCache? cache = null,
        IEmployeeActivationMembershipGuard? membershipGuard = null,
        IIdentitySystemScope? systemScope = null)
    {
        _db = db;
        _hasher = hasher;
        _audit = audit;
        _time = time;
        _cache = cache;
        _membershipGuard = membershipGuard;
        _systemScope = systemScope;
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    public async Task<EmployeeProvisionResult> ProvisionAsync(
        string displayName, string email, string mobile,
        Guid actorUserId, Guid tenantId, CancellationToken ct = default)
    {
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0)
            return Fail(EmployeeProvisionStatus.ValidationFailed,
                "The employee name is required.");
        if (name.Length > DisplayNameValidator.MaxLength)
            return Fail(EmployeeProvisionStatus.ValidationFailed,
                $"The employee name is too long (max {DisplayNameValidator.MaxLength} characters).");
        var cleanEmail = email?.Trim() ?? string.Empty;
        if (!EmailValidator.IsValid(cleanEmail))
            return Fail(EmployeeProvisionStatus.ValidationFailed,
                "A valid email address is required.");
        var normalizedMobile = MobileValidator.Normalize(mobile);
        if (normalizedMobile is null)
            return Fail(EmployeeProvisionStatus.ValidationFailed,
                "A valid mobile number is required.");

        var normalizedEmail = IdentityNormalizer.NormalizeEmail(cleanEmail);
        var byEmail = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
        var byMobile = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.NormalizedMobile == normalizedMobile, ct);

        if (byEmail is not null || byMobile is not null)
            return Existing(byEmail, byMobile);

        var now = Now();
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = cleanEmail,
            NormalizedEmail = normalizedEmail,
            Mobile = normalizedMobile,
            NormalizedMobile = normalizedMobile,
            // Unusable random credential: nobody knows it, login is also
            // blocked by the unconfirmed email until activation.
            PasswordHash = _hasher.Hash(OpaqueToken.Generate(32)),
            DisplayName = name,
            IsActive = true,
            EmailConfirmed = false,
            MustChangePassword = true,
            CreatedAt = now
        };
        _db.Users.Add(user);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Lost a create race: re-read and apply the dedupe rules.
            _db.ChangeTracker.Clear();
            byEmail = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
            byMobile = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.NormalizedMobile == normalizedMobile, ct);
            if (byEmail is not null || byMobile is not null)
                return Existing(byEmail, byMobile);
            throw;
        }

        var link = await IssueTokenAsync(user.Id, actorUserId, tenantId, ct);
        await _audit.RecordAsync(IdentityAuditEventTypes.EmployeeAccountProvisioned,
            user.Id, $"actor:{actorUserId};tenant:{tenantId:N}", ct);
        return new EmployeeProvisionResult(EmployeeProvisionStatus.Created,
            user.Id, link.Token, link.ExpiresAt, null);
    }

    private static EmployeeProvisionResult Existing(User? byEmail, User? byMobile)
    {
        if (byEmail is null || byMobile is null || byEmail.Id != byMobile.Id)
            return Fail(EmployeeProvisionStatus.ContactConflict,
                "The email and mobile do not belong to the same account. Check the details.");
        if (!byEmail.IsActive)
            return Fail(EmployeeProvisionStatus.InactiveAccount,
                "This account cannot be added. Ask the person to contact support.");
        return new EmployeeProvisionResult(
            byEmail.EmailConfirmed
                ? EmployeeProvisionStatus.ReusedActive
                : EmployeeProvisionStatus.ReusedPending,
            byEmail.Id, null, null, null);
    }

    private static EmployeeProvisionResult Fail(EmployeeProvisionStatus status, string message)
        => new(status, null, null, null, message);

    public async Task<EmployeeActivationLink?> ReissueActivationAsync(
        Guid userId, Guid actorUserId, Guid tenantId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        // Pending = active and email UNCONFIRMED only (review M4).
        // A confirmed account still flagged MustChangePassword (e.g.
        // admin-created, email verified, password not yet changed)
        // must never be reissuable — that would let a manager set a
        // new password on a verified account.
        if (user is null || !user.IsActive || user.EmailConfirmed)
            return null;
        var link = await IssueTokenAsync(userId, actorUserId, tenantId, ct);
        await _audit.RecordAsync(IdentityAuditEventTypes.EmployeeActivationReissued,
            userId, $"actor:{actorUserId};tenant:{tenantId:N}", ct);
        return link;
    }

    private async Task<EmployeeActivationLink> IssueTokenAsync(
        Guid userId, Guid actorUserId, Guid tenantId, CancellationToken ct)
    {
        var now = Now();
        var raw = OpaqueToken.Generate(32);
        var expires = now.Add(ActivationLifetime);
        await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            // Newest-only per (user, tenant): every earlier open link
            // for this user IN THIS TENANT dies. Scoping by TenantId is
            // load-bearing twice over — a manager in tenant B must not
            // kill tenant A's pending link (lane-5 F-06), and under the
            // activation-token RLS policy the tenant leg can only see
            // this tenant's rows anyway, so an unscoped revoke would
            // silently half-apply post-activation.
            await _db.AccountActivationTokens
                .Where(t => t.UserId == userId && t.TenantId == tenantId
                    && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, (DateTime?)now), innerCt);
            _db.AccountActivationTokens.Add(new AccountActivationToken
            {
                Id = Guid.NewGuid(), UserId = userId, TenantId = tenantId,
                CreatedByUserId = actorUserId, TokenHash = OpaqueToken.Hash(raw),
                CreatedAt = now, ExpiresAt = expires
            });
            await _db.SaveChangesAsync(innerCt);
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);
        return new EmployeeActivationLink(raw, expires);
    }

    public async Task RevokeActivationAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
    {
        var now = Now();
        await _db.AccountActivationTokens
            .Where(t => t.UserId == userId && t.TenantId == tenantId
                && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, (DateTime?)now), ct);
    }

    public async Task<Common.IdentityResult> ActivateAsync(
        string token, string newPassword, CancellationToken ct = default)
    {
        var invalid = new Common.IdentityError(IdentityErrorKind.Validation,
            "employee.activation_invalid",
            "This activation link is invalid or has expired. Ask your manager for a new link.");
        if (string.IsNullOrWhiteSpace(token))
            return invalid;
        var policyError = PasswordPolicy.Validate(newPassword);
        if (policyError is not null)
            return IdentityErrors.Validation(policyError);

        // RLS (Phase 2 Lane B): redemption is anonymous/pre-auth — no
        // tenant GUC exists yet, and the token row itself carries the
        // tenant binding, so the lookup/claim must run in system scope
        // or the tenant_isolation policy hides every row
        // post-activation. The token hash is the credential; the
        // membership re-check below still binds redemption to the
        // token's tenant. Null scope (RLS off) is a no-op.
        using var systemScope = _systemScope?.EnterSystem();

        var hash = OpaqueToken.Hash(token.Trim());
        var row = await _db.AccountActivationTokens.AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        var now = Now();
        if (row is null || row.UsedAt is not null || row.RevokedAt is not null
            || row.ExpiresAt <= now || !row.User.IsActive
            || row.User.EmailConfirmed)
            return invalid;
        // Review M5: the token's tenant binding is enforced, not
        // just stamped — membership must still exist and not be
        // suspended/removed at redemption. Unwired guard fails
        // closed (Integration registers it in the real host).
        if (_membershipGuard is null
            || !await _membershipGuard.IsActiveMemberAsync(row.TenantId, row.UserId, ct))
            return invalid;
        if (PasswordPolicy.Validate(newPassword, row.User.Email) is { } emailPolicyError)
            return IdentityErrors.Validation(emailPolicyError);

        var passwordHash = _hasher.Hash(newPassword);
        var userId = row.UserId;
        var done = await IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            // Atomic single-use claim.
            var claimed = await _db.AccountActivationTokens
                .Where(t => t.Id == row.Id && t.UsedAt == null && t.RevokedAt == null
                    && t.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, (DateTime?)now), innerCt);
            if (claimed == 0)
            {
                await tx.RollbackAsync(innerCt);
                return false;
            }
            var updated = await _db.Users
                .Where(u => u.Id == userId && u.IsActive && !u.EmailConfirmed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PasswordHash, passwordHash)
                    .SetProperty(u => u.EmailConfirmed, true)
                    .SetProperty(u => u.MustChangePassword, false)
                    .SetProperty(u => u.SecurityVersion, u => u.SecurityVersion + 1)
                    .SetProperty(u => u.UpdatedAt, (DateTime?)now), innerCt);
            if (updated == 0)
            {
                await tx.RollbackAsync(innerCt);
                return false;
            }
            await RefreshTokenRevocation.RevokeAllForUserAsync(
                _db, userId, "EmployeeActivated", now, innerCt);
            await tx.CommitAsync(innerCt);
            return true;
        }, ct);
        if (!done)
            return invalid;
        _cache?.Remove(SecurityVersionCacheKeys.For(userId));
        await _audit.RecordAsync(IdentityAuditEventTypes.EmployeeAccountActivated,
            userId, $"tenant:{row.TenantId:N}", ct);
        return Common.IdentityResult.Success();
    }

    public async Task<IReadOnlyDictionary<Guid, EmployeeAccountState>> GetStatesAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var ids = userIds.Distinct().ToList();
        var rows = await _db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.IsActive, u.EmailConfirmed })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id,
            r => new EmployeeAccountState(r.IsActive, r.EmailConfirmed));
    }

    public async Task<Common.IdentityResult> UpdateDetailsAsync(
        Guid userId, string? displayName, string? mobile,
        Guid actorUserId, CancellationToken ct = default)
    {
        string? name = null;
        if (displayName is not null)
        {
            name = displayName.Trim();
            if (name.Length == 0)
                return IdentityErrors.Validation("The employee name is required.");
            if (name.Length > DisplayNameValidator.MaxLength)
                return IdentityErrors.Validation(
                    $"The employee name is too long (max {DisplayNameValidator.MaxLength} characters).");
        }
        string? normalizedMobile = null;
        if (mobile is not null)
        {
            normalizedMobile = MobileValidator.Normalize(mobile);
            if (normalizedMobile is null)
                return IdentityErrors.Validation("A valid mobile number is required.");
            var holder = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.NormalizedMobile == normalizedMobile, ct);
            if (holder is not null && holder.Id != userId)
                return new Common.IdentityError(IdentityErrorKind.Conflict,
                    "employee.contact_conflict",
                    "That mobile number belongs to another account.");
        }
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return IdentityErrors.NotFound("Employee");
        if (name is not null) user.DisplayName = name;
        if (normalizedMobile is not null)
        {
            user.Mobile = normalizedMobile;
            user.NormalizedMobile = normalizedMobile;
        }
        user.UpdatedAt = Now();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return new Common.IdentityError(IdentityErrorKind.Conflict,
                "employee.contact_conflict",
                "That mobile number belongs to another account.");
        }
        await _audit.RecordAsync(IdentityAuditEventTypes.EmployeeDetailsUpdated,
            userId, $"actor:{actorUserId}", ct);
        return Common.IdentityResult.Success();
    }
}
