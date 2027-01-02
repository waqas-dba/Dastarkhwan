using CoreKit.Access.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// The IStoreResolver implementation: explicit-tenant reads for trusted server code in
/// other modules (the SubscriptionEntitlementReader precedent). Queries bypass the
/// tenant query filter with IgnoreQueryFilters and always name their tenant — a
/// missing store answers null, and no permission guard applies because callers are
/// composition-internal, never request-driven.
/// </summary>
public sealed class StoreResolver : IStoreResolver, IBranchResolver, IBranchTableResolver, IStoreAvailability, ITableContextResolver, IStoreQrResolver, IStorePublicProfile, IStorePublicLookup, IBranchOrderingSettingsReader, IStorePublishedOrderingTermsReader, IStoreDomainResolver, IPlatformStoreDomainReader, IStoreUsageReader, IStoreReadinessReader
{
    private readonly StoreDbContext _db;
    private readonly IStoreTenantStatusChecker? _tenantStatus;
    private readonly StoreEntitlementGate? _entitlements;
    private readonly IRlsSystemScope? _rls;
    private readonly IDeliveryService? _delivery;
    private readonly ILogger<StoreResolver>? _logger;

    private readonly TimeProvider _time;

    public StoreResolver(StoreDbContext db, IStoreTenantStatusChecker? tenantStatus = null,
        StoreEntitlementGate? entitlements = null, IRlsSystemScope? rls = null,
        IDeliveryService? delivery = null, ILogger<StoreResolver>? logger = null,
        TimeProvider? time = null)
    {
        _db = db;
        _tenantStatus = tenantStatus;
        _entitlements = entitlements;
        _rls = rls;
        _delivery = delivery;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>S-03 failed-resolve audit: one structured log line
    /// per refused table-QR resolution, carrying the reason
    /// CATEGORY only — never the raw token and never its hash (both
    /// are secrets for log purposes, STR-SEC-016). Known-token
    /// failures additionally increment the staff-visible counter on
    /// the QR row (RecordFailedQrAttemptAsync); malformed/unknown
    /// tokens can be attributed to no tenant, so this log is their
    /// only audit trail. The caller still answers the identical
    /// null — the reason never reaches the anonymous plane.</summary>
    private void AuditFailedTableResolve(string reason, Guid? tableId = null, Guid? branchId = null)
        => _logger?.LogInformation(
            "Table QR resolution failed ({Reason}) table {TableId} branch {BranchId}.",
            reason, tableId, branchId);

    public async Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new StoreSummary(x.Id, x.TenantId, x.Slug, x.Status, x.IsPublic, x.Name))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => (StoreStatus?)x.Status)
            .FirstOrDefaultAsync(ct);

    // Branch resolution (ST-03) follows the same discipline: the tenant is always
    // named explicitly, so a branch id belonging to another tenant answers null —
    // indistinguishable from a branch that does not exist.

    public async Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain, x.Timezone, x.DeliveryPaused))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreBranchSummary?> GetBranchByIdAsync(Guid branchId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.Id == branchId)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain, x.Timezone, x.DeliveryPaused))
            .FirstOrDefaultAsync(ct);

    // Staff-receipt identity (printer module MVP): the display facts a
    // printed bill carries, composed from the branch row and its store
    // in one explicit-tenant read — same discipline as GetBranchAsync
    // (foreign ≡ missing, null). The branch's phone is its OWN copy
    // (C-A07, no store fallback); the store phone is the store's own.
    // No lifecycle leg: a historical order's receipt keeps printing
    // its branch's identity after the branch closes, exactly like the
    // table-name read below.
    public async Task<BranchReceiptIdentity?> GetBranchReceiptIdentityAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        var row = await (from branch in _db.Branches.AsPlatformAdmin().AsNoTracking()
                         join store in _db.Stores.AsPlatformAdmin().AsNoTracking()
                             on new { branch.StoreId, branch.TenantId } equals new { StoreId = store.Id, store.TenantId }
                         where branch.TenantId == tenantId && branch.Id == branchId
                         select new
                         {
                             store.LogoUrl,
                             StorePhone = store.Phone,
                             BranchPhone = branch.Phone,
                             branch.Building, branch.Street, branch.Locality, branch.Landmark,
                             branch.City, branch.District, branch.Province, branch.PostalCode,
                             branch.Country, branch.Timezone
                         })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        return new BranchReceiptIdentity(row.LogoUrl, row.StorePhone, row.BranchPhone,
            FormatBranchAddress(row.Building, row.Street, row.Locality, row.Landmark,
                row.City, row.District, row.Province, row.PostalCode, row.Country),
            row.Timezone);
    }

    /// <summary>The branch address as the one line a receipt prints:
    /// the structured parts in postal order, blanks skipped, joined
    /// with ", ". The country prints only when it is not PK (the
    /// launch market — every local receipt would otherwise carry a
    /// redundant line). All parts blank answers null: no address is
    /// printed rather than an invented one.</summary>
    internal static string? FormatBranchAddress(string? building, string? street,
        string? locality, string? landmark, string? city, string? district,
        string? province, string? postalCode, string? country)
    {
        var parts = new[] { building, street, locality, landmark, city, district, province, postalCode }
            .Select(part => part?.Trim())
            .Where(part => !string.IsNullOrEmpty(part))
            .ToList();
        var countryCode = country?.Trim();
        if (!string.IsNullOrEmpty(countryCode)
            && !string.Equals(countryCode, "PK", StringComparison.OrdinalIgnoreCase))
            parts.Add(countryCode);
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    public async Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IsMain && x.Status != StoreBranchStatus.Closed)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain, x.Timezone, x.DeliveryPaused))
            .FirstOrDefaultAsync(ct);

    // Branch-table name (public-ordering program): the table row is a
    // grandchild with no TenantId of its own (STR-SEC-004), so the
    // tenant predicate rides the branch join — a table id from
    // another tenant or another branch answers null exactly like a
    // missing one. IsActive is not a leg (see IBranchTableResolver):
    // a deactivated table's name still names a historical order's
    // table truthfully.
    public async Task<string?> GetTableNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
        => await (from table in _db.BranchTables.AsNoTracking()
                  join branch in _db.Branches.AsPlatformAdmin().AsNoTracking() on table.BranchId equals branch.Id
                  where table.Id == tableId && table.BranchId == branchId && branch.TenantId == tenantId
                  select table.Name)
            .FirstOrDefaultAsync(ct);

    /// <summary>Q-06 (L5-09): opening leg — IsActive IS a leg here,
    /// so a deactivated table cannot be opened by staff (its QR is
    /// already revoked for guests). Same tenant-through-branch
    /// predicate; inactive/foreign/missing all answer null.</summary>
    public async Task<string?> GetActiveTableNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
        => await (from table in _db.BranchTables.AsNoTracking()
                  join branch in _db.Branches.AsPlatformAdmin().AsNoTracking() on table.BranchId equals branch.Id
                  where table.Id == tableId && table.BranchId == branchId && branch.TenantId == tenantId
                      && table.IsActive
                  select table.Name)
            .FirstOrDefaultAsync(ct);

    /// <summary>Q-06 (L5-09): section name for the staff session-add
    /// snapshot, same predicate discipline; no section = null.</summary>
    public async Task<string?> GetTableSectionNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
        => await (from table in _db.BranchTables.AsNoTracking()
                  join branch in _db.Branches.AsPlatformAdmin().AsNoTracking() on table.BranchId equals branch.Id
                  join section in _db.BranchSections.AsNoTracking() on table.SectionId equals section.Id
                  where table.Id == tableId && table.BranchId == branchId && branch.TenantId == tenantId
                  select section.Name)
            .FirstOrDefaultAsync(ct);

    /// <summary>Batch twin (table-name snapshot fallback): one query
    /// for a page of table ids, same tenant predicate through the
    /// branch join; foreign/missing ids are absent from the map.</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> GetTableNamesAsync(
        Guid tenantId, IReadOnlyCollection<Guid> tableIds, CancellationToken ct = default)
    {
        if (tableIds.Count == 0) return new Dictionary<Guid, string>();
        var ids = tableIds.Distinct().ToArray();
        var rows = await (from table in _db.BranchTables.AsNoTracking()
                          join branch in _db.Branches.AsPlatformAdmin().AsNoTracking()
                              on table.BranchId equals branch.Id
                          where ids.Contains(table.Id) && branch.TenantId == tenantId
                          select new { table.Id, table.Name })
            .ToListAsync(ct);
        return rows.ToDictionary(x => x.Id, x => x.Name);
    }

    // Ordering settings (D-118, F1): the branch's delivery fee/radius and
    // location marker, composed with the PARENT STORE's tax rate in one
    // flat shape — the store leg is a second indexed probe on the branch's
    // own StoreId (never request data), and a branch whose store row is
    // somehow absent answers null like a missing branch (fail closed).
    // Same resolver discipline as above: explicit tenant, missing = null,
    // nothing cached — Orders re-reads at every placement so a settings
    // change takes effect on the next order, never retroactively.

    public async Task<BranchOrderingSettingsDto?> GetBranchOrderingSettingsAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        var branch = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new { x.StoreId, x.Latitude, x.Longitude,
                x.CashAtCounterEnabled, x.CashOnDeliveryEnabled, x.TableSessionLifetimeHours })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;
        var storeLeg = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.Id == branch.StoreId && x.TenantId == tenantId)
            .Select(x => new { x.TaxRatePercent, x.DiscountApprovalThresholdPercent, x.ServiceChargeRatePercent })
            .FirstOrDefaultAsync(ct);
        if (storeLeg is null) return null;
        return new BranchOrderingSettingsDto(branchId,
            storeLeg.TaxRatePercent, branch.Latitude, branch.Longitude,
            branch.CashAtCounterEnabled, branch.CashOnDeliveryEnabled,
            branch.TableSessionLifetimeHours, storeLeg.DiscountApprovalThresholdPercent,
            storeLeg.ServiceChargeRatePercent);
    }

    public async Task<StoreUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
    {
        var branches = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != StoreBranchStatus.Closed)
            .Select(x => new { x.Id, x.Status, x.DineInEnabled, x.TakeawayEnabled, x.WhatsAppOrderingEnabled })
            .ToListAsync(ct);
        var usesDelivery = false;
        if (_delivery is not null && branches.Count > 0)
        {
            var settings = await _delivery.GetSettingsForBranchesSystemAsync(tenantId, branches.Select(x => x.Id).ToArray(), ct);
            usesDelivery = settings.Values.Any(x => x.Enabled);
        }
        var usesDomain = await _db.StoreDomains.AsPlatformAdmin().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.Status == StoreDomainStatus.Active && x.IsPrimary, ct);
        // MVP-19: zones per branch (max), digital menu (a live store),
        // storefront customization (a saved config row). Q-02: published
        // theme (PublishedJson) as the stricter customization signal.
        var maxZones = 0;
        if (_delivery is not null && branches.Count > 0)
        {
            var settings = await _delivery.GetSettingsForBranchesSystemAsync(
                tenantId, branches.Select(x => x.Id).ToArray(), ct);
            maxZones = settings.Values.Select(v => v.Zones?.Count ?? 0).DefaultIfEmpty(0).Max();
        }
        var store = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new { x.Id, x.Status }).FirstOrDefaultAsync(ct);
        // Phase 0 downgrade truth: only a PUBLISHED theme is
        // customization usage that can block reducing the entitlement.
        // A draft-only row (never published — customers see the
        // standard look) must not block a plan change, and cover
        // visibility no longer creates a config row at all.
        var hasPublishedTheme = await _db.StorefrontConfigs.AsPlatformAdmin().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.PublishedJson != null, ct);
        var usesStorefront = hasPublishedTheme;
        // Branch usage counts every non-Closed branch — the
        // creation gate's counting rule — so downgrade impact
        // never understates usage by hiding Draft/Suspended
        // branches the limit already counts.
        return new StoreUsageDto(
            branches.Count,
            branches.Any(x => x.DineInEnabled), branches.Any(x => x.TakeawayEnabled),
            branches.Any(x => x.WhatsAppOrderingEnabled), usesDelivery, usesDomain,
            maxZones, store is not null && store.Status != StoreStatus.Closed,
            usesStorefront, hasPublishedTheme);
    }

    public async Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain, x.Timezone, x.DeliveryPaused))
            .ToListAsync(ct);

    // Readiness (OB-01): the store + per-branch completeness picture for
    // onboarding composition, on the resolver terms (explicit tenant,
    // trusted callers, no store = null). Missing legs come from the SAME
    // StoreCompleteness evaluation the activation gate refuses with, so
    // readiness and the gate can never disagree. Hours existence and
    // Delivery settings load batched (one query / one batch read for all
    // branches — no per-branch N+1 on the resume path). The main branch
    // additionally carries its availability + per-channel eligibility
    // verdicts at the caller's instant, computed by the very methods
    // below. Read-only: nothing here creates or touches a row.
    public async Task<StoreReadinessDto?> GetReadinessAsync(
        Guid tenantId, DateTime utcInstant, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var store = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .FirstOrDefaultAsync(ct);
        if (store is null) return null;

        var branches = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == store.Id)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var branchIds = branches.Select(x => x.Id).ToArray();
        var branchesWithHours = branchIds.Length == 0
            ? new HashSet<Guid>()
            : (await _db.BranchHours.AsNoTracking()
                .Where(x => branchIds.Contains(x.BranchId))
                .Select(x => x.BranchId).Distinct().ToListAsync(ct)).ToHashSet();
        var deliverySettings = _delivery is null || branchIds.Length == 0
            ? new Dictionary<Guid, BranchDeliverySettingsDto>()
            : await _delivery.GetSettingsForBranchesSystemAsync(tenantId, branchIds, ct);
        // OB-07 dine-in table leg, batched like hours.
        var branchesWithTables = branchIds.Length == 0
            ? new HashSet<Guid>()
            : (await _db.BranchTables.AsNoTracking()
                .Where(x => branchIds.Contains(x.BranchId) && x.IsActive)
                .Select(x => x.BranchId).Distinct().ToListAsync(ct)).ToHashSet();

        var branchDtos = branches.Select(branch =>
        {
            var delivery = deliverySettings.GetValueOrDefault(branch.Id);
            var paused = BranchPause.IsPausedAt(branch.PausedAtUtc, branch.PausedUntilUtc, utcInstant);
            return new StoreBranchReadinessDto(
                branch.Id, branch.Name, branch.Code, branch.IsMain, branch.Status,
                StoreCompleteness.BranchMissing(branch, branchesWithHours.Contains(branch.Id), delivery,
                    branchesWithTables.Contains(branch.Id)),
                branch.DineInEnabled, branch.TakeawayEnabled, branch.WhatsAppOrderingEnabled,
                delivery?.Enabled ?? false,
                branch.CashAtCounterEnabled, branch.CashOnDeliveryEnabled,
                paused, paused ? branch.PausedUntilUtc : null);
        }).ToArray();

        var main = branches.FirstOrDefault(x => x.IsMain && x.Status != StoreBranchStatus.Closed)
            ?? branches.FirstOrDefault(x => x.IsMain);
        BranchAvailabilityDto? availability = null;
        IReadOnlyList<BranchChannelEligibilityDto> channels = Array.Empty<BranchChannelEligibilityDto>();
        if (main is not null)
        {
            availability = await GetBranchAvailabilityAsync(tenantId, main.Id, utcInstant, ct);
            var verdicts = new List<BranchChannelEligibilityDto>(4);
            foreach (var channel in Enum.GetValues<BranchChannel>())
            {
                var verdict = await GetBranchChannelEligibilityAsync(tenantId, main.Id, channel, utcInstant, ct);
                if (verdict is not null) verdicts.Add(verdict);
            }
            channels = verdicts;
        }

        return new StoreReadinessDto(
            store.Id, store.TenantId, store.Slug, store.Status, store.IsPublic,
            !string.IsNullOrWhiteSpace(store.LogoUrl),
            StoreCompleteness.StoreMissing(store),
            branchDtos, main?.Id, availability, channels);
    }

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
        var branch = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new { x.DineInEnabled, x.TakeawayEnabled, x.WhatsAppOrderingEnabled, x.Timezone, x.DeliveryPaused })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;

        // An undefined channel value (reachable through a numeric cast in server
        // code) names no column and no key: every leg answers false rather than
        // throwing or default-mapping onto a real channel.
        // Delivery configuration is Delivery-owned: the configured leg
        // composes from the delivery settings reader (absent = disabled).
        var deliveryConfigured = channel == BranchChannel.Delivery && _delivery is not null
            && (await _delivery.GetSettingsForBranchSystemAsync(tenantId, branchId, ct))?.Enabled == true;
        var (featureKey, configured) = channel switch
        {
            BranchChannel.DineIn => (StoreFeatureKeys.DineIn, branch.DineInEnabled),
            BranchChannel.Takeaway => (StoreFeatureKeys.Takeaway, branch.TakeawayEnabled),
            BranchChannel.WhatsAppOrdering => (StoreFeatureKeys.WhatsAppOrdering, branch.WhatsAppOrderingEnabled),
            BranchChannel.Delivery => (StoreFeatureKeys.Delivery, deliveryConfigured),
            _ => ((string?)null, false)
        };
        if (featureKey is null)
            return new BranchChannelEligibilityDto(branchId, channel, false, false, false, false);

        var entitled = _entitlements is not null
            && await _entitlements.HasFeatureAsync(tenantId, featureKey, ct);
        var verdict = await GetBranchAvailabilityAsync(tenantId, branchId, utcInstant, ct);
        var isOpen = verdict?.IsOpen ?? false;
        return new BranchChannelEligibilityDto(branchId, channel, entitled, configured, isOpen,
            entitled && configured && isOpen
                && !(channel == BranchChannel.Delivery && branch.DeliveryPaused),
            // E-09: closed-leg refusal data (next opening in branch time).
            verdict?.NextOpeningUtc, branch.Timezone, branch.DeliveryPaused);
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
        var branch = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new { x.Id, x.StoreId, x.Status, x.Timezone, x.PausedAtUtc, x.PausedUntilUtc })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;

        var closed = new BranchAvailabilityDto(branchId, false, Array.Empty<BranchHoursIntervalDto>(), null, null);
        if (branch.Status != StoreBranchStatus.Active) return closed;
        var storeStatus = await _db.Stores.AsPlatformAdmin().AsNoTracking()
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
        var verdict = BranchHoursEvaluator.Evaluate(branchId, hours, utcInstant);
        // OB-14 manual pause overlays the hours verdict: closed-paused
        // even inside an open interval (overnight spill included —
        // the evaluator already resolved spill into IsOpen), today's
        // intervals stay for display, and the resume instant is the
        // next opening when one is stated. Eligibility composes this
        // verdict, so pause stops every channel at once.
        if (!BranchPause.IsPausedAt(branch.PausedAtUtc, branch.PausedUntilUtc, utcInstant))
            return verdict;
        return verdict with
        {
            IsOpen = false,
            NextOpeningUtc = branch.PausedUntilUtc ?? verdict.NextOpeningUtc,
            NextClosingUtc = null,
            IsPaused = true,
            PausedUntilUtc = branch.PausedUntilUtc
        };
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
        // Anonymous path (N-11): QR validation starts from the token with no
        // tenant context, so the chain read runs inside an explicit RLS system
        // scope — the wrap the background workers use (IRlsSystemScope,
        // registered unconditionally; null only in partial compositions).
        // Without the wrap,
        // RLS activation would fail this surface closed to "no such code" for
        // every table in every store.
        using var _ = _rls?.EnterSystem();
        if (!TableQrToken.IsWellFormed(token))
        {
            AuditFailedTableResolve("malformed");
            return null;
        }
        var tokenHash = TableQrToken.Hash(token!);

        var chain = await (
            from qr in _db.BranchTableQrs.AsNoTracking()
            join table in _db.BranchTables.AsNoTracking() on qr.TableId equals table.Id
            join branch in _db.Branches.AsPlatformAdmin().AsNoTracking() on table.BranchId equals branch.Id
            join store in _db.Stores.AsPlatformAdmin().AsNoTracking() on branch.StoreId equals store.Id
            join section in _db.BranchSections.AsNoTracking() on table.SectionId equals section.Id into sections
            from section in sections.DefaultIfEmpty()
            where qr.TokenHash == tokenHash
            select new
            {
                QrId = qr.Id,
                QrStatus = qr.Status,
                QrBranchId = qr.BranchId,
                TableId = table.Id,
                TableName = table.Name,
                TableIsActive = table.IsActive,
                TableOrderingPaused = table.OrderingPaused,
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

        if (chain is null)
        {
            AuditFailedTableResolve("unknown");
            return null;
        }
        // D-126 (B-15, detection-lite): every failure from here on is a
        // failed attempt against a token that EXISTS (its hash matched this
        // row), so it is counted on that row before answering the same null
        // — the count is staff-visible on the table read and changes nothing
        // about the answer (failures still collapse; no new oracle).
        // Malformed and unknown tokens never reach here and are counted
        // nowhere: attributing them would need attacker-steered rows.
        async Task<TableContextDto?> Fail(string reason)
        {
            AuditFailedTableResolve(reason, chain.TableId, chain.BranchId);
            await RecordFailedQrAttemptAsync(chain.QrId, ct);
            return null;
        }
        // The denormalized BranchId stamped on the QR row at issue must agree
        // with the table's actual branch: a disagreement means the row was
        // forged or corrupted, and a forged row fails closed like any other
        // rejection (STR-SEC-003's verified chain).
        if (chain.QrStatus != BranchTableQrStatus.Active) return await Fail("revoked_or_rotated");
        if (chain.QrBranchId != chain.TableBranchId) return await Fail("chain_mismatch");
        if (!chain.TableIsActive) return await Fail("table_inactive");
        if (chain.BranchStatus != StoreBranchStatus.Active) return await Fail("branch_not_active");
        if (!chain.BranchDineInEnabled) return await Fail("dine_in_not_configured");
        if (chain.StoreStatus != StoreStatus.Active) return await Fail("store_not_active");

        // Tenant status (T-3) on the resolver posture (D-050): unwired checker,
        // throwing checker and non-Active tenant all fail closed.
        if (_tenantStatus is null) return await Fail("tenant_status_unwired");
        bool tenantActive;
        try { tenantActive = await _tenantStatus.IsActiveAsync(chain.BranchTenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return await Fail("tenant_status_error"); }
        if (!tenantActive) return await Fail("tenant_not_active");

        // Entitlement LAST (STR-NFR-002): the gate is the sole reader call site
        // and fails closed on every non-grant shape, an unwired gate included.
        if (_entitlements is null) return await Fail("entitlements_unwired");
        if (!await _entitlements.HasFeatureAsync(chain.BranchTenantId, StoreFeatureKeys.DineIn, ct)) return await Fail("dine_in_not_entitled");
        var digitalMenu = await _entitlements.HasFeatureAsync(
            chain.BranchTenantId, StoreFeatureKeys.DigitalMenu, ct);

        // Dine-in verification configuration (2026-12-16), composed
        // for the placement evaluator + validate summary. Explicit
        // tenant/branch predicates from the verified chain; an
        // absent row is disabled + qr_only (null here).
        var verificationRow = await _db.BranchDineInVerifications.AsPlatformAdmin().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == chain.BranchTenantId
                && x.BranchId == chain.BranchId, ct);

        // OrderingPaused (2027-01-02) rides the context, it is NOT a
        // resolution failure: a paused table's card still resolves
        // (menu/bill visible), the Fail path above is never taken for
        // it, and no failed-attempt counter moves. Orders refuses new
        // guest order/session creation while it is set.
        return new TableContextDto(chain.BranchTenantId, chain.StoreId, chain.StoreSlug, chain.StoreName,
            chain.BranchId, chain.BranchCode, chain.BranchName,
            chain.TableId, chain.TableName, chain.SectionId, chain.SectionName,
            digitalMenu,
            verificationRow is null
                ? null
                : StoreService.ToDineInVerificationDto(verificationRow),
            chain.TableOrderingPaused);
    }

    // Store/branch QR resolution (A-02, PRD §2.2, D-134): the table
    // resolver's oracle-free discipline applied to the store's printed
    // identity. The token is the association; every rejection answers the
    // same null — malformed (zero queries, the syntactic gate), unknown
    // hash (one indexed lookup), revoked/rotated code, scope/pairing
    // mismatch, branch-scope branch not belonging to the row's store,
    // non-Active branch, non-Active store, non-Active tenant (T-3, on the
    // resolver posture: unwired or throwing checker fails closed). Nothing
    // is cached in either direction.
    //
    // Deliberate NON-legs (D-134): no entitlement leg of any kind; no
    // IsPublic leg — resolution answers "which store is this printed code
    // for", the storefront's own STR-FR-027 gate answers "may it be seen"
    // after the redirect; no hours/availability (a valid code scanned at a
    // closed hour still resolves).

    public async Task<StoreQrContextDto?> ResolveStoreQrAsync(string? token, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as
        // ResolveTableContextAsync — resolution starts from the token with
        // no tenant context.
        using var _ = _rls?.EnterSystem();
        if (!TableQrToken.IsWellFormed(token)) return null;
        var tokenHash = TableQrToken.Hash(token!);

        var chain = await (
            from qr in _db.StoreQrs.AsNoTracking()
            join store in _db.Stores.AsPlatformAdmin().AsNoTracking() on qr.StoreId equals store.Id
            join branch in _db.Branches.AsPlatformAdmin().AsNoTracking() on qr.BranchId equals branch.Id into branches
            from branch in branches.DefaultIfEmpty()
            where qr.TokenHash == tokenHash
            select new
            {
                QrStatus = qr.Status,
                QrScope = qr.Scope,
                QrStoreId = qr.StoreId,
                QrBranchId = qr.BranchId,
                StoreId = store.Id,
                StoreTenantId = store.TenantId,
                StoreSlug = store.Slug,
                StoreName = store.Name,
                StoreStatus = store.Status,
                BranchId = branch != null ? (Guid?)branch.Id : null,
                BranchStoreId = branch != null ? (Guid?)branch.StoreId : null,
                BranchCode = branch != null ? branch.Code : null,
                BranchName = branch != null ? branch.Name : null,
                BranchStatus = branch != null ? (StoreBranchStatus?)branch.Status : null
            }).FirstOrDefaultAsync(ct);

        if (chain is null) return null;
        if (chain.QrStatus != StoreQrStatus.Active) return null;
        // Scope/pairing cross-check: a store-scope row carrying a BranchId,
        // or a branch-scope row missing one, is a forged or corrupted row
        // and fails closed like any other rejection.
        if (chain.QrScope == StoreQrScope.Store && chain.QrBranchId is not null) return null;
        if (chain.QrScope == StoreQrScope.Branch)
        {
            if (chain.QrBranchId is null || chain.BranchId is null) return null;
            // The branch stamped on the row must belong to the row's store
            // (the QrBranchId cross-check precedent in the table resolver).
            if (chain.BranchStoreId != chain.QrStoreId) return null;
            if (chain.BranchStatus != StoreBranchStatus.Active) return null;
        }
        if (chain.StoreStatus != StoreStatus.Active) return null;

        // Tenant status (T-3) last, on the resolver posture (D-050):
        // unwired checker, throwing checker and non-Active tenant all fail
        // closed. There is NO entitlement leg after this — deliberately.
        if (_tenantStatus is null) return null;
        bool tenantActive;
        try { tenantActive = await _tenantStatus.IsActiveAsync(chain.StoreTenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        if (!tenantActive) return null;

        return new StoreQrContextDto(chain.StoreTenantId, chain.StoreId, chain.StoreSlug, chain.StoreName,
            chain.QrScope == StoreQrScope.Branch ? chain.BranchId : null,
            chain.QrScope == StoreQrScope.Branch ? chain.BranchCode : null,
            chain.QrScope == StoreQrScope.Branch ? chain.BranchName : null,
            chain.QrScope);
    }

    // Public profile (ST-09, STR-FR-027 / §D.10): the anonymous slug surface.
    // Resolution is one of STR-SEC-006's sanctioned IgnoreQueryFilters paths —
    // an anonymous request has no tenant context, so the tenant filters would
    // fail closed to empty; every query here predicates on the explicit
    // resolved key (slug → store → branches), never on ambient state. The
    // visibility gate is the pinned truth table: Active ∧ IsPublic ∧ tenant
    // Active (T-3, on the resolver posture — unwired or throwing checker fails
    // closed), and EVERY other state answers the same null as an unknown
    // slug, so the surface is no existence oracle. An alias answers with the
    // store's canonical slug; aliases are permanent as built (D-048) and this
    // round invents no expiry (OD-03 is the owner's, undecided).
    //
    // Query budget (STR-NFR-001): slug (1, +1 on alias miss) → branches (1) →
    // weekly hours batched by BranchId IN (…) (1) → special hours batched the
    // same way (1) → the published theme config (1, A5a — one indexed probe
    // on UNIQUE(StoreId), constant for any branch count). Availability is composed IN MEMORY from those batched
    // rows through the pure evaluator — looping GetBranchAvailabilityAsync
    // per branch would be the forbidden 2+2N shape. The composition is the
    // ST-06 verdict by construction: the lifecycle legs the verdict checks
    // (branch Active, store Active, tenant Active) are exactly this surface's
    // inclusion/gate conditions, so the evaluator over the branch's composed
    // hours IS its verdict here. Channel eligibility is likewise composed in
    // memory (entitled ∧ configured ∧ open, D-051(g); delivery also
    // ∧ cash-on-delivery on ∧ an active delivery area, E-03/E-04) with the entitlement
    // legs read ONCE per key for the whole profile through the scoped gate
    // (its memoisation makes them one reader call per key per request,
    // STR-NFR-003) — only the composed booleans are projected, never the legs.
    // Nothing is cached (STR-NFR-004).

    public async Task<StorePublicProfileDto?> GetPublicProfileAsync(string? slug, DateTime utcInstant, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        var branches = await BuildPublicBranchesAsync(store, utcInstant, onlyCode: null, ct);
        var digitalMenu = _entitlements is not null
            && await _entitlements.HasFeatureAsync(store.TenantId, StoreFeatureKeys.DigitalMenu, ct);
        // A5a: the PUBLISHED theme config joins the profile — one extra
        // indexed probe on the store's config row (present only when the
        // store has ever saved a draft). The DRAFT column is never read
        // here: unpublished edits must not leak to customers.
        var publishedThemeJson = await _db.StorefrontConfigs.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id)
            .Select(x => x.PublishedJson)
            .FirstOrDefaultAsync(ct);
        // Footer/profile flags follow the publication pointer: a kind is
        // "published" only while CurrentVersionId points at a version OF
        // THIS tenant/store/kind/policy (unpublish flips the flag even
        // though history rows remain). The pointer FK binds tenant only,
        // so a corrupt/direct write could point at another kind's (or
        // store's) version: the join predicates fail closed — flag false,
        // matching the public policy read's 404 — never claim published
        // for a policy customers cannot open (review F-4; SharePreview
        // consumes these flags, so it inherits the same fail-closed rule).
        var publishedKinds = await (from policy in _db.CustomerPolicies.AsPlatformAdmin().AsNoTracking()
                                    join version in _db.CustomerPolicyVersions.AsPlatformAdmin().AsNoTracking()
                                        on policy.CurrentVersionId equals (Guid?)version.Id
                                    where policy.TenantId == store.TenantId && policy.StoreId == store.Id
                                        && version.TenantId == policy.TenantId
                                        && version.StoreId == policy.StoreId
                                        && version.Kind == policy.Kind
                                        && version.PolicyId == policy.Id
                                    select policy.Kind).Distinct().ToArrayAsync(ct);
        return new StorePublicProfileDto(store.Slug, store.Name, store.BusinessType,
            store.DescriptionShort, store.DescriptionFull, store.LogoUrl, store.CoverUrl,
            store.Phone, store.WhatsAppNumber, store.WebsiteUrl,
            digitalMenu, branches,
            // B-08 (D-125): the store-wide tax rate joins the profile — the
            // same value Orders snapshot at placement.
            store.TaxRatePercent,
            StoreService.ParseThemeConfig(publishedThemeJson),
            store.ServiceChargeRatePercent,
            store.DefaultCurrency,
            publishedKinds.Contains(CustomerPolicyKind.PrivacyPolicy),
            publishedKinds.Contains(CustomerPolicyKind.OrderingTerms),
            // Phase 0+1 allow-list amendment: public email, social
            // identity links, the announcement ONLY while live at the
            // caller's instant (server-evaluated expiry), cover
            // visibility beside the cover picture.
            store.Email,
            store.FacebookUrl, store.InstagramUrl, store.TiktokUrl, store.YoutubeUrl,
            StoreAnnouncementRules.LiveText(store.AnnouncementText,
                store.AnnouncementEnabled, store.AnnouncementEndsAtUtc, utcInstant),
            store.ShowCover);
    }

    public async Task<PublicCustomerPolicyDto?> GetPublishedCustomerPolicyAsync(string? slug,
        CustomerPolicyKind kind, DateTime utcInstant, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(kind)) return null;
        using var scope = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        var row = await CurrentVersionRowAsync(store.TenantId, store.Id, kind, ct);
        // Public projection: no VersionId or any other internal Guid.
        return row is null ? null : new PublicCustomerPolicyDto(
            row.Kind, row.Version, row.Content, row.ContentSha256, row.PublishedAtUtc);
    }

    public Task<PublishedCustomerPolicyDto?> GetPublishedOrderingTermsAsync(Guid tenantId,
        Guid storeId, CancellationToken ct = default)
        => GetPublishedCustomerPolicyByStoreAsync(tenantId, storeId, CustomerPolicyKind.OrderingTerms, ct);

    public async Task<PublishedCustomerPolicyDto?> GetPublishedCustomerPolicyByStoreAsync(Guid tenantId,
        Guid storeId, CustomerPolicyKind kind, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(kind)) return null;
        using var scope = _rls?.EnterSystem();
        var row = await CurrentVersionRowAsync(tenantId, storeId, kind, ct);
        return row is null ? null : new PublishedCustomerPolicyDto(
            row.Id, row.Kind, row.Version, row.Content, row.ContentSha256, row.PublishedAtUtc);
    }

    /// <summary>The pointer-target version row for exactly this tenant's
    /// store/kind, or null when unpublished/withdrawn. Tenant AND store
    /// predicates both named on both rows: a store id from another tenant
    /// can never answer here, whatever the caller resolved. Drafts and
    /// non-current history rows are never read.</summary>
    private async Task<Domain.StoreCustomerPolicyVersion?> CurrentVersionRowAsync(
        Guid tenantId, Guid storeId, CustomerPolicyKind kind, CancellationToken ct)
    {
        var pointer = await _db.CustomerPolicies.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.StoreId == storeId && x.Kind == kind)
            .Select(x => new { x.Id, x.CurrentVersionId }).FirstOrDefaultAsync(ct);
        if (pointer?.CurrentVersionId is not { } versionId) return null;
        // PolicyId too: the pointed row must belong to THIS policy, not
        // merely share store/kind (corrupt-pointer fail-closed, F-4).
        return await _db.CustomerPolicyVersions.AsPlatformAdmin().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.StoreId == storeId
                && x.Kind == kind && x.PolicyId == pointer.Id && x.Id == versionId, ct);
    }

    public async Task<IReadOnlyList<StorePublicBranchDto>?> GetPublicBranchesAsync(string? slug, DateTime utcInstant, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        return await BuildPublicBranchesAsync(store, utcInstant, onlyCode: null, ct);
    }

    public async Task<StorePublicBranchDto?> GetPublicBranchAsync(string? slug, string? branchCode, DateTime utcInstant, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        // The code normalizes with the same single source the write path uses
        // (codes are stored normalized); a value that cannot normalize names
        // no branch and answers the generic null at zero query cost.
        var code = StoreService.NormalizeSlug(branchCode);
        if (code is null) return null;
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        var branches = await BuildPublicBranchesAsync(store, utcInstant, code, ct);
        return branches.Count == 0 ? null : branches[0];
    }

    // IStorePublicLookup (Catalog Phase 4): the SAME visibility gate as the
    // public profile (ResolvePublicStoreAsync — STR-FR-027, tenant leg
    // included), answering internal identities instead of allow-listed DTOs.
    // The branch leg mirrors the profile's: Active branches only.

    public async Task<StorePublicIdentity?> GetPublicStoreAsync(string? slug, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        var digitalMenu = _entitlements is not null
            && await _entitlements.HasFeatureAsync(store.TenantId, StoreFeatureKeys.DigitalMenu, ct);
        return new StorePublicIdentity(store.Id, store.TenantId, store.Slug, store.Name, digitalMenu);
    }

    public async Task<StorePublicBranchIdentity?> GetPublicBranchIdentityAsync(string? slug, string? branchCode, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        var code = StoreService.NormalizeSlug(branchCode);
        if (code is null) return null;
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        return await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.Code == code && x.Status == StoreBranchStatus.Active)
            .Select(x => new StorePublicBranchIdentity(x.Id, x.Code, x.Name, x.IsMain, x.Timezone))
            .FirstOrDefaultAsync(ct);
    }

    // B-10 (D-125): the main-branch leg of the lookup — the same visibility
    // gate, answering the store's designated main branch when it is Active.
    // The partial unique index guarantees at most one non-Closed main; the
    // Active filter here is the public surface's own inclusion rule (the
    // profile lists Active branches only), so a Suspended main answers the
    // same null as no main at all.

    public async Task<StorePublicBranchIdentity?> GetPublicMainBranchIdentityAsync(string? slug, CancellationToken ct = default)
    {
        // Anonymous path (N-11): explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        return await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.IsMain && x.Status == StoreBranchStatus.Active)
            .Select(x => new StorePublicBranchIdentity(x.Id, x.Code, x.Name, x.IsMain, x.Timezone))
            .FirstOrDefaultAsync(ct);
    }

    // FA-RW-08: all Active branch identities under the same visibility
    // gate, for the main-branch route's eligible-branch count. Channel
    // legs are CONFIGURED legs (closed branches stay selectable at the
    // gate, so open-now is not a leg here): dine-in/takeaway from the
    // branch row, delivery from the Delivery module's settings — the
    // same source the public channels projection composes from.
    public async Task<IReadOnlyList<StorePublicBranchIdentity>?> GetPublicBranchIdentitiesAsync(string? slug, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var store = await ResolvePublicStoreAsync(slug, ct);
        if (store is null) return null;
        var branches = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.Status == StoreBranchStatus.Active)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var deliverySettings = _delivery is null || branches.Count == 0
            ? new Dictionary<Guid, BranchDeliverySettingsDto>()
            : await _delivery.GetSettingsForBranchesSystemAsync(
                store.TenantId, branches.Select(x => x.Id).ToArray(), ct);
        return branches.Select(x => new StorePublicBranchIdentity(
            x.Id, x.Code, x.Name, x.IsMain, x.Timezone,
            x.DineInEnabled, x.TakeawayEnabled,
            deliverySettings.TryGetValue(x.Id, out var delivery) && delivery.Enabled))
            .ToArray();
    }

    // B9: receipt-only identity — slug/alias resolution WITHOUT the
    // STR-FR-027 visibility gate, so a placed order's receipt survives the
    // store going unpublic. Disclosure is gated by Orders' order-number +
    // phone proof; this identity itself never reaches an anonymous body.
    public async Task<StoreReceiptIdentity?> GetStoreForReceiptAsync(string? slug, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var normalized = StoreService.NormalizeSlug(slug);
        if (normalized is null) return null;
        var store = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Slug == normalized, ct);
        if (store is null)
        {
            store = await (
                from alias in _db.SlugAliases.AsNoTracking()
                join owner in _db.Stores.AsPlatformAdmin().AsNoTracking()
                    on alias.StoreId equals owner.Id
                where alias.OldSlug == normalized
                select owner).FirstOrDefaultAsync(ct);
            if (store is null) return null;
        }
        var branches = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.TenantId == store.TenantId)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new StoreReceiptBranchIdentity(x.Id, x.Code, x.Name,
                x.WhatsAppNumber, x.WhatsAppOrderingEnabled))
            .ToListAsync(ct);
        return new StoreReceiptIdentity(store.Id, store.TenantId, store.Slug, store.Name,
            store.WhatsAppNumber, branches);
    }

    // Custom-domain resolution (A5b): the anonymous host → slug lookup.
    // Exact match only, after the one normalization funnel — no wildcard
    // or suffix matching, so a lookalike host can never resolve to a
    // store it merely resembles. Only an ACTIVE domain resolves (a
    // Verified-but-not-primary domain is proven but not canonical, and
    // answers the same null as an unknown host). C-A11: store Active +
    // IsPublic + tenant Active + store.custom_domain entitlement are all
    // legs here, so a hidden/unentitled store's slug is never confirmed.
    // Nothing is cached (STR-NFR-004): a
    // demoted or deleted domain must stop resolving immediately.

    public async Task<string?> ResolveSlugByHostAsync(string? host, CancellationToken ct = default)
    {
        // Anonymous path: explicit RLS system scope, as ResolveTableContextAsync.
        using var _ = _rls?.EnterSystem();
        if (!StoreDomainHostRules.TryNormalize(host, out var normalized)) return null;
        var row = await (
            from domain in _db.StoreDomains.AsPlatformAdmin().AsNoTracking()
            join store in _db.Stores.AsPlatformAdmin().AsNoTracking()
                on new { domain.StoreId, domain.TenantId } equals new { StoreId = store.Id, store.TenantId }
            where domain.Host == normalized && domain.Status == StoreDomainStatus.Active
                && domain.IsPrimary && store.Status == StoreStatus.Active && store.IsPublic
            select new { store.Slug, store.TenantId, domain.OwnershipCheckFailedSinceUtc }).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        // Q-08 (L4-07): ownership proof absent past the grace window
        // stops serving here too, even if no owner touch has demoted
        // the row yet — same null as unknown/unverified. Inside the
        // grace window serving continues while the owner is warned.
        if (StoreDomainRevalidation.IsLapsed(row.OwnershipCheckFailedSinceUtc, _time.GetUtcNow().UtcDateTime))
            return null;
        // C-A11/D-150: tenant-active + custom-domain entitlement legs; every
        // failure answers the same null as unknown/unverified.
        if (_tenantStatus is null || _entitlements is null) return null;
        try
        {
            if (!await _tenantStatus.IsActiveAsync(row.TenantId, ct)) return null;
            if (!await _entitlements.HasFeatureAsync(row.TenantId, StoreFeatureKeys.CustomDomain, ct)) return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        return row.Slug;
    }

    // Old-address redirect (2027-01-02): a FORMER main address (proved,
    // was primary, demoted by a primary switch — FormerPrimaryAtUtc
    // stamped) sends customers to the current main address, or to the
    // free /{slug} address when no main address stands. A
    // proved-but-never-main address answers null here exactly as in
    // ResolveSlugByHostAsync: it does not open and does not redirect.
    // Same legs as serving — exact host, store Active+public, tenant
    // Active, store.custom_domain entitlement, proof not lapsed past
    // grace (a transferred domain must not keep redirecting) — and
    // the current primary must itself be serving-shaped (Active +
    // primary + proof not lapsed) to be named as the destination;
    // otherwise the destination is the free address. Nothing cached.
    public async Task<StoreHostRedirect?> ResolveHostRedirectAsync(
        string? host, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        if (!StoreDomainHostRules.TryNormalize(host, out var normalized)) return null;
        var row = await (
            from domain in _db.StoreDomains.AsPlatformAdmin().AsNoTracking()
            join store in _db.Stores.AsPlatformAdmin().AsNoTracking()
                on new { domain.StoreId, domain.TenantId } equals new { StoreId = store.Id, store.TenantId }
            where domain.Host == normalized && !domain.IsPrimary
                && domain.FormerPrimaryAtUtc != null
                && domain.Status == StoreDomainStatus.Verified
                && store.Status == StoreStatus.Active && store.IsPublic
            select new
            {
                store.Id, store.Slug, store.TenantId,
                domain.OwnershipCheckFailedSinceUtc
            }).FirstOrDefaultAsync(ct);
        if (row is null || StoreSlugRules.IsReserved(row.Slug)) return null;
        if (StoreDomainRevalidation.IsLapsed(
                row.OwnershipCheckFailedSinceUtc, _time.GetUtcNow().UtcDateTime))
            return null;
        if (_tenantStatus is null || _entitlements is null) return null;
        try
        {
            if (!await _tenantStatus.IsActiveAsync(row.TenantId, ct)) return null;
            if (!await _entitlements.HasFeatureAsync(
                    row.TenantId, StoreFeatureKeys.CustomDomain, ct)) return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        var primary = await _db.StoreDomains.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == row.Id && x.TenantId == row.TenantId
                && x.IsPrimary && x.Status == StoreDomainStatus.Active)
            .Select(x => new { x.Host, x.OwnershipCheckFailedSinceUtc })
            .FirstOrDefaultAsync(ct);
        var primaryHost = primary is not null
            && !StoreDomainRevalidation.IsLapsed(
                primary.OwnershipCheckFailedSinceUtc, _time.GetUtcNow().UtcDateTime)
            ? primary.Host
            : null;
        return new StoreHostRedirect(row.Slug, primaryHost);
    }

    // Platform oversight (A5b): every registered domain, newest first,
    // with its owning store's slug — trusted platform-plane composition
    // only (the endpoint gates on the platform permission).

    public Task<StorePage<PlatformStoreDomainDto>> ListAllDomainsAsync(
        int page = 1, int pageSize = 50, CancellationToken ct = default)
        => ListAllDomainsAsync(null, page, pageSize, ct);

    public async Task<StorePage<PlatformStoreDomainDto>> ListAllDomainsAsync(
        Guid? tenantId, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        // Bounded page (B8), house NormalizePage clamps (page >= 1,
        // size 1..100) — never the whole cross-tenant table in one read.
        var normalizedPage = Math.Max(1, page);
        var normalizedSize = Math.Clamp(pageSize, 1, 100);
        var query =
            from domain in _db.StoreDomains.AsPlatformAdmin().AsNoTracking()
            join store in _db.Stores.AsPlatformAdmin().AsNoTracking()
                on domain.StoreId equals store.Id
            select new { domain, store.Slug };
        if (tenantId is { } tid)
            query = query.Where(x => x.domain.TenantId == tid);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.domain.CreatedAtUtc).ThenBy(x => x.domain.Id)
            .Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize)
            .Select(x => new PlatformStoreDomainDto(x.domain.Id, x.domain.TenantId, x.domain.StoreId, x.Slug,
                x.domain.Host, x.domain.Status, x.domain.IsPrimary, x.domain.CreatedAtUtc, x.domain.VerifiedAtUtc))
            .ToListAsync(ct);
        return new StorePage<PlatformStoreDomainDto>(rows, normalizedPage, normalizedSize, total);
    }

    /// <summary>The visibility gate shared by all three public reads: resolve
    /// the slug (current, then alias) and apply the STR-FR-027 truth table.
    /// Returns the store row only when it may be served publicly.</summary>
    private async Task<Domain.Store?> ResolvePublicStoreAsync(string? slug, CancellationToken ct)
    {
        var normalized = StoreService.NormalizeSlug(slug);
        if (normalized is null) return null;
        // Clean-address rule (2027-01-02): a reserved name is a
        // Dastarkhwan page/route, never a shop — even a legacy row
        // carrying it (created before the name was reserved) does not
        // resolve publicly, so /{reserved} can never clash.
        if (StoreSlugRules.IsReserved(normalized)) return null;

        var store = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Slug == normalized, ct);
        if (store is null)
        {
            // The alias path is ONE joined query (STR-NFR-001 budgets the
            // alias miss at exactly +1): alias → its store in a single probe,
            // never an alias read followed by a store read.
            store = await (
                from alias in _db.SlugAliases.AsNoTracking()
                join owner in _db.Stores.AsPlatformAdmin().AsNoTracking()
                    on alias.StoreId equals owner.Id
                where alias.OldSlug == normalized
                select owner).FirstOrDefaultAsync(ct);
            if (store is null) return null;
        }

        if (StoreSlugRules.IsReserved(store.Slug)) return null;
        if (store.Status != StoreStatus.Active || !store.IsPublic) return null;

        // T-3 at slug resolution (STR-SEC-009): the public surface has no
        // tenant context of its own, so the tenant leg is checked here, on
        // the resolver posture — unwired checker, throwing checker and
        // non-Active tenant all answer the generic null.
        if (_tenantStatus is null) return null;
        bool tenantActive;
        try { tenantActive = await _tenantStatus.IsActiveAsync(store.TenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        return tenantActive ? store : null;
    }

    /// <summary>Projects the store's Active branches (or the single branch
    /// named by <paramref name="onlyCode"/>) into the public shape, with hours
    /// loaded in two batched queries for the whole set — never per branch.</summary>
    private async Task<IReadOnlyList<StorePublicBranchDto>> BuildPublicBranchesAsync(
        Domain.Store store, DateTime utcInstant, string? onlyCode, CancellationToken ct)
    {
        var query = _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.TenantId == store.TenantId
                && x.Status == StoreBranchStatus.Active);
        if (onlyCode is not null) query = query.Where(x => x.Code == onlyCode);
        var branches = await query
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        if (branches.Count == 0) return Array.Empty<StorePublicBranchDto>();

        var branchIds = branches.Select(x => x.Id).ToArray();
        var weekly = await _db.BranchHours.AsNoTracking()
            .Where(x => branchIds.Contains(x.BranchId)).ToListAsync(ct);
        // The specials window is per branch timezone (the ST-06 −1d…+6d span
        // around branch-local today); loading the UNION window in one query
        // is safe because the evaluator selects by exact branch-local date —
        // a row outside a branch's own window is simply never consulted.
        var windowStart = branches.Min(x => LocalDate(x.Timezone, utcInstant).AddDays(-1));
        var windowEnd = branches.Max(x => LocalDate(x.Timezone, utcInstant).AddDays(6));
        var specials = await _db.BranchSpecialHours.AsNoTracking()
            .Where(x => branchIds.Contains(x.BranchId) && x.Date >= windowStart && x.Date <= windowEnd)
            .ToListAsync(ct);

        // Entitlement legs: one gate ask per key for the whole profile (the
        // gate memoises per (tenant, key) within the scope). An unwired gate
        // denies every leg, fail closed — configuration and hours still
        // project, eligibility simply reads false.
        var entitled = new Dictionary<BranchChannel, bool>();
        foreach (var (channel, key) in ChannelKeys)
            entitled[channel] = _entitlements is not null
                && await _entitlements.HasFeatureAsync(store.TenantId, key, ct);

        var deliverySettings = _delivery is null
            ? new Dictionary<Guid, BranchDeliverySettingsDto>()
            : await _delivery.GetSettingsForBranchesSystemAsync(store.TenantId, branchIds, ct);
        var result = new List<StorePublicBranchDto>(branches.Count);
        foreach (var branch in branches)
        {
            var hours = BranchHoursComposition.Compose(branch.Timezone,
                weekly.Where(x => x.BranchId == branch.Id),
                specials.Where(x => x.BranchId == branch.Id));
            var verdict = BranchHoursEvaluator.Evaluate(branch.Id, hours, utcInstant);
            // OB-14: the same pause overlay as the availability
            // verdict — public channels read false and the projection
            // says paused + resume time, never a bare closed.
            if (BranchPause.IsPausedAt(branch.PausedAtUtc, branch.PausedUntilUtc, utcInstant))
                verdict = verdict with
                {
                    IsOpen = false,
                    NextOpeningUtc = branch.PausedUntilUtc ?? verdict.NextOpeningUtc,
                    NextClosingUtc = null,
                    IsPaused = true,
                    PausedUntilUtc = branch.PausedUntilUtc
                };
            var delivery = deliverySettings.TryGetValue(branch.Id, out var found) ? found : null;
            var channels = new StorePublicChannelsDto(
                entitled[BranchChannel.DineIn] && branch.DineInEnabled && verdict.IsOpen,
                entitled[BranchChannel.Takeaway] && branch.TakeawayEnabled && verdict.IsOpen,
                entitled[BranchChannel.WhatsAppOrdering] && branch.WhatsAppOrderingEnabled && verdict.IsOpen,
                // Delivery composes two further legs the quote/placement
                // verdict always enforces (E-03/E-04): cash on delivery
                // on (the only delivery payment, D-149) and an ACTIVE
                // delivery area — otherwise the public flag advertises
                // a channel every order is refused on. No new oracle:
                // both facts already travel on this same projection
                // (paymentMethods.cashOnDelivery; the active zones /
                // legacy area geometry below), so the composed boolean
                // reveals nothing the payload does not already state.
                entitled[BranchChannel.Delivery] && (delivery?.Enabled ?? false) && verdict.IsOpen
                    && !branch.DeliveryPaused
                    && branch.CashOnDeliveryEnabled && HasActiveDeliveryArea(delivery));
            result.Add(new StorePublicBranchDto(branch.Name, branch.Code, branch.IsMain,
                new StoreBranchAddressDto(branch.Country, branch.Province, branch.District, branch.City,
                    branch.Locality, branch.Street, branch.Building, branch.Landmark, branch.PostalCode),
                branch.Latitude, branch.Longitude,
                // Branch's OWN contacts only (C-A07): per-level copies, no fallback.
                branch.Phone, branch.WhatsAppNumber,
                new StorePublicAvailabilityDto(verdict.IsOpen, verdict.TodayIntervals,
                    verdict.NextOpeningUtc, verdict.NextClosingUtc,
                    // E-10: special-date effect + overnight spill truth.
                    verdict.TodayHasSpecialHours, verdict.OpenFromPreviousDay,
                    verdict.CurrentInterval,
                    verdict.UpcomingSpecial is { } upcoming
                        ? new StorePublicSpecialDateDto(upcoming.Date, upcoming.IsClosed,
                            upcoming.Intervals)
                        : null,
                    verdict.IsPaused, verdict.PausedUntilUtc),
                channels,
                // B-08 (D-125): the branch's delivery fee + radius, from the
                // SAME columns the ordering-settings reader charges from —
                // the fee shown is the fee charged, by construction.
                delivery?.DeliveryFeeAmount ?? 0m, delivery?.DeliveryRadiusKm,
                // D-146B: accepted payment methods from the SAME toggle
                // columns Orders checks a stated intent against.
                new StorePublicPaymentMethodsDto(
                    branch.CashAtCounterEnabled, branch.CashOnDeliveryEnabled),
                // B9: service-area shape for checkout validate-first; the
                // ring only in polygon mode (a stale ring in radius mode
                // would contradict the radius verdict placement applies).
                delivery?.DeliveryAreaType ?? DeliveryAreaTypes.Radius,
                delivery?.DeliveryAreaType == DeliveryAreaTypes.Polygon
                    ? delivery.DeliveryPolygon
                    : null,
                // Active delivery areas for checkout coverage (name +
                // shape + geometry, no ids). Empty when the branch has
                // no zones — legacy fields above then decide.
                delivery?.Zones is { Count: > 0 } zones
                    ? zones.Where(z => z.IsActive)
                        .Select(z => new StorePublicDeliveryZoneDto(
                            z.Name, z.ShapeType, z.Polygon, z.RadiusKm))
                        .ToArray()
                    : null,
                // GloriaFood mission 2026-12-13: the regular weekly hours
                // table, composed from the SAME weekly rows the verdict
                // above evaluated (already loaded for the whole branch set
                // — no extra query). Special-date rows stay unprojected;
                // the Availability verdict (today's effective intervals +
                // special effect, E-10) remains the authority for today.
                ProjectWeeklyHours(hours),
                // Q-02 (D-171): handoff = entitled + configured, no
                // open leg (see the DTO comment).
                WhatsAppHandoffEnabled: entitled[BranchChannel.WhatsAppOrdering]
                    && branch.WhatsAppOrderingEnabled,
                // Phase 0: the branch's OWN public email copy.
                Email: branch.Email,
                DeliveryPaused: branch.DeliveryPaused));
        }
        return result;
    }

    /// <summary>An ACTIVE delivery area exists for a customer pin to
    /// match — the completeness gate's definition (StoreService
    /// .Completeness), mirrored so the public channel flag and the
    /// activation gate can never disagree: zones saved ⇒ at least one
    /// turned on (all-off fails closed, the frozen legacy geometry is
    /// never resurrected); no zones ⇒ the legacy single area, judged
    /// by its OWN mode — polygon mode needs a ring of at least 3
    /// points (a malformed ring never falls through to a stale saved
    /// radius), radius mode needs a radius.</summary>
    private static bool HasActiveDeliveryArea(BranchDeliverySettingsDto? delivery)
    {
        if (delivery is null) return false;
        if (delivery.Zones is { Count: > 0 } zones)
            return zones.Any(z => z.IsActive);
        return delivery.DeliveryAreaType == DeliveryAreaTypes.Polygon
            ? delivery.DeliveryPolygon is { Count: >= 3 }
            : delivery.DeliveryRadiusKm is not null;
    }

    private static readonly (BranchChannel Channel, string Key)[] ChannelKeys =
    {
        (BranchChannel.DineIn, StoreFeatureKeys.DineIn),
        (BranchChannel.Takeaway, StoreFeatureKeys.Takeaway),
        (BranchChannel.WhatsAppOrdering, StoreFeatureKeys.WhatsAppOrdering),
        (BranchChannel.Delivery, StoreFeatureKeys.Delivery)
    };

    /// <summary>Increments the failed-attempt counter on one QR row
    /// (D-126, B-15). Best-effort by design: a counter write must never
    /// change the resolver's answer or surface an error on the anonymous
    /// plane, so any failure is swallowed and the identical null stands.</summary>
    private async Task RecordFailedQrAttemptAsync(Guid qrId, CancellationToken ct)
    {
        try
        {
            var row = await _db.BranchTableQrs.FirstOrDefaultAsync(x => x.Id == qrId, ct);
            if (row is null) return;
            row.FailedAttemptCount++;
            row.LastFailedAttemptAtUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>The public weekly-hours table for one branch: exactly seven
    /// entries, Monday first, closed days explicit (IsClosed, no intervals)
    /// rather than absent — the stored weekly rows carry only open days
    /// (BranchHoursComposition groups what exists), so the closed days are
    /// materialized here. Intervals keep the composition's opening-time
    /// order; wall times and the timezone travel exactly as stored.</summary>
    private static StorePublicWeeklyHoursDto ProjectWeeklyHours(BranchHoursDto hours)
    {
        var byDay = hours.Weekly.ToDictionary(x => x.Day, x => x.Intervals);
        var days = new[]
            {
                DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday,
                DayOfWeek.Sunday
            }
            .Select(day =>
            {
                var intervals = byDay.GetValueOrDefault(day)
                    ?? Array.Empty<BranchHoursIntervalDto>();
                return new StorePublicDayHoursDto(day, intervals.Count == 0, intervals);
            })
            .ToArray();
        return new StorePublicWeeklyHoursDto(hours.Timezone, days);
    }

    private static DateOnly LocalDate(string timezone, DateTime utcInstant)
    {
        var utc = DateTime.SpecifyKind(utcInstant, DateTimeKind.Utc);
        return TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out var zone)
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone))
            : DateOnly.FromDateTime(utc);
    }
}
