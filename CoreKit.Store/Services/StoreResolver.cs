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
public sealed class StoreResolver : IStoreResolver, IBranchResolver, IStoreAvailability, ITableContextResolver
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

    // Table-context resolution (ST-08, STR-FR-022 / STR-SEC-003/007): the one
    // resolver surface whose input is a CREDENTIAL, not an identifier — the
    // token is the association, so no request data can steer its scope (the
    // named STR-SEC-017 exception recorded in D-052). Every rejection answers
    // the same null: malformed token, unknown hash, revoked or rotated code,
    // inactive table, non-Active branch, dine-in not configured, non-Active
    // store, non-Active tenant, dine-in not entitled are indistinguishable —
    // there is no validity oracle. Checks run cheap-first (STR-NFR-002): the
    // syntactic gate costs zero queries, an unknown token exactly one indexed
    // lookup, the status chain rides the SAME projected join, tenant status
    // follows, and the entitlement read — the expensive leg — comes last.
    // Nothing is cached in either direction: a cached success could resurrect
    // a revoked code inside its TTL, a cached failure could kill a live one.
    //
    // What is deliberately NOT checked here: hours/availability (a valid code
    // scanned at a closed hour still resolves — the consumer composes the
    // ST-07 eligibility verdict for the open leg; context answers "where am
    // I", eligibility answers "may I order now"), the section's active flag
    // (sections are dumb labels, STR-FR-020), and the store's IsPublic flag
    // (it governs the slug storefront, STR-FR-027 — a printed table code is a
    // physical-presence artifact, not a web listing).

    public async Task<TableContextDto?> ResolveTableContextAsync(string? token, CancellationToken ct = default)
    {
        if (!TableQrToken.IsWellFormed(token)) return null;
        var tokenHash = TableQrToken.Hash(token!);

        var chain = await (
            from qr in _db.BranchTableQrs.AsNoTracking()
            join table in _db.BranchTables.AsNoTracking() on qr.TableId equals table.Id
            join branch in _db.Branches.IgnoreQueryFilters().AsNoTracking() on table.BranchId equals branch.Id
            join store in _db.Stores.IgnoreQueryFilters().AsNoTracking() on branch.StoreId equals store.Id
            join section in _db.BranchSections.AsNoTracking() on table.SectionId equals section.Id into sections
            from section in sections.DefaultIfEmpty()
            where qr.TokenHash == tokenHash
            select new
            {
                QrStatus = qr.Status,
                QrBranchId = qr.BranchId,
                TableId = table.Id,
                TableName = table.Name,
                TableIsActive = table.IsActive,
                TableBranchId = table.BranchId,
                SectionId = table.SectionId,
                SectionName = section != null ? section.Name : null,
                BranchId = branch.Id,
                BranchTenantId = branch.TenantId,
                BranchCode = branch.Code,
                BranchName = branch.Name,
                BranchStatus = branch.Status,
                BranchDineInEnabled = branch.DineInEnabled,
                StoreId = store.Id,
                StoreSlug = store.Slug,
                StoreName = store.Name,
                StoreStatus = store.Status
            }).FirstOrDefaultAsync(ct);

        if (chain is null) return null;
        // The denormalized BranchId stamped on the QR row at issue must agree
        // with the table's actual branch: a disagreement means the row was
        // forged or corrupted, and a forged row fails closed like any other
        // rejection (STR-SEC-003's verified chain).
        if (chain.QrStatus != BranchTableQrStatus.Active) return null;
        if (chain.QrBranchId != chain.TableBranchId) return null;
        if (!chain.TableIsActive) return null;
        if (chain.BranchStatus != StoreBranchStatus.Active) return null;
        if (!chain.BranchDineInEnabled) return null;
        if (chain.StoreStatus != StoreStatus.Active) return null;

        // Tenant status (T-3) on the resolver posture (D-050): unwired checker,
        // throwing checker and non-Active tenant all fail closed.
        if (_tenantStatus is null) return null;
        bool tenantActive;
        try { tenantActive = await _tenantStatus.IsActiveAsync(chain.BranchTenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        if (!tenantActive) return null;

        // Entitlement LAST (STR-NFR-002): the gate is the sole reader call site
        // and fails closed on every non-grant shape, an unwired gate included.
        if (_entitlements is null) return null;
        if (!await _entitlements.HasFeatureAsync(chain.BranchTenantId, StoreFeatureKeys.DineIn, ct)) return null;

        return new TableContextDto(chain.BranchTenantId, chain.StoreId, chain.StoreSlug, chain.StoreName,
            chain.BranchId, chain.BranchCode, chain.BranchName,
            chain.TableId, chain.TableName, chain.SectionId, chain.SectionName);
    }

    private static DateOnly LocalDate(string timezone, DateTime utcInstant)
    {
        var utc = DateTime.SpecifyKind(utcInstant, DateTimeKind.Utc);
        return TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out var zone)
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone))
            : DateOnly.FromDateTime(utc);
    }
}
