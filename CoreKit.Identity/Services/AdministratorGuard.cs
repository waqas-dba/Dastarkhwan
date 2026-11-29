using CoreKit.Access.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CoreKit.Identity.Services;

public sealed class AdministratorGuard : IAdministratorGuard
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string LockKey = PlatformInvariants.AdministratorsLockKey;

    private readonly IPlatformAdministratorProvider _provider;
    private readonly IdentityDbContext _db;

    public AdministratorGuard(IPlatformAdministratorProvider provider,
        IUserRepository userRepository,
        IdentityDbContext db)
    {
        _provider = provider;
        _db = db;
    }

    public async Task<bool> IsLastActiveAdministratorAsync(Guid userId, CancellationToken ct = default)
    {
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        IDbContextTransaction? transaction = null;
        if (ownsTransaction)
            transaction = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (_db.Database.ProviderName == NpgsqlProviderName)
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({LockKey}, 0))", ct);
            }
            var result = await CheckAsync(userId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return result;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
    }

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
