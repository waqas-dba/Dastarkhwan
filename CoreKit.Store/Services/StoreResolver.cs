using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// The IStoreResolver implementation: explicit-tenant reads for trusted server code in
/// other modules (the SubscriptionEntitlementReader precedent). Queries bypass the
/// tenant query filter with IgnoreQueryFilters and always name their tenant — a
/// missing store answers null, and no permission guard applies because callers are
/// composition-internal, never request-driven.
/// </summary>
public sealed class StoreResolver : IStoreResolver, IBranchResolver, IStoreAvailability
{
    private readonly StoreDbContext _db;
    private readonly IStoreTenantStatusChecker? _tenantStatus;
    private readonly StoreEntitlementGate? _entitlements;

    public StoreResolver(StoreDbContext db, IStoreTenantStatusChecker? tenantStatus = null,
        StoreEntitlementGate? entitlements = null)
    {
        _db = db;
        _tenantStatus = tenantStatus;
        _entitlements = entitlements;
    }

    public async Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new StoreSummary(x.Id, x.TenantId, x.Slug, x.Status, x.IsPublic))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => (StoreStatus?)x.Status)
            .FirstOrDefaultAsync(ct);

    // Branch resolution (ST-03) follows the same discipline: the tenant is always
    // named explicitly, so a branch id belonging to another tenant answers null —
    // indistinguishable from a branch that does not exist.

    public async Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IsMain && x.Status != StoreBranchStatus.Closed)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .ToListAsync(ct);

    // Channel eligibility (ST-07, STR-FR-016/STR-SEC-013): the four concepts
    // composed as independent legs over the same resolver terms. The entitlement
    // leg reads through the ST-02 gate on EVERY call (use-time re-validation;
    // the gate's memoisation is scope-bound, so this stays one reader call per
    // key per request) and an unwired gate denies it, fail closed — the legs are
    // never poisoned by each other, so a downgrade reads as configured-but-not-
    // entitled rather than collapsing into a bare false. The availability leg IS
    // the ST-06 verdict below, called literally: lifecycle, store status, tenant
    // status (T-3) and hours can never be re-derived here and diverge. The
    // authorization leg of STR-FR-016 is a staff-action concept and lives at the
    // endpoint/service layer, not in this customer-operation verdict.

    public async Task<BranchChannelEligibilityDto?> GetBranchChannelEligibilityAsync(
        Guid tenantId, Guid branchId, BranchChannel channel, DateTime utcInstant, CancellationToken ct = default)
    {
        var branch = await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new { x.DineInEnabled, x.TakeawayEnabled, x.WhatsAppOrderingEnabled, x.DeliveryEnabled })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;

        // An undefined channel value (reachable through a numeric cast in server
        // code) names no column and no key: every leg answers false rather than
        // throwing or default-mapping onto a real channel.
        var (featureKey, configured) = channel switch
        {
            BranchChannel.DineIn => (StoreFeatureKeys.DineIn, branch.DineInEnabled),
            BranchChannel.Takeaway => (StoreFeatureKeys.Takeaway, branch.TakeawayEnabled),
            BranchChannel.WhatsAppOrdering => (StoreFeatureKeys.WhatsAppOrdering, branch.WhatsAppOrderingEnabled),
            BranchChannel.Delivery => (StoreFeatureKeys.Delivery, branch.DeliveryEnabled),
            _ => ((string?)null, false)
        };
        if (featureKey is null)
            return new BranchChannelEligibilityDto(branchId, channel, false, false, false, false);

        var entitled = _entitlements is not null
            && await _entitlements.HasFeatureAsync(tenantId, featureKey, ct);
        var verdict = await GetBranchAvailabilityAsync(tenantId, branchId, utcInstant, ct);
        var isOpen = verdict?.IsOpen ?? false;
        return new BranchChannelEligibilityDto(branchId, channel, entitled, configured, isOpen,
            entitled && configured && isOpen);
    }

    // Availability (ST-06, STR-FR-019): the verdict composes LIFECYCLE first and
    // schedule second — a branch that is not Active, under a store that is not
    // Active, verdicts closed with no intervals and no next opening (closed,
    // never an error; a schedule that may never take effect is not advertised).
    // Tenant status (T-3, STR-SEC-009) is composed on the GuardTenantActiveAsync
    // posture: a non-Active tenant, a checker that throws, OR NO CHECKER WIRED
    // all verdict closed — the resolver has no anonymous system caller, so there
    // is no composition in which skipping the tenant check is safe. Production
    // wiring always registers the bridge (Integration); a composition without it
    // gets closed verdicts, visibly, rather than open ones, silently (D-050).

    public async Task<BranchAvailabilityDto?> GetBranchAvailabilityAsync(Guid tenantId, Guid branchId, DateTime utcInstant, CancellationToken ct = default)
    {
        var branch = await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new { x.Id, x.StoreId, x.Status, x.Timezone })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;

        var closed = new BranchAvailabilityDto(branchId, false, Array.Empty<BranchHoursIntervalDto>(), null, null);
        if (branch.Status != StoreBranchStatus.Active) return closed;
        var storeStatus = await _db.Stores.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == branch.StoreId && x.TenantId == tenantId)
            .Select(x => (StoreStatus?)x.Status)
            .FirstOrDefaultAsync(ct);
        if (storeStatus != StoreStatus.Active) return closed;
        if (_tenantStatus is null) return closed;
        bool tenantActive;
        try { tenantActive = await _tenantStatus.IsActiveAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return closed; }
        if (!tenantActive) return closed;

        var weekly = await _db.BranchHours.AsNoTracking().Where(x => x.BranchId == branchId).ToListAsync(ct);
        // The evaluator only ever looks at branch-local yesterday through
        // today+6 (the A2 window), so the special-date load is windowed to the
        // same span — a branch's special-date history must not grow the hot
        // path. When the timezone cannot be resolved the evaluator fails closed
        // anyway; the window then falls back to the UTC date.
        var windowStart = LocalDate(branch.Timezone, utcInstant).AddDays(-1);
        var windowEnd = windowStart.AddDays(7);
        var specials = await _db.BranchSpecialHours.AsNoTracking()
            .Where(x => x.BranchId == branchId && x.Date >= windowStart && x.Date <= windowEnd)
            .ToListAsync(ct);
        var hours = BranchHoursComposition.Compose(branch.Timezone, weekly, specials);
        return BranchHoursEvaluator.Evaluate(branchId, hours, utcInstant);
    }

    private static DateOnly LocalDate(string timezone, DateTime utcInstant)
    {
        var utc = DateTime.SpecifyKind(utcInstant, DateTimeKind.Utc);
        return TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out var zone)
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone))
            : DateOnly.FromDateTime(utc);
    }
}
