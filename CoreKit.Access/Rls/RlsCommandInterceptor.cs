using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Access.Rls;

/// <summary>
/// Re-applies the RLS session variables when <see cref="RlsContext.Current"/> changed since the connection
/// was opened (for example a system scope entered while a connection or transaction is already open).
/// </summary>
public sealed class RlsCommandInterceptor : DbCommandInterceptor
{
    private readonly RlsContext _context;
    public RlsCommandInterceptor(RlsContext context) => _context = context;

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        RlsSession.Sync(command.Connection, _context.Current, command.Transaction);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await RlsSession.SyncAsync(command.Connection, _context.Current, cancellationToken, command.Transaction);
        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        RlsSession.Sync(command.Connection, _context.Current, command.Transaction);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await RlsSession.SyncAsync(command.Connection, _context.Current, cancellationToken, command.Transaction);
        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        RlsSession.Sync(command.Connection, _context.Current, command.Transaction);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await RlsSession.SyncAsync(command.Connection, _context.Current, cancellationToken, command.Transaction);
        return result;
    }
}
