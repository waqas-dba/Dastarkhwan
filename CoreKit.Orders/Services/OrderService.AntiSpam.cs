using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;

namespace CoreKit.Orders.Services;

/// <summary>
/// S-02 (L4-02 + L5-04): the anonymous-placement anti-spam gate, shared by
/// the website plane (PlacePublicOrderAsync, which the main-branch route
/// delegates to) and the QR dine-in plane (PlacePublicDineInOrderAsync).
/// Staff placement never passes through here and is never throttled.
///
/// Position in both flows is deliberate: AFTER store/branch (or table
/// token/session) resolution and request validation, so unknown stores and
/// malformed requests keep their existing oracle-free answers and never
/// consume quota — and BEFORE the creation funnel, so a refused burst
/// creates no order, notification, delivery job or COD row. The refusal is
/// one additive code/message for every leg (IP, phone, branch, session):
/// which limit tripped is never disclosed. A downstream funnel refusal
/// releases the reservation, as does a funnel exception/cancellation
/// (client abort — released, then rethrown unchanged, so an abort-flood
/// cannot hold slots with zero orders); a placed order commits it (see
/// AnonymousOrderAntiSpamGuard for the full semantics and the
/// single-instance MVP limit).
/// </summary>
public sealed partial class OrderService
{
    private bool TryReserveAnonymousOrder(Guid tenantId, Guid branchId, Guid? tableSessionId,
        string? customerPhone, string? idempotencyKey,
        out AnonymousOrderAntiSpamGuard.Lease lease)
    {
        // Behind a reverse proxy this is the proxy's address unless
        // forwarded headers are configured — the same posture as the
        // existing store.public IP partition. A missing address skips the
        // IP leg only; phone/branch/session legs still apply.
        var ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString();
        // One customer, one bucket, however they spell the number.
        var phone = OrdersPhone.Normalize(customerPhone) ?? customerPhone?.Trim();
        return _antiSpam.TryReserve(
            new AnonymousOrderAttempt(ip, phone, tenantId, branchId, tableSessionId, idempotencyKey),
            UtcNow, out lease);
    }

    private static OrdersResult<T> AntiSpamRefusal<T>()
        => Fail<T>(AnonymousOrderAntiSpamGuard.RefusalCode,
            AnonymousOrderAntiSpamGuard.RefusalMessage, 429);
}
