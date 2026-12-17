using System.Security.Cryptography;
using System.Text;

namespace CoreKit.Orders.Services;

/// <summary>
/// S-02 (L4-02 + L5-04) layered anonymous-ordering anti-spam tunables, bound
/// from the "Orders:AntiSpam" configuration section (e.g.
/// Orders__AntiSpam__PhoneLimit=5). Every default is sized for a low-volume
/// restaurant whose genuine customers must never notice the guard, while a
/// scripted burst hits a wall within minutes:
///
///   IP      20 placements / 10 min per restaurant (tenant) — placement-only
///           (browsing keeps its own generous store.public partition), and
///           scoped per tenant so one carrier-NAT egress ordering from many
///           restaurants is not throttled across all of them combined.
///           Deliberately far above one customer: a whole carrier-NAT
///           egress / shop Wi-Fi of genuine customers ordering from the
///           same restaurant in the same 10 minutes still fits.
///   Phone    5 placements / 15 min per branch — one customer ordering,
///           correcting and ordering again for family fits; a fake-order
///           script must rotate numbers constantly to keep going.
///   Branch  30 placements / 10 min — the distributed-IP backstop: even with
///           fresh IPs and phones, one branch can be flooded with at most
///           ~3 anonymous orders/minute sustained, and the sliding window
///           frees capacity continuously instead of in one cliff.
///   Session 10 placements / 30 min AND 30 per sitting (12 h window) per
///           table session — a table sending rounds (starters, mains,
///           drinks, dessert, extras) fits easily; a photographed-QR flood
///           into one open session is capped even from rotating IPs.
///   AutoOpen 6 NEW guest-opened sittings / 60 min per table (S-03) —
///           scan-and-order validate/placement creating a sitting is
///           capped separately from ordering into one, so a photographed
///           QR cannot reopen a table staff keep closing all day.
///           Joining a live sitting and staff opening are never capped;
///           genuine table turnover (a sitting every 10 minutes,
///           sustained) still fits.
///
/// Setting Enabled=false is the operator escape hatch (e.g. a branch whose
/// genuine volume outgrows these defaults before the values are retuned).
/// Values below 1 are clamped to 1 rather than silently disabling a leg.
/// </summary>
public sealed class AnonymousOrderAntiSpamOptions
{
    public const string SectionName = "Orders:AntiSpam";

    public bool Enabled { get; set; } = true;
    public int IpLimit { get; set; } = 20;
    public int IpWindowMinutes { get; set; } = 10;
    public int PhoneLimit { get; set; } = 5;
    public int PhoneWindowMinutes { get; set; } = 15;
    public int BranchLimit { get; set; } = 30;
    public int BranchWindowMinutes { get; set; } = 10;
    public int TableSessionLimit { get; set; } = 10;
    public int TableSessionWindowMinutes { get; set; } = 30;
    public int TableSessionTotalLimit { get; set; } = 30;
    public int TableSessionTotalWindowMinutes { get; set; } = 720;
    public int TableAutoOpenLimit { get; set; } = 6;
    public int TableAutoOpenWindowMinutes { get; set; } = 60;
}

/// <summary>One anonymous placement attempt as the guard sees it. Phone is the
/// OrdersPhone-normalized form when it parses (so 03…, 923… and +923… are one
/// customer), otherwise the trimmed raw value. Ip is null when the transport
/// carries no remote address — that leg is then skipped, never bucketed
/// under a shared "unknown" that would throttle unrelated customers.</summary>
public sealed record AnonymousOrderAttempt(
    string? Ip,
    string? Phone,
    Guid TenantId,
    Guid BranchId,
    Guid? TableSessionId,
    string? IdempotencyKey);

/// <summary>
/// S-02 in-memory sliding-window velocity guard for the anonymous placement
/// planes (website + QR dine-in). Registered as a SINGLETON in AddOrders:
/// the counters must outlive one request, so a scoped/per-request instance
/// would count nothing. MVP limit, stated plainly: counters are per-process
/// — with more than one API instance each instance enforces the full limit
/// independently (effective ceiling multiplies by instance count) and a
/// restart clears the windows. That is acceptable for the single-instance
/// MVP deployment; a shared store (DB/Redis) is the scale-out step, and no
/// paid/CAPTCHA service is involved either way.
///
/// Semantics:
///  - Reserve-then-settle: a passing attempt RESERVES its slot in every leg
///    before the placement funnel runs, so a concurrent burst cannot all
///    slip past a peek. The caller commits on success (slot kept) or
///    releases on refusal AND on funnel exception/cancellation (slot
///    freed, exception rethrown), so price-changed / closed /
///    out-of-area answers never burn a genuine customer's quota and an
///    attacker cannot lock a branch with invalid attempts alone.
///  - Refused attempts record nothing: retrying during a refusal does not
///    extend the wait; capacity returns progressively as the sliding
///    window moves.
///  - The same idempotency key from the same phone at the same branch (and
///    session) is the SAME attempt: it is always allowed through without
///    consuming another slot, so network retries and idempotent replays
///    are never throttled. A script must mint a fresh key per fake order,
///    and each fresh key consumes quota — exactly what the legs cap.
///  - Which leg tripped is never disclosed: the caller answers one plain
///    orders.too_many_orders refusal for every leg.
///  - Bucket keys are HMACs under a per-process random key: raw phone
///    numbers and IPs are never held in guard state.
/// </summary>
public sealed class AnonymousOrderAntiSpamGuard
{
    /// <summary>The one additive refusal code for every leg (S-02).</summary>
    public const string RefusalCode = "orders.too_many_orders";

    /// <summary>Plain words, no leg disclosed, retry guidance included. The
    /// frontend maps the code to its own copy; this is the fallback detail.</summary>
    public const string RefusalMessage =
        "Too many orders were sent in a short time, so this order was not placed. " +
        "Please wait a few minutes and try again. If you need your food now, please call the shop.";

    private const int SweepThreshold = 8192;

    private readonly AnonymousOrderAntiSpamOptions _options;
    private readonly byte[] _keyMaterial = RandomNumberGenerator.GetBytes(32);
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Entry>> _buckets = new(StringComparer.Ordinal);

    public AnonymousOrderAntiSpamGuard(AnonymousOrderAntiSpamOptions? options = null)
        => _options = options ?? new AnonymousOrderAntiSpamOptions();

    private sealed record Entry(DateTime AtUtc, string AttemptId);

    /// <summary>A reserved slot across every leg. Commit keeps it (order
    /// placed); Release frees it (placement refused downstream). Settling
    /// twice is a no-op, as is settling a duplicate-attempt lease.</summary>
    public sealed class Lease
    {
        private readonly AnonymousOrderAntiSpamGuard? _guard;
        private readonly IReadOnlyList<(string Bucket, string AttemptId)> _slots;
        private int _settled;

        internal Lease(AnonymousOrderAntiSpamGuard? guard,
            IReadOnlyList<(string Bucket, string AttemptId)> slots)
        {
            _guard = guard;
            _slots = slots;
        }

        internal static Lease NoOp { get; } = new(null, Array.Empty<(string, string)>());

        public void Commit() => Interlocked.Exchange(ref _settled, 1);

        public void Release()
        {
            if (Interlocked.Exchange(ref _settled, 1) == 0)
                _guard?.ReleaseSlots(_slots);
        }
    }

    /// <summary>Atomically checks every leg and, only if all pass, records
    /// the reservation in all of them. Returns false (recording nothing)
    /// when any leg is at its limit.</summary>
    public bool TryReserve(AnonymousOrderAttempt attempt, DateTime nowUtc, out Lease lease)
    {
        lease = Lease.NoOp;
        if (!_options.Enabled) return true;

        var attemptId = Hash($"attempt:{attempt.TenantId:N}:{attempt.BranchId:N}:" +
            $"{attempt.TableSessionId?.ToString("N") ?? "-"}:{attempt.Phone ?? "-"}:" +
            $"{attempt.IdempotencyKey?.Trim() ?? "-"}");
        var legs = Legs(attempt);

        lock (_gate)
        {
            // Prune BEFORE the replay-exemption check: each leg's entry
            // expires with that leg's window, so a committed attempt's
            // exemption is window-bounded — replaying the same key long
            // after every window has passed is a fresh attempt that
            // consumes a fresh slot, never an exemption that persists
            // indefinitely because the replay path skipped pruning.
            foreach (var leg in legs)
            {
                if (!_buckets.TryGetValue(leg.Bucket, out var entries)) continue;
                Prune(entries, nowUtc.AddMinutes(-leg.WindowMinutes));
                if (entries.Count == 0) _buckets.Remove(leg.Bucket);
            }

            // Same attempt retried/replayed within its windows: already
            // counted once.
            if (legs.Any(leg => _buckets.TryGetValue(leg.Bucket, out var entries)
                    && entries.Any(e => e.AttemptId == attemptId)))
                return true;

            foreach (var leg in legs)
            {
                if (!_buckets.TryGetValue(leg.Bucket, out var entries)) continue;
                if (entries.Count >= leg.Limit) return false;
            }

            var slots = new List<(string, string)>(legs.Count);
            foreach (var leg in legs)
            {
                if (!_buckets.TryGetValue(leg.Bucket, out var entries))
                    _buckets[leg.Bucket] = entries = new List<Entry>();
                entries.Add(new Entry(nowUtc, attemptId));
                slots.Add((leg.Bucket, attemptId));
            }
            if (_buckets.Count > SweepThreshold) Sweep(nowUtc);
            lease = new Lease(this, slots);
            return true;
        }
    }

    /// <summary>S-03: reserve one NEW guest auto-opened sitting for a
    /// table. Same reserve-then-settle lease as placement: commit when
    /// the sitting row is created, release when creation loses the
    /// open race or fails, so only sittings that actually started
    /// consume the cap. Each call is its own attempt (no replay
    /// exemption — a second new sitting is a second opening). Returns
    /// false, recording nothing, when the table is at its cap; the
    /// caller then behaves join-only (validate answers no live
    /// session, placement answers orders.table_not_open) and staff
    /// can still open the table by hand.</summary>
    public bool TryReserveTableAutoOpen(Guid tenantId, Guid tableId,
        DateTime nowUtc, out Lease lease)
    {
        lease = Lease.NoOp;
        if (!_options.Enabled) return true;
        var bucket = Hash($"table-auto-open:{tenantId:N}:{tableId:N}");
        var attemptId = Hash($"table-auto-open-attempt:{Guid.NewGuid():N}");
        var window = Math.Max(1, _options.TableAutoOpenWindowMinutes);
        lock (_gate)
        {
            if (_buckets.TryGetValue(bucket, out var entries))
            {
                Prune(entries, nowUtc.AddMinutes(-window));
                if (entries.Count == 0) _buckets.Remove(bucket);
                else if (entries.Count >= Math.Max(1, _options.TableAutoOpenLimit))
                    return false;
            }
            if (!_buckets.TryGetValue(bucket, out entries))
                _buckets[bucket] = entries = new List<Entry>();
            entries.Add(new Entry(nowUtc, attemptId));
            if (_buckets.Count > SweepThreshold) Sweep(nowUtc);
            lease = new Lease(this, new[] { (bucket, attemptId) });
            return true;
        }
    }

    private void ReleaseSlots(IReadOnlyList<(string Bucket, string AttemptId)> slots)
    {
        lock (_gate)
        {
            foreach (var (bucket, attemptId) in slots)
            {
                if (!_buckets.TryGetValue(bucket, out var entries)) continue;
                entries.RemoveAll(e => e.AttemptId == attemptId);
                if (entries.Count == 0) _buckets.Remove(bucket);
            }
        }
    }

    private List<(string Bucket, int Limit, int WindowMinutes)> Legs(AnonymousOrderAttempt attempt)
    {
        var legs = new List<(string, int, int)>(5);
        if (!string.IsNullOrWhiteSpace(attempt.Ip))
            // Tenant-scoped: one NAT egress ordering from many restaurants
            // gets the IP allowance at each, not one allowance across all.
            legs.Add((Hash($"ip:{attempt.TenantId:N}:{attempt.Ip.Trim()}"),
                Math.Max(1, _options.IpLimit), Math.Max(1, _options.IpWindowMinutes)));
        if (!string.IsNullOrWhiteSpace(attempt.Phone))
            legs.Add((Hash($"phone:{attempt.TenantId:N}:{attempt.BranchId:N}:{attempt.Phone.Trim()}"),
                Math.Max(1, _options.PhoneLimit), Math.Max(1, _options.PhoneWindowMinutes)));
        legs.Add((Hash($"branch:{attempt.TenantId:N}:{attempt.BranchId:N}"),
            Math.Max(1, _options.BranchLimit), Math.Max(1, _options.BranchWindowMinutes)));
        if (attempt.TableSessionId is { } sessionId)
        {
            legs.Add((Hash($"session:{sessionId:N}"),
                Math.Max(1, _options.TableSessionLimit),
                Math.Max(1, _options.TableSessionWindowMinutes)));
            legs.Add((Hash($"session-total:{sessionId:N}"),
                Math.Max(1, _options.TableSessionTotalLimit),
                Math.Max(1, _options.TableSessionTotalWindowMinutes)));
        }
        return legs;
    }

    private static void Prune(List<Entry> entries, DateTime cutoffUtc)
        => entries.RemoveAll(e => e.AtUtc <= cutoffUtc);

    /// <summary>Memory bound: only recorded (allowed) attempts create
    /// buckets, and each bucket holds at most its leg limit, but distinct
    /// phones/IPs/sessions accumulate. Expired buckets are swept once the
    /// map grows past the threshold; the longest window bounds retention.</summary>
    private void Sweep(DateTime nowUtc)
    {
        var longest = new[]
        {
            _options.IpWindowMinutes, _options.PhoneWindowMinutes,
            _options.BranchWindowMinutes, _options.TableSessionWindowMinutes,
            _options.TableSessionTotalWindowMinutes,
            _options.TableAutoOpenWindowMinutes
        }.Max();
        var cutoff = nowUtc.AddMinutes(-Math.Max(1, longest));
        foreach (var bucket in _buckets.Keys.ToList())
        {
            Prune(_buckets[bucket], cutoff);
            if (_buckets[bucket].Count == 0) _buckets.Remove(bucket);
        }
    }

    private string Hash(string value)
        => Convert.ToHexStringLower(HMACSHA256.HashData(_keyMaterial, Encoding.UTF8.GetBytes(value)));
}
