using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Access.Rls;

public sealed class RlsConnectionInterceptor : DbConnectionInterceptor
{
    private readonly RlsContext _context;
    public RlsConnectionInterceptor(RlsContext context) => _context = context;

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        RlsSession.Invalidate(connection);
        RlsSession.Sync(connection, _context.Current);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        RlsSession.Invalidate(connection);
        await RlsSession.SyncAsync(connection, _context.Current, cancellationToken);
    }

    public override InterceptionResult ConnectionClosing(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        RlsSession.Reset(connection);
        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionClosingAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        await RlsSession.ResetAsync(connection, CancellationToken.None);
        return result;
    }
}
