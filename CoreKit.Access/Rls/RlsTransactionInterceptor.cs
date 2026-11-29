using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Access.Rls;

/// <summary>A rolled-back transaction also reverts session-level set_config calls made inside it.</summary>
public sealed class RlsTransactionInterceptor : DbTransactionInterceptor
{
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
}
