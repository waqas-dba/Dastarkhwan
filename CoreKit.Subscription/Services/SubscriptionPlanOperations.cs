using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<PlanDto>> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<PlanDto>("subscription.validation", "Plan details are required.");
        // Shape validation (visibility, code/name/category limits, the D-100 money
        // standard, currency, trial/grace ranges, entitlement keys) — lifted into
        // CreatePlanRequestValidator; the first failure message answers exactly as
        // the former ValidatePlanInput checks did.
        if (await FirstValidationErrorAsync(_createPlanValidator, request, ct) is { } validation)
            return Fail<PlanDto>("subscription.validation", validation);
        var code = request.Code.Trim().ToUpperInvariant();
        if (await _db.Plans.AnyAsync(x => x.Code == code, ct)) return Fail<PlanDto>("subscription.plan_duplicate", "That plan code is already in use.", 409);

        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = code, Name = request.Name.Trim(), Description = CleanDescription(request.Description),
            Category = request.Category.Trim(), Visibility = request.Visibility, Status = PlanStatus.Draft,
            DisplayOrder = request.DisplayOrder, Recommended = request.Recommended,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        var version = CreateVersion(plan.Id, 1, request.Name, request.Description, request.MonthlyPrice,
            request.AnnualPrice, request.Currency, request.TrialDays, request.GracePeriodDays);
        var error = await AddEntitlementsAsync(version, request.Entitlements, ct);
        if (error is not null) return Fail<PlanDto>("subscription.invalid_entitlement", error);
        plan.Versions.Add(version);
        _db.Plans.Add(plan);
        await AddAuditAsync(null, "plan.created", "plan", plan.Id, null, ct);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent create with the same code won the race; the unique index is the arbiter.
            _db.ChangeTracker.Clear();
            return Fail<PlanDto>("subscription.plan_duplicate", "That plan code is already in use.", 409);
        }
        return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct, includeDraft: true));
    }

    public async Task<SubscriptionResult<PlanDto>> UpdateDraftAsync(Guid planId, UpdateDraftPlanRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<PlanDto>("subscription.validation", "Plan details are required.");
        // Shape validation — lifted into UpdateDraftPlanRequestValidator, including
        // the D-100 money standard this method used to re-check separately after the
        // shared plan-input validation; the validator is now the single check.
        if (await FirstValidationErrorAsync(_updateDraftPlanValidator, request, ct) is { } validation)
            return Fail<PlanDto>("subscription.validation", validation);
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        // Audit B-08: an archived plan is retired; its leftover draft must
        // not be edited (or published below) back into the catalogue.
        if (plan.Status == PlanStatus.Archived)
            return Fail<PlanDto>("subscription.plan_archived", "This plan is archived and its draft can no longer be edited.", 409);
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        if (draft is null) return Fail<PlanDto>("subscription.draft_missing", "Create a draft version before editing this plan.", 409);

        plan.Name = request.Name.Trim(); plan.Description = CleanDescription(request.Description);
        plan.Category = request.Category.Trim(); plan.Visibility = request.Visibility;
        plan.DisplayOrder = request.DisplayOrder; plan.Recommended = request.Recommended;
        draft.Name = plan.Name; draft.Description = plan.Description; draft.MonthlyPrice = request.MonthlyPrice;
        draft.AnnualPrice = request.AnnualPrice; draft.Currency = NormalizeCurrency(request.Currency);
        draft.TrialDays = request.TrialDays; draft.GracePeriodDays = request.GracePeriodDays;
        draft.ConcurrencyStamp = Guid.NewGuid();
        var error = await ReplaceDraftEntitlementsAsync(draft, request.Entitlements, ct);
        if (error is not null) return Fail<PlanDto>("subscription.invalid_entitlement", error);
        await AddAuditAsync(null, "plan.draft_updated", "plan", plan.Id, null, ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct, includeDraft: true));
    }

    public async Task<SubscriptionResult<PlanDto>> CreateNextDraftAsync(Guid planId, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        if (plan.Status == PlanStatus.Archived)
            return Fail<PlanDto>("subscription.plan_archived", "This plan is archived and a new draft version cannot be created for it.", 409);
        if (plan.Versions.Any(x => x.Status == PlanStatus.Draft)) return Fail<PlanDto>("subscription.draft_exists", "This plan already has a draft version.", 409);
        var source = plan.Versions.OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        if (source is null) return Fail<PlanDto>("subscription.version_missing", "Plan has no version to copy.", 409);
        var draft = CreateVersion(plan.Id, source.VersionNumber + 1, source.Name, source.Description,
            source.MonthlyPrice, source.AnnualPrice, source.Currency, source.TrialDays, source.GracePeriodDays);
        foreach (var e in source.Entitlements)
            draft.Entitlements.Add(new PlanEntitlement { PlanVersionId = draft.Id, FeatureKey = e.FeatureKey,
                BooleanValue = e.BooleanValue, NumericValue = e.NumericValue, Unlimited = e.Unlimited });
        _db.PlanVersions.Add(draft);
        await AddAuditAsync(null, "plan.draft_created", "plan", plan.Id, null, ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct, includeDraft: true));
    }

    public async Task<SubscriptionResult<PlanDto>> PublishAsync(Guid planId, PublishPlanRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<PlanDto>("subscription.validation", "Publish details are required.");
        // Shape validation point (PublishPlanRequestValidator is rule-free by design:
        // the effective-date check below is relative to now and stays a service rule).
        if (await FirstValidationErrorAsync(_publishPlanValidator, request, ct) is { } validation)
            return Fail<PlanDto>("subscription.validation", validation);
        // ThenInclude Feature: the inactive-feature guard below dereferences
        // entitlement.Feature — without the include it is null on a fresh
        // context and publishing any plan WITH entitlements 500s.
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .ThenInclude(x => x.Feature)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        // Audit B-08: publishing must never silently reactivate a retired
        // or paused plan. Archived refuses outright; Inactive publishes
        // the version but stays paused until deliberately resumed.
        if (plan.Status == PlanStatus.Archived)
            return Fail<PlanDto>("subscription.plan_archived", "This plan is archived and cannot be published again.", 409);
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        if (draft is null) return Fail<PlanDto>("subscription.draft_missing", "There is no draft version to publish.", 409);
        if (draft.Entitlements.Any(x => !x.Feature.Active)) return Fail<PlanDto>("subscription.feature_inactive", "A draft references an inactive feature.", 409);
        // B2: a version missing an active mandatory feature cannot publish —
        // the backend enforcement behind the plan designer's mandatory rule.
        var missingMandatory = await MissingMandatoryKeysAsync(draft.Entitlements, ct);
        if (missingMandatory.Count > 0)
            return Fail<PlanDto>("subscription.mandatory_feature_missing", MandatoryMissingMessage(missingMandatory), 409);
        var effective = request.EffectiveAtUtc.Kind == DateTimeKind.Utc ? request.EffectiveAtUtc : request.EffectiveAtUtc.ToUniversalTime();
        if (effective < UtcNow.AddMinutes(-1)) return Fail<PlanDto>("subscription.validation", "Effective date cannot be in the past.");
        draft.Status = PlanStatus.Published; draft.PublishedAtUtc = UtcNow; draft.EffectiveAtUtc = effective;
        draft.PublishedBy = ActorId; draft.ConcurrencyStamp = Guid.NewGuid();
        if (plan.Status != PlanStatus.Inactive) plan.Status = PlanStatus.Published;
        await AddAuditAsync(null, "plan.version_published", "plan-version", draft.Id, null, ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct));
    }

    public async Task<SubscriptionResult<PlanDto>> SetPlanStatusAsync(Guid planId, PlanStatus status, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (!Enum.IsDefined(status)) return Fail<PlanDto>("subscription.validation", "Plan status is invalid.");
        if (status is PlanStatus.Draft or PlanStatus.Published)
            return Fail<PlanDto>("subscription.validation", "Use draft editing and publishing operations to change plan versions.");
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements).FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        if (status == PlanStatus.Archived && await _db.Subscriptions.IgnoreQueryFilters().AnyAsync(x => x.PlanId == planId
                && (x.Status == SubscriptionStatus.Pending || x.Status == SubscriptionStatus.Trialing
                    || x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.PastDue
                    || x.Status == SubscriptionStatus.Suspended), ct))
            return Fail<PlanDto>("subscription.plan_in_use", "This plan still has current subscriptions and cannot be archived. Move or end those subscriptions first.", 409);
        plan.Status = status;
        await AddAuditAsync(null, status == PlanStatus.Archived ? "plan.archived" : "plan.deactivated", "plan", plan.Id, null, ct);
        await _db.SaveChangesAsync(ct);
        return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct));
    }

    public async Task<SubscriptionResult<FeatureDto>> CreateFeatureAsync(CreateFeatureRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<FeatureDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request?.Feature is not { } input)
            return Fail<FeatureDto>("subscription.validation", "Feature details are required.");
        // Shape validation (feature type, key/name requirement and length limits) —
        // lifted into CreateFeatureRequestValidator / FeatureInputValidator.
        if (await FirstValidationErrorAsync(_createFeatureValidator, request, ct) is { } validation)
            return Fail<FeatureDto>("subscription.validation", validation);
        var key = input.Key.Trim().ToLowerInvariant();
        // Registry truth (feature/plan gap program): a known key created
        // with the wrong kind would never grant what its name promises —
        // hard refuse. An unknown key is allowed only as a deliberate
        // custom feature the operator acknowledges no module reads yet;
        // without that, a typo of a known key would silently create a
        // dead feature.
        if (KnownEntitlementKeys.TryGet(key, out var known))
        {
            if (known.Type != input.Type)
                return Fail<FeatureDto>("subscription.feature_kind_mismatch",
                    $"Feature '{key}' is read by the application as a {known.Type} feature ({known.Purpose}) Create it as {known.Type}, not {input.Type}.", 409);
        }
        else if (!request.AcknowledgeUnknownKey)
        {
            return Fail<FeatureDto>("subscription.feature_key_unknown",
                $"Feature key '{key}' is not a key the application reads, so putting it on a plan would change nothing for customers. Check the spelling against the known keys, or resend with acknowledgeUnknownKey=true to create it as a custom feature.", 400);
        }
        if (await _db.Features.AnyAsync(x => x.Key == key, ct)) return Fail<FeatureDto>("subscription.feature_duplicate", "Feature key already exists.", 409);
        // B2: creating a feature already mandatory must not silently make
        // live plans unassignable (see PlansBlockingMandatoryAsync).
        if (input.Mandatory)
        {
            var blocking = await PlansBlockingMandatoryAsync(key, input.Type, ct);
            if (blocking.Count > 0)
                return Fail<FeatureDto>("subscription.feature_mandatory_blocked", MandatoryBlockedMessage(key, blocking), 409);
        }
        var row = new SubscriptionFeature { Key = key, Name = input.Name.Trim(), Description = CleanDescription(input.Description),
            Type = input.Type, Unit = input.Unit?.Trim(), PubliclyDisplayed = input.PubliclyDisplayed,
            UnlimitedAllowed = input.UnlimitedAllowed && input.Type == EntitlementType.Numeric, Active = true,
            Mandatory = input.Mandatory, CreatedAtUtc = UtcNow };
        _db.Features.Add(row);
        await AddAuditAsync(null, "feature.created", "feature", Guid.Empty, key, ct);
        await _db.SaveChangesAsync(ct);
        NotifyFeatureEntitlementChanged(row.Key);
        return SubscriptionResult<FeatureDto>.Success(ToFeatureDto(row));
    }

    public async Task<SubscriptionResult<FeatureDto>> SetFeatureActiveAsync(string key, bool active, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<FeatureDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (string.IsNullOrWhiteSpace(key)) return Fail<FeatureDto>("subscription.validation", "Feature key is required.");
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == key.Trim().ToLowerInvariant(), ct);
        if (row is null) return Fail<FeatureDto>("subscription.not_found", "Feature was not found.", 404);
        // B2: deactivating a mandatory feature would silently drop the
        // mandate (mandatory enforcement reads active features only). The
        // owner removes the mandatory flag first, as a deliberate act.
        if (!active && row.Mandatory)
            return Fail<FeatureDto>("subscription.feature_mandatory", "A mandatory feature cannot be deactivated. Remove its mandatory flag first.", 409);
        if (active && row.Mandatory && !row.Active)
        {
            var blocking = await PlansBlockingMandatoryAsync(row.Key, row.Type, ct);
            if (blocking.Count > 0)
                return Fail<FeatureDto>("subscription.feature_mandatory_blocked", MandatoryBlockedMessage(row.Key, blocking), 409);
        }
        if (!active && await _db.PlanEntitlements.AnyAsync(x => x.FeatureKey == row.Key && x.PlanVersion.Status == PlanStatus.Published, ct))
            return Fail<FeatureDto>("subscription.feature_in_use", "Feature is used by a published plan and cannot be deactivated.", 409);
        if (!active && await _db.Overrides.IgnoreQueryFilters().AnyAsync(x => x.FeatureKey == row.Key, ct))
            return Fail<FeatureDto>("subscription.feature_in_use", "Feature is used by a tenant override and cannot be deactivated.", 409);
        row.Active = active;
        await AddAuditAsync(null, active ? "feature.activated" : "feature.deactivated", "feature", Guid.Empty, row.Key, ct);
        await _db.SaveChangesAsync(ct);
        NotifyFeatureEntitlementChanged(row.Key);
        return SubscriptionResult<FeatureDto>.Success(await ToFeatureDtoWithUsageAsync(row, ct));
    }

    public Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, CancellationToken ct = default)
        => ListPlansAsync(includePrivate, page, pageSize, null, ct);

    public async Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, string? search, CancellationToken ct = default)
    {
        // The public listing (includePrivate: false) is anonymous by design — the storefront
        // catalog and onboarding read it. Only the platform listing of every plan, drafts
        // included, is permission-guarded (D-030).
        if (includePrivate && !await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<PlanDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.Plans.AsNoTracking();
        if (!includePrivate)
            query = query.Where(x => x.Status == PlanStatus.Published && x.Visibility == PlanVisibility.Public);
        if (NormalizeSearch(search) is { } term)
            query = query.Where(x => x.Code.ToLower().Contains(term) || x.Name.ToLower().Contains(term)
                || x.Category.ToLower().Contains(term));
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).Skip((page - 1) * pageSize).Take(pageSize)
            .Include(x => x.Versions).ThenInclude(x => x.Entitlements).ToListAsync(ct);
        // D-146C: the PUBLIC projection carries only features the platform
        // marked PubliclyDisplayed — internal feature keys must not leak
        // onto the anonymous pricing surface. One catalogue read for the
        // page; an entitlement whose feature row is missing is excluded
        // (fail closed). Platform listings keep every entitlement.
        HashSet<string>? publicKeys = null;
        // Lane D: one catalogue read also stamps each entitlement's
        // feature display name (FeatureName) for pricing/platform words.
        var catalogue = await _db.Features.AsNoTracking()
            .Select(x => new { x.Key, x.Name, x.PubliclyDisplayed }).ToListAsync(ct);
        var featureNames = catalogue.ToDictionary(x => x.Key, x => x.Name, StringComparer.Ordinal);
        if (!includePrivate)
            publicKeys = catalogue.Where(x => x.PubliclyDisplayed)
                .Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        // Map synchronously from the included collections: firing per-plan queries via Task.WhenAll
        // on one scoped DbContext is both an N+1 and an EF Core concurrency violation (PERF-01).
        return Page(rows.Select(x => ToPlanDto(x, includePrivate ? null : UtcNow, includePrivate, publicKeys, featureNames)).ToList(), page, pageSize, total);
    }

    public Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, CancellationToken ct = default)
        => ListFeaturesAsync(page, pageSize, null, ct);

    public async Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, string? search, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<FeatureDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.Features.AsNoTracking();
        if (NormalizeSearch(search) is { } term)
            query = query.Where(x => x.Key.Contains(term) || x.Name.ToLower().Contains(term)
                || (x.Description != null && x.Description.ToLower().Contains(term)));
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Key).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        // Usage for the whole page in two grouped queries (LoadFeatureUsageAsync).
        var usage = await LoadFeatureUsageAsync(rows.Select(x => x.Key).ToList(), ct);
        return Page(rows.Select(row =>
        {
            var (planCount, plans, overrideCount) = usage[row.Key];
            return ToFeatureDto(row) with
            {
                PlanUsageCount = planCount, PlanUsage = plans, OverrideUsageCount = overrideCount
            };
        }).ToList(), page, pageSize, total);
    }

    // Search terms are operator/customer typing, not a query language:
    // trimmed, lower-cased (stored keys/codes compare in lower case),
    // length-capped, blank means unfiltered.
    private static string? NormalizeSearch(string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return null;
        var term = search.Trim().ToLowerInvariant();
        return term.Length <= 100 ? term : term[..100];
    }

    // Deliberately not service-guarded (D-030): plan-version metadata is global (no tenant
    // data), the platform endpoint enforces platform.subscriptions.manage, and onboarding's
    // trial auto-start selects the newest effective version through this read as part of its
    // system composition. Every state-changing plan operation above is guarded.
    public async Task<IReadOnlyList<PlanVersionDto>> ListPlanVersionsAsync(Guid planId, CancellationToken ct = default)
    {
        var versions = await _db.PlanVersions.AsNoTracking().Where(x => x.PlanId == planId)
            .OrderByDescending(x => x.VersionNumber).Include(x => x.Entitlements)
            .ThenInclude(x => x.Feature).ToListAsync(ct);
        return versions.Select<SubscriptionPlanVersion, PlanVersionDto>(v => ToPlanVersionDto(v)).ToArray();
    }

    // The contract surface of the ONE effective-version resolution (D-058):
    // NewestPublishedVersionAsync is the same determination the renewal paths
    // use internally (D-042), and PublishedVersionAsync — which it funnels
    // through — is the purchasability rule AssignAsync enforces (IND-03).
    // Deliberately not service-guarded, on the same basis as
    // ListPlanVersionsAsync above (D-030): plan-version metadata is global
    // (no tenant data), and onboarding's trial auto-start consumes this read
    // as part of its system composition. Before D-058, onboarding re-derived
    // this rule from ListPlanVersionsAsync output and the two copies could
    // have drifted apart silently (ARCH-3).
    public async Task<PlanVersionDto?> GetCurrentPlanVersionAsync(Guid planId, CancellationToken ct = default)
    {
        var version = await NewestPublishedVersionAsync(planId, ct);
        return version is null ? null : ToPlanVersionDto(version);
    }

    private SubscriptionPlanVersion CreateVersion(Guid planId, int number, string name, string? description,
        decimal monthly, decimal annual, string currency, int trialDays, int graceDays)
        => new() { Id = Guid.NewGuid(), PlanId = planId, VersionNumber = number, Name = name.Trim(),
            Description = CleanDescription(description), MonthlyPrice = monthly, AnnualPrice = annual,
            Currency = NormalizeCurrency(currency), TrialDays = trialDays, GracePeriodDays = graceDays,
            Status = PlanStatus.Draft, CreatedAtUtc = UtcNow };

    // Loads every ACTIVE feature referenced by the inputs in ONE query (D-031), keyed by
    // normalized feature key. The validation loops below then run entirely in memory, in
    // input order, checking key-required, duplicate, unknown/inactive and value in the
    // same per-input sequence as the old per-entitlement queries — so the first error
    // returned for any given input is unchanged; only the round trips are gone.
    private async Task<Dictionary<string, SubscriptionFeature>> LoadActiveFeaturesAsync(
        IReadOnlyList<EntitlementInput> inputs, CancellationToken ct)
    {
        var keys = inputs
            .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.FeatureKey))
            .Select(x => x.FeatureKey.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0) return new Dictionary<string, SubscriptionFeature>(StringComparer.Ordinal);
        var rows = await _db.Features.AsNoTracking().Where(x => keys.Contains(x.Key) && x.Active).ToListAsync(ct);
        return rows.ToDictionary(x => x.Key, StringComparer.Ordinal);
    }

    private async Task<string?> AddEntitlementsAsync(SubscriptionPlanVersion version, IReadOnlyList<EntitlementInput> inputs, CancellationToken ct)
    {
        var list = inputs ?? Array.Empty<EntitlementInput>();
        if (list.Count > MaxEntitlementsPerPlanVersion)
            return $"A plan version cannot have more than {MaxEntitlementsPerPlanVersion} entitlements.";
        var features = await LoadActiveFeaturesAsync(list, ct);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in list)
        {
            if (input is null || string.IsNullOrWhiteSpace(input.FeatureKey)) return "Entitlement feature key is required.";
            var key = input.FeatureKey.Trim().ToLowerInvariant();
            if (!keys.Add(key)) return $"Duplicate entitlement '{key}'.";
            if (!features.TryGetValue(key, out var feature)) return $"Unknown or inactive feature '{key}'.";
            var invalid = ValidateEntitlementValue(input, feature);
            if (invalid is not null) return invalid;
            version.Entitlements.Add(new PlanEntitlement { PlanVersionId = version.Id, FeatureKey = key,
                BooleanValue = input.BooleanValue, NumericValue = input.NumericValue, Unlimited = input.Unlimited });
        }
        return null;
    }

    private async Task<string?> ReplaceDraftEntitlementsAsync(SubscriptionPlanVersion version,
        IReadOnlyList<EntitlementInput> inputs, CancellationToken ct)
    {
        var list = inputs ?? Array.Empty<EntitlementInput>();
        if (list.Count > MaxEntitlementsPerPlanVersion)
            return $"A plan version cannot have more than {MaxEntitlementsPerPlanVersion} entitlements.";
        var features = await LoadActiveFeaturesAsync(list, ct);
        var desired = new Dictionary<string, EntitlementInput>(StringComparer.Ordinal);
        foreach (var input in list)
        {
            if (input is null || string.IsNullOrWhiteSpace(input.FeatureKey)) return "Entitlement feature key is required.";
            var key = input.FeatureKey.Trim().ToLowerInvariant();
            if (!desired.TryAdd(key, input)) return $"Duplicate entitlement '{key}'.";
            if (!features.TryGetValue(key, out var feature)) return $"Unknown or inactive feature '{key}'.";
            var invalid = ValidateEntitlementValue(input, feature);
            if (invalid is not null) return invalid;
        }
        var current = version.Entitlements.ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        foreach (var row in current.Values)
        {
            if (!desired.TryGetValue(row.FeatureKey, out var value))
            {
                _db.PlanEntitlements.Remove(row);
                continue;
            }
            row.BooleanValue = value.BooleanValue; row.NumericValue = value.NumericValue; row.Unlimited = value.Unlimited;
            desired.Remove(row.FeatureKey);
        }
        foreach (var pair in desired)
            version.Entitlements.Add(new PlanEntitlement { PlanVersionId = version.Id, FeatureKey = pair.Key,
                BooleanValue = pair.Value.BooleanValue, NumericValue = pair.Value.NumericValue, Unlimited = pair.Value.Unlimited });
        return null;
    }

    private string? ValidateEntitlementValue(EntitlementInput input, SubscriptionFeature feature)
    {
        if (!Enum.IsDefined(feature.Type)) return $"Feature '{feature.Key}' has an invalid type.";
        if (feature.Type == EntitlementType.Boolean && (input.BooleanValue is null || input.NumericValue is not null || input.Unlimited))
            return $"Boolean feature '{feature.Key}' requires only a Boolean value.";
        if (feature.Type == EntitlementType.Numeric && (input.BooleanValue is not null || input.Unlimited && !feature.UnlimitedAllowed
            || !input.Unlimited && input.NumericValue is null or < 0 || input.NumericValue > _options.MaxEntitlementValue))
            return $"Numeric feature '{feature.Key}' requires a non-negative value or an allowed explicit unlimited value.";
        if (input.NumericValue is { } numeric && decimal.Round(numeric, 4) != numeric)
            return $"Numeric feature '{feature.Key}' must have at most four decimal places.";
        return null;
    }

    // The former ValidatePlanInput helper's checks now live in
    // CreatePlanRequestValidator / UpdateDraftPlanRequestValidator (FluentValidation
    // Stage 4), executed at the top of CreatePlanAsync / UpdateDraftAsync.

    // Synchronous DTO mapping from already-loaded Versions/Entitlements (used by list endpoints,
    // whose queries Include both collections). Never issues a database query.
    // For the PUBLIC listing (effectiveAsOf set) the projected version is the EFFECTIVE one
    // (Published and EffectiveAtUtc <= now), the same rule the purchase path enforces in
    // GetCurrentPlanVersionAsync: a scheduled future version must not be advertised as current
    // with a price the buy flow would reject. Admin listings and detail/publish responses
    // (effectiveAsOf null) keep showing the newest published version, including a scheduled one.
    private static PlanDto ToPlanDto(SubscriptionPlan plan, DateTime? effectiveAsOf, bool includeDraft = false,
        HashSet<string>? publiclyDisplayedKeys = null, IReadOnlyDictionary<string, string>? featureNames = null)
    {
        var version = plan.Versions.Where(x => x.Status == PlanStatus.Published
                && (effectiveAsOf == null || x.EffectiveAtUtc <= effectiveAsOf))
            .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        IReadOnlyList<EntitlementInput> entitlements = version is null
            ? Array.Empty<EntitlementInput>()
            : version.Entitlements
                .Where(x => publiclyDisplayedKeys is null || publiclyDisplayedKeys.Contains(x.FeatureKey))
                .OrderBy(x => x.FeatureKey)
                .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan,
                    featureNames is not null && featureNames.TryGetValue(x.FeatureKey, out var n) ? n : x.Feature?.Name)).ToArray();
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Category, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft, featureNames) : null,
            version?.EffectiveAtUtc);
    }

    private async Task<PlanDto> ToPlanDtoAsync(SubscriptionPlan plan, CancellationToken ct, bool includeDraft = false)
    {
        var version = plan.Versions.Where(x => x.Status == PlanStatus.Published)
            .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        IReadOnlyList<EntitlementInput> entitlements = version is null
            ? Array.Empty<EntitlementInput>() : await ReadEntitlementsAsync(version.Id, ct: ct);
        var draftNames = draft is null ? null : await _db.Features.AsNoTracking()
            .Where(x => draft.Entitlements.Select(e => e.FeatureKey).Contains(x.Key))
            .ToDictionaryAsync(x => x.Key, x => x.Name, StringComparer.Ordinal, ct);
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Category, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft, draftNames) : null,
            version?.EffectiveAtUtc);
    }

    private static PlanVersionDto ToPlanVersionDto(SubscriptionPlanVersion version,
        IReadOnlyDictionary<string, string>? featureNames = null)
        => new(version.Id, version.VersionNumber, version.Name, version.Status, version.MonthlyPrice,
            version.AnnualPrice, version.Currency, version.TrialDays, version.GracePeriodDays,
            version.EffectiveAtUtc, version.Entitlements.OrderBy(x => x.FeatureKey)
                .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan,
                    featureNames is not null && featureNames.TryGetValue(x.FeatureKey, out var n) ? n : x.Feature?.Name)).ToArray());

    private static FeatureDto ToFeatureDto(SubscriptionFeature feature)
        => new(feature.Key, feature.Name, feature.Description, feature.Type, feature.Unit, feature.PubliclyDisplayed, feature.UnlimitedAllowed, feature.Active, feature.Mandatory,
            IsKnownKey: KnownEntitlementKeys.IsKnown(feature.Key));

    private static string? CleanDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        return clean;
    }
}
