using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Harness accessor carrying the test actor's context as a plain instance
/// property — deliberately NOT the real <see cref="HttpContextAccessor"/>.
/// Copied from the Catalog suite (the D-092/D-093/D-094 lesson): the real
/// accessor is backed by a static AsyncLocal, so a context installed inside
/// one async method does NOT flow back to the caller awaiting it, and every
/// accessor instance shares the one static holder. This fake models the
/// production contract instead: the context it was given, read through the
/// instance, stable in every flow. The parameterless construction models an
/// actorless caller (null context).
/// </summary>
public sealed class TestHttpContextAccessor : IHttpContextAccessor
{
    public TestHttpContextAccessor() { }

    public TestHttpContextAccessor(Guid actorId)
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("sub", actorId.ToString()) }, "test"))
        };
    }

    public HttpContext? HttpContext { get; set; }
}

/// <summary>
/// Test double for the Orders permission port. Either allows everything
/// (the privileged-operator harness) or allows only the named permissions. The
/// standard, fresh and platform variants answer INDEPENDENTLY and every check
/// is recorded, so a test can prove a write path used the fresh
/// (cache-bypassing) check rather than the standard one. Mirrors
/// FakeCatalogPermissionChecker / FakeStorePermissionChecker.
/// </summary>
public sealed class FakeOrdersPermissionChecker : IOrdersPermissionChecker
{
    private readonly bool _allowAll;
    private readonly HashSet<string> _allowed;

    public FakeOrdersPermissionChecker(bool allowAll = false, params string[] allowed)
    {
        _allowAll = allowAll;
        _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
        FreshAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
        PlatformAllowed = new HashSet<string>(_allowed, StringComparer.Ordinal);
    }

    /// <summary>Permissions the FRESH check grants. Starts as a copy of the standard set.</summary>
    public HashSet<string> FreshAllowed { get; }

    /// <summary>Permissions the PLATFORM check grants. Starts as a copy of the standard set.</summary>
    public HashSet<string> PlatformAllowed { get; }

    /// <summary>Every permission asked through the standard check, in call order.</summary>
    public List<string> StandardChecks { get; } = new();

    /// <summary>Every permission asked through the fresh check, in call order.</summary>
    public List<string> FreshChecks { get; } = new();

    /// <summary>Every permission asked through the platform check, in call order.</summary>
    public List<string> PlatformChecks { get; } = new();

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
    {
        StandardChecks.Add(permission);
        return Task.FromResult(_allowAll || _allowed.Contains(permission));
    }

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
    {
        FreshChecks.Add(permission);
        return Task.FromResult(_allowAll || FreshAllowed.Contains(permission));
    }

    public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
    {
        PlatformChecks.Add(permission);
        return Task.FromResult(_allowAll || PlatformAllowed.Contains(permission));
    }
}

/// <summary>
/// Test double for the Orders tenant-status port. Every tenant answers Active unless
/// it is placed in <see cref="NonActive"/>, or the checker is made to throw —
/// mirroring how the Integration bridge fails closed when Tenant cannot answer.
/// Mirrors FakeCatalogTenantStatusChecker.
/// </summary>
public sealed class FakeOrdersTenantStatusChecker : IOrdersTenantStatusChecker
{
    public HashSet<Guid> NonActive { get; } = new();
    public bool ThrowOnCheck { get; set; }

    public Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default)
        => ThrowOnCheck
            ? throw new InvalidOperationException("tenant status unavailable")
            : Task.FromResult(!NonActive.Contains(tenantId));
}

/// <summary>
/// Test double for Store's resolver contracts: a tenant's store and its branches,
/// registered explicitly by the test. Unregistered tenants/branches answer null,
/// exactly like the real resolvers. Copied from the Catalog suite's FakeStoreGateway.
/// </summary>
public sealed class FakeStoreGateway : IStoreResolver, IBranchResolver
{
    private readonly Dictionary<Guid, StoreSummary> _stores = new();
    private readonly Dictionary<(Guid TenantId, Guid BranchId), StoreBranchSummary> _branches = new();

    public StoreSummary AddStore(Guid tenantId, StoreStatus status = StoreStatus.Active, bool isPublic = true, string slug = "al-noor")
    {
        // One store per tenant (D-048): registering the same tenant twice returns
        // the SAME store — a second registration must never mint a second StoreId
        // and strand earlier data under a phantom store.
        if (_stores.TryGetValue(tenantId, out var existing)) return existing;
        var summary = new StoreSummary(Guid.NewGuid(), tenantId, slug, status, isPublic);
        _stores[tenantId] = summary;
        return summary;
    }

    public StoreBranchSummary AddBranch(Guid tenantId, Guid storeId, string code = "main", string name = "Main Branch",
        StoreBranchStatus status = StoreBranchStatus.Active, bool isMain = true)
    {
        var summary = new StoreBranchSummary(Guid.NewGuid(), storeId, tenantId, code, name, status, isMain);
        _branches[(tenantId, summary.BranchId)] = summary;
        return summary;
    }

    /// <summary>Registers a branch under a caller-chosen id, for scenarios that
    /// must share one branch identity across several fakes and a snapshot.</summary>
    public StoreBranchSummary AddBranchWithId(Guid tenantId, Guid storeId, Guid branchId, string code = "main",
        string name = "Main Branch", StoreBranchStatus status = StoreBranchStatus.Active, bool isMain = true)
    {
        var summary = new StoreBranchSummary(branchId, storeId, tenantId, code, name, status, isMain);
        _branches[(tenantId, branchId)] = summary;
        return summary;
    }

    public Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(_stores.TryGetValue(tenantId, out var s) ? s : null);

    public Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(_stores.TryGetValue(tenantId, out var s) ? s.Status : (StoreStatus?)null);

    public Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => Task.FromResult(_branches.TryGetValue((tenantId, branchId), out var b) ? b : null);

    public Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<StoreBranchSummary?>(_branches.Values.FirstOrDefault(b => b.TenantId == tenantId && b.IsMain));

    public Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StoreBranchSummary>>(
            _branches.Values.Where(b => b.TenantId == tenantId).ToArray());
}

/// <summary>
/// Test double for Subscription's entitlement reader: answers the configured DTO
/// per (tenant, key), or an unconfigured DTO by default — the fail-closed input.
/// Copied from the Catalog suite.
/// </summary>
public sealed class FakeSubscriptionEntitlementReader : ISubscriptionEntitlementReader
{
    private readonly Dictionary<(Guid TenantId, string Key), EffectiveEntitlementDto> _answers = new();

    public void GrantBoolean(Guid tenantId, string key)
        => _answers[(tenantId, key)] = new EffectiveEntitlementDto(key, EntitlementType.Boolean,
            Configured: true, Unlimited: false, BooleanValue: true, NumericValue: null);

    public Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(_answers.TryGetValue((tenantId, featureKey), out var dto)
            ? dto
            : new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean,
                Configured: false, Unlimited: false, BooleanValue: null, NumericValue: null));

    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var dto = await GetEntitlementAsync(tenantId, featureKey, ct);
        return dto.Configured && dto.Type == EntitlementType.Boolean && dto.BooleanValue == true;
    }

    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult<decimal?>(null);

    public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
        => Task.FromResult(false);

    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<SubscriptionStatus?>(null);
}

/// <summary>
/// Test double for Store's ordering-settings read port (D-118, F1): one
/// configurable settings shape answered for every branch — the fee, tax
/// rate, radius and marker are plain settable properties, so a test can
/// also MUTATE them after an order is placed to prove the placed order's
/// snapshots never move. <see cref="ReturnNull"/> models the composition
/// failure the service must fail closed on.
/// </summary>
public sealed class FakeBranchOrderingSettingsReader : IBranchOrderingSettingsReader
{
    public decimal DeliveryFeeAmount { get; set; }
    public decimal TaxRatePercent { get; set; }
    /// <summary>The store's service-charge rate (D-133, A-05): 0 (the
    /// default) = no service charge, so pre-A-05 tests are unaffected.</summary>
    public decimal ServiceChargeRatePercent { get; set; }
    /// <summary>The store's discount-approval threshold (D-124, B-03):
    /// null (the default) = no approval tier.</summary>
    public decimal? DiscountApprovalThresholdPercent { get; set; }
    public decimal? DeliveryRadiusKm { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    /// <summary>The branch's delivery service-area shape (completion
    /// program, A6): "radius" by default (the D-120 behaviour); a test
    /// sets "polygon" plus a ring to exercise the polygon seam.</summary>
    public string DeliveryAreaType { get; set; } = "radius";
    public IReadOnlyList<GeoPointDto>? DeliveryPolygon { get; set; }
    /// <summary>The branch's table-session lifetime in hours (D-126, B-14).</summary>
    public int TableSessionLifetimeHours { get; set; } = 12;
    public bool ReturnNull { get; set; }

    /// <summary>The branch's payment-method toggles (D-125, B-07): all ON by
    /// default, like a real pre-B-07 branch; a test turns one off to prove
    /// the matching intent is refused.</summary>
    public bool CashAtCounterEnabled { get; set; } = true;
    public bool CashOnDeliveryEnabled { get; set; } = true;
    public bool ManualTransferEnabled { get; set; } = true;

    /// <summary>Every (tenant, branch) the reader was asked for, in call order.</summary>
    public List<(Guid TenantId, Guid BranchId)> Calls { get; } = new();

    public Task<BranchOrderingSettingsDto?> GetBranchOrderingSettingsAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        Calls.Add((tenantId, branchId));
        return Task.FromResult(ReturnNull
            ? null
            : new BranchOrderingSettingsDto(branchId, DeliveryFeeAmount, TaxRatePercent,
                DeliveryRadiusKm, Latitude, Longitude,
                CashAtCounterEnabled, CashOnDeliveryEnabled, ManualTransferEnabled, TableSessionLifetimeHours,
                DiscountApprovalThresholdPercent, ServiceChargeRatePercent,
                DeliveryAreaType, DeliveryPolygon));
    }
}

/// <summary>
/// Test double for the Orders staff-membership port (D-120, F4): membership
/// is an explicit (tenant, user) set, so a test can register a rider under
/// the scenario tenant, under a DIFFERENT tenant only (the cross-tenant
/// case), or not at all. <see cref="ThrowOnCheck"/> models the bridge being
/// unable to answer — the service must fail closed. Every check is recorded.
/// </summary>
public sealed class FakeOrdersStaffMembershipChecker : IOrdersStaffMembershipChecker
{
    public HashSet<(Guid TenantId, Guid UserId)> Members { get; } = new();
    public bool ThrowOnCheck { get; set; }

    /// <summary>Every (tenant, user) asked about, in call order.</summary>
    public List<(Guid TenantId, Guid UserId)> Calls { get; } = new();

    public void AddMember(Guid tenantId, Guid userId) => Members.Add((tenantId, userId));

    public Task<bool> IsTenantMemberAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        Calls.Add((tenantId, userId));
        return ThrowOnCheck
            ? throw new InvalidOperationException("membership unavailable")
            : Task.FromResult(Members.Contains((tenantId, userId)));
    }
}

/// <summary>
/// Test double for Store's table-context resolver (ST-08): a token maps to
/// its registered context or answers null — EVERY unregistered token is
/// null, exactly like the real resolver, whose every failure (malformed,
/// unknown, revoked, inactive, not configured, not entitled) is the same
/// null (no validity oracle). Every token asked about is recorded.
/// </summary>
public sealed class FakeTableContextResolver : ITableContextResolver
{
    private readonly Dictionary<string, TableContextDto> _contexts = new(StringComparer.Ordinal);

    /// <summary>Every token the resolver was asked about, in call order.</summary>
    public List<string?> Calls { get; } = new();

    public TableContextDto AddTable(string token, Guid tenantId, Guid storeId, Guid branchId, Guid tableId,
        string slug = "al-noor", string branchCode = "main")
    {
        var context = new TableContextDto(tenantId, storeId, slug, "Al Noor",
            branchId, branchCode, "Main Branch", tableId, "Table 1", null, null);
        _contexts[token] = context;
        return context;
    }

    public Task<TableContextDto?> ResolveTableContextAsync(string? token, CancellationToken ct = default)
    {
        Calls.Add(token);
        return Task.FromResult(token is not null && _contexts.TryGetValue(token, out var c) ? c : null);
    }
}

/// <summary>
/// Test double for Store's branch-table name resolver (public-ordering
/// program): a name answers only for the exact (tenant, branch, table)
/// triple registered — every other triple is null, exactly like the
/// real resolver's tenant+branch predicate. Every call is recorded so
/// a test can prove Orders resolved under the order's own tenant and
/// branch, never from client input.
/// </summary>
public sealed class FakeBranchTableResolver : IBranchTableResolver
{
    private readonly Dictionary<(Guid TenantId, Guid BranchId, Guid TableId), string> _names = new();

    public List<(Guid TenantId, Guid BranchId, Guid TableId)> Calls { get; } = new();

    public void AddTable(Guid tenantId, Guid branchId, Guid tableId, string name)
        => _names[(tenantId, branchId, tableId)] = name;

    public Task<string?> GetTableNameAsync(Guid tenantId, Guid branchId, Guid tableId, CancellationToken ct = default)
    {
        Calls.Add((tenantId, branchId, tableId));
        return Task.FromResult(_names.TryGetValue((tenantId, branchId, tableId), out var name) ? name : null);
    }
}

/// <summary>
/// Test double for Catalog's public-order resolver (D-123, B-01): an explicit
/// code book — a code resolves only when the test registered it, exactly like
/// the real resolver answering from the published snapshot; an unregistered
/// code fails with <see cref="UnregisteredCodeFailure"/>, and
/// <see cref="FailureCode"/> fails every resolution outright (the stale-menu
/// case). Every request is recorded so a test can prove Orders resolved the
/// codes against the placement's own tenant/store/branch.
/// </summary>
public sealed class FakeCatalogPublicOrderResolver : ICatalogPublicOrderResolver
{
    public string? FailureCode { get; set; }
    public string UnregisteredCodeFailure { get; set; } = "catalog.order_code_invalid";

    /// <summary>Item code → the Guid line it resolves to (variant/modifiers optional).</summary>
    public Dictionary<string, (Guid ItemId, Guid? VariantId, IReadOnlyList<Guid> ModifierIds)> Codes { get; } = new();

    /// <summary>Every resolution request, in call order.</summary>
    public List<CatalogPublicOrderResolutionRequest> Requests { get; } = new();

    public void AddCode(string itemCode, Guid itemId, Guid? variantId = null, params Guid[] modifierIds)
        => Codes[itemCode] = (itemId, variantId, modifierIds);

    public Task<CatalogPublicOrderResolution> ResolveAsync(
        CatalogPublicOrderResolutionRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        if (FailureCode is not null)
            return Task.FromResult(CatalogPublicOrderResolution.Failed(FailureCode));
        var lines = new List<CatalogOrderLineRequest>();
        foreach (var line in request.Lines)
        {
            if (!Codes.TryGetValue(line.ItemOrderCode, out var mapped))
                return Task.FromResult(CatalogPublicOrderResolution.Failed(UnregisteredCodeFailure));
            lines.Add(new CatalogOrderLineRequest(mapped.ItemId, mapped.VariantId, mapped.ModifierIds, line.Quantity));
        }
        return Task.FromResult(CatalogPublicOrderResolution.Resolved(lines));
    }
}

public sealed class TestTenant : ICurrentTenant
{
    public Guid? Id { get; set; }
    public bool IsResolved => Id.HasValue;
    public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
    public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
    private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable { public void Dispose() => tenant.Id = previous; }
}

public sealed class TestTime : TimeProvider
{
    public DateTimeOffset Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// Test double for Store's public lookup (IStorePublicLookup): only explicitly
/// registered slugs/codes resolve — everything else answers the generic null,
/// exactly like the real visibility-gated lookup. Copied from the Catalog suite.
/// </summary>
public sealed class FakeStorePublicLookup : IStorePublicLookup
{
    private readonly Dictionary<string, StorePublicIdentity> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StoreReceiptIdentity> _receiptStores = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Slug, string Code), StorePublicBranchIdentity> _branches = new();

    public StorePublicIdentity AddStore(Guid tenantId, Guid storeId, string slug = "al-noor", string name = "Al Noor")
    {
        var identity = new StorePublicIdentity(storeId, tenantId, slug, name);
        _stores[slug] = identity;
        _receiptStores[slug] = new StoreReceiptIdentity(storeId, tenantId, slug, name,
            "03009998888", Array.Empty<StoreReceiptBranchIdentity>());
        return identity;
    }

    /// <summary>B9: store goes unpublic — public lookup collapses, receipt
    /// identity remains (the real resolver's split).</summary>
    public void MakeUnpublic(string slug = "al-noor") => _stores.Remove(slug);

    public StorePublicBranchIdentity AddBranch(string slug, Guid branchId, string code = "main",
        string name = "Main Branch", bool isMain = true)
    {
        var identity = new StorePublicBranchIdentity(branchId, code, name, isMain, "Asia/Karachi");
        _branches[(slug, code)] = identity;
        return identity;
    }

    public Task<StorePublicIdentity?> GetPublicStoreAsync(string? slug, CancellationToken ct = default)
        => Task.FromResult(slug is not null && _stores.TryGetValue(slug, out var s) ? s : null);

    public Task<StorePublicBranchIdentity?> GetPublicBranchIdentityAsync(
        string? slug, string? branchCode, CancellationToken ct = default)
        => Task.FromResult(slug is not null && branchCode is not null
            && _branches.TryGetValue((slug, branchCode), out var b) ? b : null);

    /// <summary>The registered main branch for a registered slug (D-125,
    /// B-10): a branch registered with isMain: false never answers here,
    /// exactly like the real lookup's IsMain ∧ Active rule.</summary>
    public Task<StorePublicBranchIdentity?> GetPublicMainBranchIdentityAsync(
        string? slug, CancellationToken ct = default)
        => Task.FromResult(slug is not null && _stores.ContainsKey(slug)
            ? _branches.Where(kv => kv.Key.Slug == slug).Select(kv => kv.Value)
                .FirstOrDefault(b => b.IsMain)
            : null);

    public Task<StoreReceiptIdentity?> GetStoreForReceiptAsync(string? slug, CancellationToken ct = default)
        => Task.FromResult(slug is not null && _receiptStores.TryGetValue(slug, out var s)
            ? s with
            {
                Branches = _branches.Where(kv => kv.Key.Slug == slug)
                    .Select(kv => new StoreReceiptBranchIdentity(
                        kv.Value.BranchId, kv.Value.Code, kv.Value.Name, "03009998888"))
                    .ToArray()
            }
            : null);
}

/// <summary>
/// Test double for Catalog's order validator (CAT-11, the seam Orders prices
/// through): either fails every request with <see cref="FailureCode"/> (a
/// catalog.* code, passed through by Orders verbatim), or prices every line
/// from the per-item price book — <see cref="UnitPrices"/> by menu item id,
/// else <see cref="DefaultUnitPrice"/> — exactly the validator's contract:
/// server-computed unit price and line total, one currency, no client price
/// ever an input. Every request is recorded so a test can prove which channel
/// and branch Orders composed. Mutating the price book after an order is
/// placed is how the snapshot-immutability tests prove stored orders never
/// re-read Catalog.
/// </summary>
public sealed class FakeCatalogOrderValidator : ICatalogOrderValidator
{
    public string? FailureCode { get; set; }

    /// <summary>Channels that fail validation with catalog.channel_not_offered
    /// (D-115, N-03): models an item set not offered on that channel while
    /// other channels validate — the per-channel applicability the real
    /// Catalog validator composes from the published snapshot.</summary>
    public HashSet<CatalogChannel> FailChannels { get; } = new();
    public Dictionary<Guid, decimal> UnitPrices { get; } = new();
    public decimal DefaultUnitPrice { get; set; } = 500m;
    public string Currency { get; set; } = "PKR";

    /// <summary>Every validation request, in call order.</summary>
    public List<CatalogOrderValidationRequest> Requests { get; } = new();

    /// <summary>Optional hook invoked on every validation, after the request
    /// is recorded (D-121 review fix-up tests): lets a test commit a change
    /// to the database MID-PLACEMENT — after a caller's pre-checks and before
    /// the placement transaction inserts — modelling the concurrent-actor
    /// window a placement backstop must close.</summary>
    public Action? OnValidate { get; set; }

    public Task<CatalogOrderValidationResult> ValidateAsync(CatalogOrderValidationRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        OnValidate?.Invoke();
        if (FailureCode is not null)
            return Task.FromResult(CatalogOrderValidationResult.Invalid(FailureCode));
        if (FailChannels.Contains(request.Channel))
            return Task.FromResult(CatalogOrderValidationResult.Invalid("catalog.channel_not_offered"));

        var lines = request.Lines.Select(line =>
        {
            var unit = UnitPrices.TryGetValue(line.MenuItemId, out var price) ? price : DefaultUnitPrice;
            return new CatalogValidatedLine(line.MenuItemId, line.VariantId, unit, line.Quantity, unit * line.Quantity, Currency);
        }).ToArray();
        return Task.FromResult(CatalogOrderValidationResult.Valid(lines, Currency));
    }
}

/// <summary>
/// Test double for Catalog's Guid-bearing published-menu read (design §11
/// option (a)): the trusted-plane source Orders snapshots display names from.
/// Items are registered explicitly by the scenario; the read returns them all
/// (the fake does not model per-branch assignment — the scenario has one
/// branch). Mutating a registered name after an order is placed is how the
/// snapshot tests prove stored orders never re-read Catalog for names either.
/// </summary>
public sealed class FakeCatalogPublishedMenuReader : ICatalogPublishedMenuReader
{
    public Dictionary<Guid, CatalogPublishedMenuItemReadDto> Items { get; } = new();
    public string Currency { get; set; } = "PKR";

    public CatalogPublishedMenuItemReadDto AddItem(Guid menuItemId, string name,
        IReadOnlyList<CatalogPublishedVariantReadDto>? variants = null,
        IReadOnlyList<CatalogPublishedModifierReadDto>? modifiers = null)
    {
        var item = new CatalogPublishedMenuItemReadDto(menuItemId, name, null,
            variants ?? Array.Empty<CatalogPublishedVariantReadDto>(),
            modifiers ?? Array.Empty<CatalogPublishedModifierReadDto>());
        Items[menuItemId] = item;
        return item;
    }

    public Task<CatalogPublishedMenuReadDto?> GetPublishedMenuAsync(Guid tenantId, Guid storeId, Guid? branchId,
        CancellationToken ct = default)
        => Task.FromResult<CatalogPublishedMenuReadDto?>(
            new CatalogPublishedMenuReadDto(Items.Values.ToArray(), Currency));
}

/// <summary>
/// Test double for Store's availability surface (ST-06/ST-07): the composed
/// channel-eligibility verdict is one switch — <see cref="Eligible"/> drives
/// all four legs together, which is the only distinction Orders may act on
/// (IsEligible is their AND). Every eligibility call is recorded so a test can
/// prove which BranchChannel Orders mapped its OrderChannel onto.
/// </summary>
public sealed class FakeStoreAvailability : IStoreAvailability
{
    public bool Eligible { get; set; } = true;

    /// <summary>Channels that answer ineligible even when <see cref="Eligible"/>
    /// is true (D-115, N-03): models a branch whose Delivery legs fail while
    /// its other channels pass.</summary>
    public HashSet<BranchChannel> IneligibleChannels { get; } = new();

    /// <summary>Every (branch, channel) eligibility was asked for, in call order.</summary>
    public List<(Guid BranchId, BranchChannel Channel)> EligibilityCalls { get; } = new();

    public Task<BranchAvailabilityDto?> GetBranchAvailabilityAsync(Guid tenantId, Guid branchId, DateTime utcInstant, CancellationToken ct = default)
        => Task.FromResult<BranchAvailabilityDto?>(null);

    public Task<BranchChannelEligibilityDto?> GetBranchChannelEligibilityAsync(Guid tenantId, Guid branchId,
        BranchChannel channel, DateTime utcInstant, CancellationToken ct = default)
    {
        EligibilityCalls.Add((branchId, channel));
        var eligible = Eligible && !IneligibleChannels.Contains(channel);
        return Task.FromResult<BranchChannelEligibilityDto?>(
            new BranchChannelEligibilityDto(branchId, channel, eligible, eligible, eligible, eligible));
    }
}
