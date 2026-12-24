using System.Diagnostics;
namespace CoreKit.Access.Persistence;

public enum SaveOutcome
{
    Saved,

    /// <summary>A unique or foreign-key rule refused the change, usually because of a race.</summary>
    ConstraintViolation,

    /// <summary>Someone else changed the same role first.</summary>
    ConcurrencyConflict
}

/// <summary>Saves everything staged by the repositories in one transaction, so a change and its audit entry go together.</summary>
public interface IAccessUnitOfWork
{
    Task<SaveOutcome> SaveAsync(CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="work"/> inside a transaction while holding a PostgreSQL
    /// transaction-scoped advisory lock for <paramref name="lockKey"/>, then saves.
    /// Serializes concurrent logical operations on the same key.
    /// </summary>
    Task<SaveOutcome> SaveWithAdvisoryLockAsync(
        string lockKey, Func<CancellationToken, Task> work, CancellationToken ct = default);

    Task<DateTime?> LatestInvalidationSinceAsync(
        string scopeType, Guid scopeId, Guid? userId, DateTime sinceUtc, CancellationToken ct = default);

    /// <summary>
    /// Stages a cross-instance cache invalidation so the next <see cref="SaveAsync"/> or
    /// <see cref="SaveWithAdvisoryLockAsync"/> commits it in the same transaction as the role, assignment,
    /// or membership change that caused it. Other nodes observe the record through
    /// <see cref="LatestInvalidationSinceAsync"/> and drop their now-stale in-memory entry, so an
    /// authorization change propagates across instances without waiting for the cache TTL.
    /// A null <paramref name="userId"/> records a scope-wide invalidation (a role definition changed).
    /// </summary>
    void StageCacheInvalidation(string scopeType, Guid scopeId, Guid? userId);
}

public sealed class AccessUnitOfWork : IAccessUnitOfWork
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly AccessDbContext _db;
    private readonly ILogger<AccessUnitOfWork> _logger;
    private readonly TimeProvider _time;

    public AccessUnitOfWork(AccessDbContext db, ILogger<AccessUnitOfWork> logger, TimeProvider? time = null)
    {
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private static bool IsConflictSqlState(DbUpdateException ex)
        => (ex.InnerException is Npgsql.PostgresException { SqlState: { } s }
            && (s.StartsWith("23", StringComparison.Ordinal) || s == "40001" || s == "40P01"))
           || (ex.InnerException is { } inner
               && inner.GetType().Name == "SqliteException"
               && inner.GetType().GetProperty("SqliteErrorCode")?.GetValue(inner) is 19);

    public async Task<SaveOutcome> SaveAsync(CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await _db.SaveChangesAsync(ct);
            stopwatch.Stop();
            _logger.LogInformation("[TRANSACTION] Save completed | DurationMs={DurationMs}", stopwatch.ElapsedMilliseconds);
            return SaveOutcome.Saved;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "[TRANSACTION] Save conflicted | DurationMs={DurationMs}", stopwatch.ElapsedMilliseconds);
            _db.ChangeTracker.Clear();
            return SaveOutcome.ConcurrencyConflict;
        }
        catch (DbUpdateException ex) when (IsConflictSqlState(ex))
        {
            stopwatch.Stop();
            _logger.LogError(ex, "[TRANSACTION] Save rejected by database | DurationMs={DurationMs}", stopwatch.ElapsedMilliseconds);
            _db.ChangeTracker.Clear();
            return SaveOutcome.ConstraintViolation;
        }
    }

    public async Task<SaveOutcome> SaveWithAdvisoryLockAsync(
        string lockKey, Func<CancellationToken, Task> work, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockKey);
        ArgumentNullException.ThrowIfNull(work);

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var stopwatch = Stopwatch.StartNew();
            _logger.LogInformation("[TRANSACTION] Transaction started | Purpose=AdvisoryLock | Lock={LockKey}", lockKey);
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                if (_db.Database.ProviderName == NpgsqlProviderName)
                {
                    // hashtextextended returns bigint -> matches pg_advisory_xact_lock(bigint)
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }
                await work(ct);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                stopwatch.Stop();
                _logger.LogInformation(
                    "[TRANSACTION] Transaction committed | Purpose=AdvisoryLock | Lock={LockKey} | DurationMs={DurationMs}",
                    lockKey, stopwatch.ElapsedMilliseconds);
                return SaveOutcome.Saved;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                stopwatch.Stop();
                _logger.LogWarning(ex, "[TRANSACTION] Save conflicted | Lock={LockKey} | DurationMs={DurationMs}",
                    lockKey, stopwatch.ElapsedMilliseconds);
                _db.ChangeTracker.Clear();
                return SaveOutcome.ConcurrencyConflict;
            }
            catch (DbUpdateException ex) when (IsConflictSqlState(ex))
            {
                stopwatch.Stop();
                _logger.LogError(ex, "[TRANSACTION] Save rejected by database | Lock={LockKey} | DurationMs={DurationMs}",
                    lockKey, stopwatch.ElapsedMilliseconds);
                _db.ChangeTracker.Clear();
                return SaveOutcome.ConstraintViolation;
            }
            catch
            {
                stopwatch.Stop();
                try { await tx.RollbackAsync(ct); } catch { /* best effort */ }
                _logger.LogError("[TRANSACTION] Transaction failed | Purpose=AdvisoryLock | Lock={LockKey} | DurationMs={DurationMs}",
                    lockKey, stopwatch.ElapsedMilliseconds);
                _db.ChangeTracker.Clear();
                throw;
            }
        });
    }

    public async Task<DateTime?> LatestInvalidationSinceAsync(
        string scopeType, Guid scopeId, Guid? userId, DateTime sinceUtc, CancellationToken ct = default)
    {
        var query = _db.CacheInvalidations.AsNoTracking()
            .Where(x => x.ScopeType == scopeType && x.ScopeId == scopeId && x.OccurredAt > sinceUtc);
        if (userId is { } uid)
            query = query.Where(x => x.UserId == null || x.UserId == uid);
        else
            query = query.Where(x => x.UserId == null);
        return await query.MaxAsync(x => (DateTime?)x.OccurredAt, ct);
    }

    public void StageCacheInvalidation(string scopeType, Guid scopeId, Guid? userId)
    {
        _db.CacheInvalidations.Add(new AccessCacheInvalidation
        {
            Id = Guid.NewGuid(),
            ScopeType = scopeType,
            ScopeId = scopeId,
            UserId = userId,
            OccurredAt = _time.GetUtcNow().UtcDateTime
        });
    }
}

internal static class SaveOutcomeExtensions
{
    /// <summary>Null when the save worked.</summary>
    public static AccessError? ToError(this SaveOutcome outcome) => outcome switch
    {
        SaveOutcome.Saved => null,
        _ => AccessErrors.SaveConflict
    };
}