using CoreKit.Identity.Contracts;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Services;

public sealed class AdministratorGuard : IAdministratorGuard
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string LockKey = IdentityConcurrencyInvariants.AdministratorsLockKey;

    private readonly IPlatformAdministratorProvider _provider;
    private readonly IdentityDbContext _db;
    private readonly bool _requireMfa;

    public AdministratorGuard(IPlatformAdministratorProvider provider,
        IUserRepository userRepository,
        IdentityDbContext db,
        IOptions<PlatformTotpOptions>? totpOptions = null)
    {
        _provider = provider;
        _db = db;
        _requireMfa = totpOptions?.Value.RequireMfa ?? false;
    }

    public Task<bool> IsLastActiveAdministratorAsync(Guid userId, CancellationToken ct = default)
        => IdentityDbExecution.RunInTransactionAsync(_db, async (tx, innerCt) =>
        {
            if (_db.Database.ProviderName == NpgsqlProviderName)
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({LockKey}, 0))", innerCt);
            }

            var result = await CheckAsync(userId, innerCt);
            await tx.CommitAsync(innerCt);
            return result;
        }, ct);

    private async Task<bool> CheckAsync(Guid userId, CancellationToken ct)
    {
        var adminUserIds = await _provider.GetPlatformAdministratorUserIdsAsync(ct);
        if (adminUserIds.Count == 0)
            return false;
        // REV-R2-02: "last administrator" means the last holder who can
        // actually sign in to the platform portal — active AND
        // email-confirmed AND, when RequireMfa is on, MFA-enrolled.
        // Counting active-only let an unconfirmed (or unenrolled)
        // second administrator mask deactivating/deleting the only
        // usable one. Same predicate as the Access-side guard through
        // IAccessUserDirectory.IsSignInCapableUserAsync. A target who
        // cannot sign in is never the last capable holder, so cleaning
        // up a stale holder stays allowed.
        var capableAdminIds = await _db.Users
            .Where(u => adminUserIds.Contains(u.Id)
                && u.IsActive && u.EmailConfirmed
                && (!_requireMfa || u.PlatformTotpEnabled))
            .Select(u => u.Id)
            .ToListAsync(ct);
        if (capableAdminIds.Count != 1)
            return false;
        return capableAdminIds[0] == userId;
    }
}
