using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Access.Rls;

/// <summary>
/// E-8 plumbing (RLS plan §2.2). On transaction start it re-syncs the session with
/// the transaction attached, so <see cref="RlsSession"/> applies the GUCs
/// transaction-locally and they live and die with the transaction. On every
/// transaction end — rollback, commit, or failure — it invalidates the
/// connection's applied state: a rollback reverts session-level values set inside
/// it, and a commit ends the transaction-local values, so in both cases the next
/// command must re-sync rather than trust what was applied. A savepoint rollback
/// gets the same invalidation (audit F-09): ROLLBACK TO SAVEPOINT reverts any
/// transaction-local values set after the savepoint, so the applied state can no
/// longer be trusted either; invalidating is always safe because a re-sync is
/// idempotent. The only constructor takes the <see cref="RlsContext"/> — a
/// context-less instance would silently skip the transaction-start sync
/// (audit F-18), so it no longer exists.
/// </summary>
public sealed class RlsTransactionInterceptor : DbTransactionInterceptor
{
    private readonly RlsContext _context;

    public RlsTransactionInterceptor(RlsContext context) => _context = context;

    public override DbTransaction TransactionStarted(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        RlsSession.Sync(connection, _context.Current, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await RlsSession.SyncAsync(connection, _context.Current, cancellationToken, result);
        return result;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        => RlsSession.Invalidate(transaction.Connection);

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RlsSession.Invalidate(transaction.Connection);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
        => RlsSession.Invalidate(transaction.Connection);

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RlsSession.Invalidate(transaction.Connection);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
        => RlsSession.Invalidate(transaction.Connection);

    public override Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RlsSession.Invalidate(transaction.Connection);
        return Task.CompletedTask;
    }

    public override void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData)
        => RlsSession.Invalidate(transaction.Connection);

    public override Task RolledBackToSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        RlsSession.Invalidate(transaction.Connection);
        return Task.CompletedTask;
    }
}
