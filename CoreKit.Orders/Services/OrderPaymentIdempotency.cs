using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Shared;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// P1 payload binding for order money rows: one canonical fingerprint
/// for every OrderPayment creation path (counter payment, refund, COD
/// ledger collection), stored beside the idempotency key. A replay
/// under the same key must present the identical fingerprint — tenant,
/// order, kind, amount, method and normalized reference — or it
/// conflicts (409). Rows recorded before the binding shipped carry a
/// null fingerprint and fall back to the legacy field comparison.
/// </summary>
internal static class OrderPaymentIdempotency
{
    public const string PaymentKind = "order-payment";
    public const string RefundKind = "order-refund";
    public const string CodCollectionKind = "cod-collection";

    public static string Fingerprint(
        Guid tenantId, Guid orderId, string kind, decimal amount,
        OrderPaymentMethod method, string? reference)
        => IdempotencyFingerprint.Compute(
            kind, tenantId.ToString("N"), orderId.ToString("N"),
            IdempotencyFingerprint.Amount(amount), method.ToString(),
            string.IsNullOrWhiteSpace(reference) ? null : reference.Trim());

    /// <summary>True when the stored row is the same recording the
    /// replayed payload describes: fingerprint equality when the row
    /// carries one, otherwise the caller's legacy field comparison.</summary>
    public static bool Matches(
        OrderPayment stored, string fingerprint, Func<bool> legacySameDetails)
        => stored.IdempotencyFingerprint is not null
            ? stored.IdempotencyFingerprint == fingerprint
            : legacySameDetails();

    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>
    /// Review fix (tenant-scope race): the tenant-scoped key check is
    /// check-then-insert, and the only unique index is (OrderId, key) —
    /// two concurrent recordings of the same key against DIFFERENT
    /// orders of one tenant both passed the check and both ledgered.
    /// This runs the check + insert + save of every money path
    /// (counter payment, refund, COD ledger) inside one transaction
    /// holding a PostgreSQL advisory transaction lock keyed by
    /// hash(tenant + key), so same-key recordings serialize across
    /// orders and kinds and the loser re-reads the winner's row and
    /// replays/conflicts. The lock is transaction-scoped: commit or
    /// rollback releases it, a crashed request cannot strand it.
    /// Non-PostgreSQL providers (SQLite test harness) skip the lock
    /// call — SQLite serializes writers itself — and keep the
    /// transaction. The execution-strategy wrapper is the house
    /// discipline (Catalog/Delivery) so an operator-enabled
    /// EnableRetryOnFailure cannot reject the explicit transaction;
    /// a transient retry re-runs <paramref name="body"/>, whose
    /// tenant-key check then replays a committed winner, and whose
    /// in-memory order totals make an uncommitted retry refuse
    /// (fail-safe 409, client retries the key) rather than
    /// double-ledger.
    /// <paramref name="shouldCommit"/> is read after the body: the
    /// body sets it only once its SaveChanges succeeded. Every other
    /// exit (replay, conflict, validation, a failed save whose batch
    /// may already have executed the insert) rolls back — committing
    /// a failed batch could persist a payment row without its order
    /// totals. A body that rolled back explicitly to re-read a race
    /// winner (a unique violation aborts the PostgreSQL transaction)
    /// leaves no current transaction, and nothing is committed.
    /// </summary>
    public static async Task<T> RunTenantKeyLockedAsync<T>(
        OrdersDbContext db, Guid tenantId, string idempotencyKey,
        Func<Task<T>> body, Func<bool> shouldCommit, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (db.Database.ProviderName == NpgsqlProviderName)
            {
                var lockKey = $"orders:payment-idempotency:{tenantId:N}:{idempotencyKey}";
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
            }
            var result = await body();
            if (shouldCommit() && db.Database.CurrentTransaction is not null)
                await tx.CommitAsync(ct);
            return result;
        });
    }

    /// <summary>Rolls the locked transaction back so a race-loser
    /// catch can re-read the winner: on PostgreSQL a unique violation
    /// leaves the transaction aborted and every further query in it
    /// fails. No-op when no transaction is current.</summary>
    public static async Task RollbackCurrentAsync(OrdersDbContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is { } tx)
            await tx.RollbackAsync(ct);
    }
}
