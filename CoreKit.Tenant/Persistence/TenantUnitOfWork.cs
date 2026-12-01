

namespace CoreKit.Tenant.Persistence;

public enum SaveOutcome
{
    Saved,

    /// <summary>A unique or foreign-key rule refused the change, usually because of a race.</summary>
    ConstraintViolation,

    /// <summary>Someone else changed the same tenant first.</summary>
    ConcurrencyConflict
}

/// <summary>
/// Saves everything staged by the repositories in one transaction, so a change and its audit entry
/// are stored together or not at all.
/// </summary>
public interface ITenantUnitOfWork
{
    Task<SaveOutcome> SaveAsync(CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="work"/> inside a PostgreSQL transaction-scoped advisory lock when supported
    /// (joining an existing ambient transaction if one is active), committing only when <paramref name="shouldCommit"/> returns true.
    /// </summary>
    Task<T> ExecuteWithAdvisoryLockAsync<T>(
        string lockKey,
        Func<CancellationToken, Task<(T Result, bool Commit)>> work,
        CancellationToken ct = default);
}

public sealed class TenantUnitOfWork : ITenantUnitOfWork
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly TenantDbContext _db;
    private readonly ILogger<TenantUnitOfWork> _logger;

    public TenantUnitOfWork(TenantDbContext db, ILogger<TenantUnitOfWork> logger)
    {
        _db = db;
        _logger = logger;
    }

    private static bool IsConflictSqlState(DbUpdateException ex)
        => (ex.InnerException is Npgsql.PostgresException { SqlState: { } s }
            && (s.StartsWith("23", StringComparison.Ordinal) || s == "40001" || s == "40P01"))
           || (ex.InnerException is { } inner
               && inner.GetType().Name == "SqliteException"
               && inner.GetType().GetProperty("SqliteErrorCode")?.GetValue(inner) is 19);

    public async Task<SaveOutcome> SaveAsync(CancellationToken ct = default)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return SaveOutcome.Saved;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "A tenant change lost a concurrency check.");
            _db.ChangeTracker.Clear();
            return SaveOutcome.ConcurrencyConflict;
        }
        catch (DbUpdateException ex) when (IsConflictSqlState(ex))
        {
            _logger.LogError(ex, "A tenant change was refused by the database.");
            _db.ChangeTracker.Clear();
            return SaveOutcome.ConstraintViolation;
        }
    }

    public async Task<T> ExecuteWithAdvisoryLockAsync<T>(
        string lockKey,
        Func<CancellationToken, Task<(T Result, bool Commit)>> work,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockKey);
        ArgumentNullException.ThrowIfNull(work);

        if (_db.Database.ProviderName != NpgsqlProviderName || _db.Database.CurrentTransaction is not null)
        {
            if (_db.Database.ProviderName == NpgsqlProviderName && _db.Database.CurrentTransaction is not null)
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
            }

            var (res, _) = await work(ct);
            return res;
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

                var (res, commit) = await work(ct);
                if (commit)
                    await tx.CommitAsync(ct);
                else
                    await tx.RollbackAsync(ct);

                return res;
            }
            catch
            {
                _db.ChangeTracker.Clear();
                throw;
            }
        });
    }
}

public static class SaveOutcomeExtensions
{
    /// <summary>Null when the save worked.</summary>
    public static TenantError? ToError(this SaveOutcome outcome) => outcome switch
    {
        SaveOutcome.Saved => null,
        _ => TenantErrors.SaveConflict
    };
}