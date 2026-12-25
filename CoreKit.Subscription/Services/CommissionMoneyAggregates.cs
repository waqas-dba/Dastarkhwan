using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// BILL-11 perf leg: set-based money aggregates. PostgreSQL sums
/// decimal server-side (GroupBy/Sum in the database, only the
/// aggregate rows cross); the SQLite test store cannot aggregate
/// decimal (EF stores it as TEXT and refuses Sum), so the
/// fallback projects the amount column and sums in memory over
/// the identical predicate — same figures, different execution,
/// and the PG leg is what production runs. Callers pass the
/// already-scoped query (tenant filter intact or explicitly
/// ignored behind a platform guard); this helper never widens
/// or narrows a predicate.
/// </summary>
internal static class CommissionMoneyAggregates
{
    internal static bool ServerSide(DbContext db)
        => db.Database.ProviderName == CommissionAccrualCore.NpgsqlProviderName;

    internal static async Task<decimal> SumAsync<T>(
        IQueryable<T> query, Expression<Func<T, decimal>> selector,
        bool serverSide, CancellationToken ct)
        => serverSide
            ? await query.SumAsync(selector, ct)
            : (await query.Select(selector).ToListAsync(ct)).Sum();

    /// <summary>Signed adjustment net for a scoped adjustment set:
    /// ManualDebit − ManualCredit − RefundReversal legs are the
    /// caller's choice via <paramref name="sign"/> per kind; kinds
    /// mapping to 0 are excluded. Server-side this is one grouped
    /// aggregate (kind → sum, at most a handful of rows back);
    /// the fallback sums the (kind, amount) projection.</summary>
    internal static async Task<decimal> SignedAdjustmentSumAsync(
        IQueryable<Domain.CommissionAdjustment> query,
        Func<string, decimal> sign, bool serverSide, CancellationToken ct)
    {
        if (serverSide)
        {
            var byKind = await query
                .GroupBy(x => x.Kind)
                .Select(g => new { Kind = g.Key, Total = g.Sum(x => x.Amount) })
                .ToListAsync(ct);
            return byKind.Sum(x => sign(x.Kind) * x.Total);
        }
        var rows = await query
            .Select(x => new { x.Kind, x.Amount }).ToListAsync(ct);
        return rows.Sum(x => sign(x.Kind) * x.Amount);
    }
}
