using CoreKit.Identity.Contracts;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Repositories;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Services;

public sealed class AdministratorGuard : IAdministratorGuard
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string LockKey = IdentityConcurrencyInvariants.AdministratorsLockKey;

    private readonly IPlatformAdministratorProvider _provider;
    private readonly IdentityDbContext _db;

    public AdministratorGuard(IPlatformAdministratorProvider provider,
        IUserRepository userRepository,
        IdentityDbContext db)
    {
        _provider = provider;
        _db = db;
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
        var activeAdminIds = await _db.Users
            .Where(u => adminUserIds.Contains(u.Id) && u.IsActive)
            .Select(u => u.Id)
            .ToListAsync(ct);
        if (activeAdminIds.Count != 1)
            return false;
        return activeAdminIds[0] == userId;
    }
}
