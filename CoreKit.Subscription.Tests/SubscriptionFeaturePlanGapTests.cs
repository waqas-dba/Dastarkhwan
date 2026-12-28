using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Feature/plan gap program (owner-authorized 2026-12-11) plus the T6
/// feature-key fixes (owner 2026-12-13, lane-13): the known-entitlement-key
/// registry is the single source of truth for keys application code reads;
/// unknown/custom keys cannot be created at all (T6-01), cannot be put on
/// plans or overrides even as legacy rows (T6-02), and never reach public
/// pricing (T6-03); the registry carries plain name/unit/unlimited
/// suggestions for all twelve keys (T6-04; + reports.advanced and
/// catalog.deals 2026-12-20); count limits are whole numbers
/// (T6-05); kind mismatches against the registry are hard refusals on
/// create and update; features delete only while unused and report their
/// usage; a mandatory Numeric limit of 0 does not satisfy the mandate;
/// feature and plan lists search as well as page.
/// </summary>
public sealed class SubscriptionFeaturePlanGapTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public SubscriptionFeaturePlanGapTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Known_keys_registry_allows_feature_flags_manage_as_alternative_reader()
    {
        // Flag administration picks entitlement dependencies from this
        // registry without holding subscription management.
        var flagsOnly = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(
                allowed: SubscriptionPermissionNames.FeatureFlagsManageAlternative));
        var allowed = await flagsOnly.ListKnownEntitlementKeysAsync();
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
        Assert.Equal(14, allowed.Value!.Count);

        // The alternative grants nothing else: the feature list stays
        // subscriptions-only, and a caller with neither is refused.
        var features = await flagsOnly.GetFeatureAsync("store.digital_menu");
        Assert.False(features.IsSuccess);
        Assert.Equal(403, features.Failure!.HttpStatus);
        var neither = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker());
        var denied = await neither.ListKnownEntitlementKeysAsync();
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Known_keys_registry_lists_exactly_the_consumed_keys_with_kinds()
    {
        var result = await _service.ListKnownEntitlementKeysAsync();
        Assert.True(result.IsSuccess);
        var byKey = result.Value!.ToDictionary(x => x.Key);
        Assert.Equal(14, byKey.Count); // + reports.advanced + catalog.deals (2026-12-20), + notifications.push_alerts (2026-12-21), + kitchen.display (D-175, 2026-12-28)
        Assert.Equal(EntitlementType.Numeric, byKey["store.max_branches"].Type);
        Assert.Equal(EntitlementType.Numeric, byKey["store.max_employees_per_branch"].Type);
        Assert.Equal(EntitlementType.Numeric, byKey["delivery.max_zones_per_branch"].Type);
        foreach (var key in new[]
                 {
                     "ordering.dine_in", "ordering.takeaway", "ordering.whatsapp",
                     "ordering.delivery", "store.digital_menu", "storefront.customization",
                     "store.custom_domain", "reports.advanced", "catalog.deals",
                     "notifications.push_alerts", "kitchen.display"
                 })
            Assert.Equal(EntitlementType.Boolean, byKey[key].Type);
        Assert.All(result.Value!, x =>
        {
            Assert.False(string.IsNullOrWhiteSpace(x.Purpose));
            Assert.False(string.IsNullOrWhiteSpace(x.Group));
            Assert.False(string.IsNullOrWhiteSpace(x.Name));
        });
        // T6-04: plain names are the registry's words (lane-13 matrix), so
        // no client humanizes a key; the two counts suggest unit+unlimited.
        Assert.Equal("Branches", byKey["store.max_branches"].Name);
        Assert.Equal("branches", byKey["store.max_branches"].Unit);
        Assert.True(byKey["store.max_branches"].UnlimitedAllowed);
        Assert.Equal("Employees per branch", byKey["store.max_employees_per_branch"].Name);
        Assert.Equal("employees", byKey["store.max_employees_per_branch"].Unit);
        Assert.True(byKey["store.max_employees_per_branch"].UnlimitedAllowed);
        Assert.Equal("Delivery areas per branch", byKey["delivery.max_zones_per_branch"].Name);
        Assert.Equal("delivery areas", byKey["delivery.max_zones_per_branch"].Unit);
        Assert.True(byKey["delivery.max_zones_per_branch"].UnlimitedAllowed);
        Assert.Equal("Online menu for customers", byKey["store.digital_menu"].Name);
        Assert.Equal("Dine-in ordering (at the table)", byKey["ordering.dine_in"].Name);
        Assert.Equal("Takeaway ordering", byKey["ordering.takeaway"].Name);
        Assert.Equal("WhatsApp ordering", byKey["ordering.whatsapp"].Name);
        Assert.Equal("Delivery ordering", byKey["ordering.delivery"].Name);
        Assert.Equal("Shop page colours and style", byKey["storefront.customization"].Name);
        Assert.Equal("Your own web address", byKey["store.custom_domain"].Name);
        Assert.All(result.Value!.Where(x => x.Type == EntitlementType.Boolean), x =>
        {
            Assert.Null(x.Unit);
            Assert.False(x.UnlimitedAllowed);
        });
    }

    [Fact]
    public async Task Unknown_key_is_refused_even_with_acknowledgement()
    {
        var refused = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivrey", "Delivery (typo)", null, EntitlementType.Boolean)));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_key_unknown", refused.Failure!.Code);
        Assert.Equal(400, refused.Failure.HttpStatus);
        Assert.Contains("known keys", refused.Failure.Message);

        // T6-01: the former acknowledgement path is gone — the field is
        // ignored and a custom key is still refused, never created.
        var acknowledged = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("loyalty.points", "Loyalty points", null, EntitlementType.Numeric, "points"),
            AcknowledgeUnknownKey: true));
        Assert.False(acknowledged.IsSuccess);
        Assert.Equal("subscription.feature_key_unknown", acknowledged.Failure!.Code);
        Assert.Equal("subscription.not_found",
            (await _service.GetFeatureAsync("loyalty.points")).Failure!.Code);
    }

    [Fact]
    public async Task Known_key_with_wrong_kind_is_refused_on_create_and_update()
    {
        var wrongKind = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Numeric, "orders")));
        Assert.False(wrongKind.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", wrongKind.Failure!.Code);
        Assert.Equal(409, wrongKind.Failure.HttpStatus);

        var created = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)));
        Assert.True(created.IsSuccess);
        Assert.True(created.Value!.IsKnownKey);

        // An edit asserting a different kind is refused; kind never changes.
        var edit = await _service.UpdateFeatureAsync("ordering.delivery",
            new UpdateFeatureRequest("Delivery ordering", null, Type: EntitlementType.Numeric));
        Assert.False(edit.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", edit.Failure!.Code);

        // A legacy row stored with the wrong kind cannot be edited into
        // respectability either.
        _db.Features.Add(new SubscriptionFeature
        {
            Key = "store.max_branches", Name = "Branches", Type = EntitlementType.Boolean,
            PubliclyDisplayed = true, Active = true, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var legacyEdit = await _service.UpdateFeatureAsync("store.max_branches",
            new UpdateFeatureRequest("Branches", null));
        Assert.False(legacyEdit.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", legacyEdit.Failure!.Code);
    }

    [Fact]
    public async Task Legacy_unknown_key_cannot_be_edited_into_mandatory_or_public()
    {
        // REV-R2-06: a legacy custom row (seeded directly; creation
        // refuses unknown keys) must not become mandatory or publicly
        // displayed through the edit path — it enforces nothing.
        SeedFeature("custom.flag", EntitlementType.Boolean, publiclyDisplayed: false);

        var mandatory = await _service.UpdateFeatureAsync("custom.flag",
            new UpdateFeatureRequest("Custom flag", null,
                PubliclyDisplayed: false, Mandatory: true));
        Assert.False(mandatory.IsSuccess);
        Assert.Equal("subscription.feature_key_unknown", mandatory.Failure!.Code);
        Assert.Equal(409, mandatory.Failure.HttpStatus);

        var publicly = await _service.UpdateFeatureAsync("custom.flag",
            new UpdateFeatureRequest("Custom flag", null, PubliclyDisplayed: true));
        Assert.False(publicly.IsSuccess);
        Assert.Equal("subscription.feature_key_unknown", publicly.Failure!.Code);

        // Cleanup edits stay allowed: rename with both flags off.
        var cleanup = await _service.UpdateFeatureAsync("custom.flag",
            new UpdateFeatureRequest("Custom flag (legacy)", null,
                PubliclyDisplayed: false, Mandatory: false));
        Assert.True(cleanup.IsSuccess, cleanup.Failure?.Message);
        Assert.False(cleanup.Value!.Mandatory);
        Assert.False(cleanup.Value.PubliclyDisplayed);
    }

    [Fact]
    public async Task Delete_unused_feature_succeeds_and_used_feature_is_refused_naming_usage()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)))).IsSuccess);
        // A legacy custom row (pre-T6-01 data, seeded directly because it
        // can no longer be created) stays deletable while unused.
        SeedFeature("custom.flag", EntitlementType.Boolean);

        var plan = await _service.CreatePlanAsync(PlanRequest("GROWTH",
            new[] { new EntitlementInput("ordering.delivery", true) }));
        Assert.True(plan.IsSuccess);

        var refused = await _service.DeleteFeatureAsync("ordering.delivery");
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_in_use", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Contains("GROWTH", refused.Failure.Message);

        var deleted = await _service.DeleteFeatureAsync("custom.flag");
        Assert.True(deleted.IsSuccess);
        Assert.Equal("subscription.not_found",
            (await _service.GetFeatureAsync("custom.flag")).Failure!.Code);
        Assert.Equal("subscription.not_found",
            (await _service.DeleteFeatureAsync("custom.flag")).Failure!.Code);
    }

    [Fact]
    public async Task Delete_refuses_a_feature_referenced_only_by_a_tenant_override()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Takeaway", null, EntitlementType.Boolean)))).IsSuccess);
        var plan = await _service.CreatePlanAsync(PlanRequest("BASE", Array.Empty<EntitlementInput>()));
        Assert.True(plan.IsSuccess);
        // J-07: a newly published plan states every key, so an
        // override-only reference can only be legacy data — seed the
        // published version directly, as pre-completeness rows stand.
        var versionId = await PublishLegacyVersionDirectlyAsync(plan.Value!.Id);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, BillingCycle.Monthly,
            Overrides: new[] { new EntitlementInput("ordering.takeaway", true) }));
        Assert.True(assigned.IsSuccess);

        var refused = await _service.DeleteFeatureAsync("ordering.takeaway");
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_in_use", refused.Failure!.Code);
        Assert.Contains("override", refused.Failure.Message);
    }

    [Fact]
    public async Task Feature_list_and_detail_carry_plan_and_override_usage()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Takeaway", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("ALPHA",
            new[] { new EntitlementInput("ordering.delivery", true) }))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("BETA",
            new[]
            {
                new EntitlementInput("ordering.delivery", true),
                new EntitlementInput("ordering.takeaway", true)
            }))).IsSuccess);

        var list = await _service.ListFeaturesAsync(1, 10);
        var delivery = list.Items.Single(x => x.Key == "ordering.delivery");
        Assert.Equal(2, delivery.PlanUsageCount);
        Assert.Equal(new[] { "ALPHA", "BETA" }, delivery.PlanUsage!.Select(x => x.Code).ToArray());
        Assert.Equal(0, delivery.OverrideUsageCount);
        Assert.True(delivery.IsKnownKey);
        var takeaway = list.Items.Single(x => x.Key == "ordering.takeaway");
        Assert.Equal(1, takeaway.PlanUsageCount);

        var detail = await _service.GetFeatureAsync("ordering.delivery");
        Assert.True(detail.IsSuccess);
        Assert.Equal(2, detail.Value!.PlanUsageCount);
    }

    [Fact]
    public async Task Mandatory_numeric_zero_blocks_assign_request_and_override()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Branches", null, EntitlementType.Numeric, "branches",
                UnlimitedAllowed: true, Mandatory: true)))).IsSuccess);

        // A version published before the mandate (direct data): its stated
        // limit of 0 must not satisfy assignment or a tenant plan request.
        var zeroPlan = await _service.CreatePlanAsync(PlanRequest("ZERO",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 0) }));
        Assert.True(zeroPlan.IsSuccess);
        var publishZero = await _service.PublishAsync(zeroPlan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishZero.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", publishZero.Failure!.Code);

        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var goodPlan = await _service.CreatePlanAsync(PlanRequest("GOOD",
            PlanFixture.Complete(new[] { new EntitlementInput("store.max_branches", NumericValue: 2) })));
        Assert.True(goodPlan.IsSuccess);
        var published = await _service.PublishAsync(goodPlan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        // Override down to 0 is switching the mandatory feature off.
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
        var overrideZero = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", NumericValue: 0) },
            new ChangeSubscriptionRequest("test"));
        Assert.False(overrideZero.IsSuccess);
        Assert.Equal("subscription.invalid_override", overrideZero.Failure!.Code);
    }

    [Fact]
    public async Task Feature_and_plan_lists_search_and_page()
    {
        foreach (var (key, name) in new[]
                 {
                     ("ordering.delivery", "Delivery ordering"),
                     ("ordering.takeaway", "Takeaway ordering"),
                     ("store.digital_menu", "Digital menu")
                 })
            Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
                new FeatureInput(key, name, null, EntitlementType.Boolean)))).IsSuccess);

        var searched = await _service.ListFeaturesAsync(1, 10, "ordering");
        Assert.Equal(2, searched.TotalCount);
        Assert.All(searched.Items, x => Assert.StartsWith("ordering.", x.Key));
        var byName = await _service.ListFeaturesAsync(1, 10, "DIGITAL");
        Assert.Equal("store.digital_menu", Assert.Single(byName.Items).Key);
        var page2 = await _service.ListFeaturesAsync(2, 2);
        Assert.Equal(3, page2.TotalCount);
        Assert.Single(page2.Items);
        var capped = await _service.ListFeaturesAsync(1, 500);
        Assert.Equal(100, capped.PageSize);

        Assert.True((await _service.CreatePlanAsync(PlanRequest("STARTER",
            Array.Empty<EntitlementInput>()))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("GROWTH",
            Array.Empty<EntitlementInput>()))).IsSuccess);
        var plans = await _service.ListPlansAsync(true, 1, 10, "grow");
        Assert.Equal("GROWTH", Assert.Single(plans.Items).Code);
        var allPlans = await _service.ListPlansAsync(true, 1, 1);
        Assert.Equal(2, allPlans.TotalCount);
        Assert.Single(allPlans.Items);
    }

    [Fact]
    public async Task Legacy_custom_and_wrong_kind_keys_are_refused_on_plan_draft_and_publish()
    {
        // Legacy rows seeded directly: a custom key and a known key stored
        // with the wrong kind (T6-02).
        SeedFeature("custom.flag", EntitlementType.Boolean);
        SeedFeature("store.max_branches", EntitlementType.Boolean);

        var custom = await _service.CreatePlanAsync(PlanRequest("CUSTOMPLAN",
            new[] { new EntitlementInput("custom.flag", true) }));
        Assert.False(custom.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", custom.Failure!.Code);
        Assert.Contains("not a key the application reads", custom.Failure.Message);

        var wrongKind = await _service.CreatePlanAsync(PlanRequest("WRONGKIND",
            new[] { new EntitlementInput("store.max_branches", true) }));
        Assert.False(wrongKind.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", wrongKind.Failure!.Code);
        Assert.Contains("reads it as Numeric", wrongKind.Failure.Message);

        // Draft replace refuses them too.
        var plan = await _service.CreatePlanAsync(PlanRequest("CLEAN", Array.Empty<EntitlementInput>()));
        Assert.True(plan.IsSuccess);
        var draftEdit = await _service.UpdateDraftAsync(plan.Value!.Id, new UpdateDraftPlanRequest(
            "CLEAN", null, PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            new[] { new EntitlementInput("custom.flag", true) }));
        Assert.False(draftEdit.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", draftEdit.Failure!.Code);

        // A legacy draft already carrying the custom key (seeded straight
        // into the draft version) cannot publish it either.
        var draftVersionId = plan.Value.DraftVersion!.Id;
        _db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = draftVersionId, FeatureKey = "custom.flag", BooleanValue = true
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var publish = await _service.PublishAsync(plan.Value.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publish.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", publish.Failure!.Code);
        Assert.Equal(409, publish.Failure.HttpStatus);
    }

    [Fact]
    public async Task Legacy_custom_and_wrong_kind_keys_are_refused_as_overrides()
    {
        SeedFeature("custom.flag", EntitlementType.Boolean);
        SeedFeature("store.max_branches", EntitlementType.Boolean);
        var plan = await _service.CreatePlanAsync(PlanRequest("BASE", Array.Empty<EntitlementInput>()));
        Assert.True(plan.IsSuccess);
        // Legacy published version seeded directly (see above): this
        // catalogue could never publish complete values today.
        var versionId = await PublishLegacyVersionDirectlyAsync(plan.Value!.Id);

        var customAssign = await _service.AssignAsync(new AssignSubscriptionRequest(
            Guid.NewGuid(), versionId, BillingCycle.Monthly,
            Overrides: new[] { new EntitlementInput("custom.flag", true) }));
        Assert.False(customAssign.IsSuccess);
        Assert.Equal("subscription.invalid_override", customAssign.Failure!.Code);

        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, BillingCycle.Monthly))).IsSuccess);
        var wrongKindOverride = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", true) },
            new ChangeSubscriptionRequest("test"));
        Assert.False(wrongKindOverride.IsSuccess);
        Assert.Equal("subscription.invalid_override", wrongKindOverride.Failure!.Code);
        Assert.Contains("reads it as Numeric", wrongKindOverride.Failure.Message);
    }

    [Fact]
    public async Task Public_pricing_excludes_legacy_custom_keys_but_platform_list_keeps_them()
    {
        // Published plan carrying a known feature, then a legacy custom
        // entitlement seeded into the published version (pre-T6-02 data).
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery ordering", null, EntitlementType.Boolean)))).IsSuccess);
        SeedFeature("custom.flag", EntitlementType.Boolean, publiclyDisplayed: true);
        var plan = await _service.CreatePlanAsync(PlanRequest("PUBLICPLAN",
            new[] { new EntitlementInput("ordering.delivery", true) }));
        Assert.True(plan.IsSuccess);
        // Seed the custom entitlement into the draft, then flip the version
        // to Published directly — the state pre-T6-02 data would be in
        // (the immutability guard rightly blocks editing a published
        // version's entitlements after the fact).
        _db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = plan.Value!.DraftVersion!.Id,
            FeatureKey = "custom.flag", BooleanValue = true
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var stored = await _db.Plans.Include(x => x.Versions).SingleAsync(x => x.Id == plan.Value.Id);
        stored.Status = PlanStatus.Published;
        var version = stored.Versions.Single();
        version.Status = PlanStatus.Published;
        version.EffectiveAtUtc = _time.Now.UtcDateTime;
        version.PublishedAtUtc = _time.Now.UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // T6-03: the anonymous pricing projection never sells the inert key.
        var publicPlan = Assert.Single((await _service.ListPlansAsync(false, 1, 10)).Items);
        Assert.Equal(new[] { "ordering.delivery" },
            publicPlan.Entitlements.Select(x => x.FeatureKey).ToArray());
        // The platform listing still shows it, so the operator can clean it up.
        var platformPlan = Assert.Single((await _service.ListPlansAsync(true, 1, 10)).Items);
        Assert.Contains(platformPlan.Entitlements, x => x.FeatureKey == "custom.flag");
    }

    [Fact]
    public async Task Fractional_count_limits_are_refused_on_plan_and_override()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Branches", null, EntitlementType.Numeric, "branches",
                UnlimitedAllowed: true)))).IsSuccess);

        // T6-05: 2.5 branches is refused at draft save; 2 and unlimited pass.
        var fractional = await _service.CreatePlanAsync(PlanRequest("FRACTIONAL",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 2.5m) }));
        Assert.False(fractional.IsSuccess);
        Assert.Equal("subscription.invalid_entitlement", fractional.Failure!.Code);
        Assert.Contains("whole number", fractional.Failure.Message);

        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var plan = await _service.CreatePlanAsync(PlanRequest("WHOLE",
            PlanFixture.Complete(new[] { new EntitlementInput("store.max_branches", NumericValue: 2) })));
        Assert.True(plan.IsSuccess);
        var unlimited = await _service.CreatePlanAsync(PlanRequest("UNLIMITED",
            new[] { new EntitlementInput("store.max_branches", Unlimited: true) }));
        Assert.True(unlimited.IsSuccess, unlimited.Failure?.Message);
        var published = await _service.PublishAsync(plan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly))).IsSuccess);

        var fractionalOverride = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", NumericValue: 2.5m) },
            new ChangeSubscriptionRequest("test"));
        Assert.False(fractionalOverride.IsSuccess);
        Assert.Equal("subscription.invalid_override", fractionalOverride.Failure!.Code);
        Assert.Contains("whole number", fractionalOverride.Failure.Message);

        var wholeOverride = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", NumericValue: 3) },
            new ChangeSubscriptionRequest("test"));
        Assert.True(wholeOverride.IsSuccess, wholeOverride.Failure?.Message);
        var unlimitedOverride = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", Unlimited: true) },
            new ChangeSubscriptionRequest("test"));
        Assert.True(unlimitedOverride.IsSuccess, unlimitedOverride.Failure?.Message);
    }

    // The plan NAME is the code word, so the auto-generated code (T7)
    // equals it and usage/search assertions can name the code plainly.
    private static CreatePlanRequest PlanRequest(string code, IReadOnlyList<EntitlementInput> entitlements)
        => new(null, code, null, PlanVisibility.Public, 1, false,
            1000m, 10000m, "PKR", 0, 3, entitlements);

    // Flips a draft plan/version to Published directly — the state
    // pre-J-07-completeness data stands in, for fixtures whose subject
    // is legacy rows a complete publish can no longer produce.
    private async Task<Guid> PublishLegacyVersionDirectlyAsync(Guid planId)
    {
        _db.ChangeTracker.Clear();
        var stored = await _db.Plans.Include(x => x.Versions).SingleAsync(x => x.Id == planId);
        stored.Status = PlanStatus.Published;
        var version = stored.Versions.Single();
        version.Status = PlanStatus.Published;
        version.EffectiveAtUtc = _time.Now.UtcDateTime;
        version.PublishedAtUtc = _time.Now.UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return version.Id;
    }

    // Direct catalogue seed for legacy rows the service now refuses to
    // create (custom keys, wrong-kind known keys).
    private void SeedFeature(string key, EntitlementType type, bool publiclyDisplayed = true,
        bool unlimitedAllowed = false)
    {
        _db.Features.Add(new SubscriptionFeature
        {
            Key = key, Name = key, Type = type, PubliclyDisplayed = publiclyDisplayed,
            UnlimitedAllowed = unlimitedAllowed, Active = true,
            CreatedAtUtc = _time.Now.UtcDateTime
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
