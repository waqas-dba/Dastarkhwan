using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CoreKit.Identity.Repositories;

/// <summary>
/// Runs a database unit of work inside a transaction wrapped by the DbContext execution strategy,
/// joining an existing ambient transaction when one is already active.
/// </summary>
internal static class IdentityDbExecution
{
    public static async Task<T> RunInTransactionAsync<T>(
        IdentityDbContext db,
        Func<IDbContextTransaction, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is { } ambient)
            return await work(new JoinedTransaction(ambient), ct);

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            return await work(tx, ct);
        });
    }
}
