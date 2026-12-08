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
        if (!Enum.IsDefined(request.Visibility)) return Fail<PlanDto>("subscription.validation", "Plan visibility is invalid.");
        var validation = ValidatePlanInput(request.Code, request.Name, request.Category, request.MonthlyPrice,
            request.AnnualPrice, request.Currency, request.TrialDays, request.GracePeriodDays, request.Entitlements);
        if (validation is not null) return Fail<PlanDto>("subscription.validation", validation);
        var code = request.Code.Trim().ToUpperInvariant();
        if (await _db.Plans.AnyAsync(x => x.Code == code, ct)) return Fail<PlanDto>("subscription.plan_duplicate", "That plan code is already in use.", 409);

        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = code, Name = request.Name.Trim(), Description = CleanDescription(request.Description),
            Category = request.Category.Trim(), Visibility = request.Visibility, Status = PlanStatus.Draft,
            DisplayOrder = Math.Max(0, request.DisplayOrder), Recommended = request.Recommended,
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
        if (!Enum.IsDefined(request.Visibility)) return Fail<PlanDto>("subscription.validation", "Plan visibility is invalid.");
        var validation = ValidatePlanInput("valid", request.Name, request.Category, request.MonthlyPrice,
            request.AnnualPrice, request.Currency, request.TrialDays, request.GracePeriodDays, request.Entitlements);
        if (validation is not null) return Fail<PlanDto>("subscription.validation", validation);
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        if (draft is null) return Fail<PlanDto>("subscription.draft_missing", "Create a draft version before editing this plan.", 409);
        if (ValidateMoney(request.MonthlyPrice, "Prices must fit the supported non-negative currency range.",
                "Prices must have at most two decimal places.") is { } monthlyError)
            return Fail<PlanDto>("subscription.validation", monthlyError);
        if (ValidateMoney(request.AnnualPrice, "Prices must fit the supported non-negative currency range.",
                "Prices must have at most two decimal places.") is { } annualError)
            return Fail<PlanDto>("subscription.validation", annualError);

        plan.Name = request.Name.Trim(); plan.Description = CleanDescription(request.Description);
        plan.Category = request.Category.Trim(); plan.Visibility = request.Visibility;
        plan.DisplayOrder = Math.Max(0, request.DisplayOrder); plan.Recommended = request.Recommended;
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
        var plan = await _db.Plans.Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null) return Fail<PlanDto>("subscription.not_found", "Plan was not found.", 404);
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        if (draft is null) return Fail<PlanDto>("subscription.draft_missing", "There is no draft version to publish.", 409);
        if (draft.Entitlements.Any(x => !x.Feature.Active)) return Fail<PlanDto>("subscription.feature_inactive", "A draft references an inactive feature.", 409);
        var effective = request.EffectiveAtUtc.Kind == DateTimeKind.Utc ? request.EffectiveAtUtc : request.EffectiveAtUtc.ToUniversalTime();
        if (effective < UtcNow.AddMinutes(-1)) return Fail<PlanDto>("subscription.validation", "Effective date cannot be in the past.");
        draft.Status = PlanStatus.Published; draft.PublishedAtUtc = UtcNow; draft.EffectiveAtUtc = effective;
        draft.PublishedBy = ActorId; draft.ConcurrencyStamp = Guid.NewGuid();
        plan.Status = PlanStatus.Published;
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
        if (!Enum.IsDefined(input.Type)) return Fail<FeatureDto>("subscription.validation", "Feature type is invalid.");
        if (string.IsNullOrWhiteSpace(input.Key) || string.IsNullOrWhiteSpace(input.Name))
            return Fail<FeatureDto>("subscription.validation", "Feature key and name are required.");
        var key = input.Key.Trim().ToLowerInvariant();
        if (key.Length is 0 or > 100 || input.Name.Trim().Length is 0 or > 160)
            return Fail<FeatureDto>("subscription.validation", "Feature key and name are required and must be within their length limits.");
        if (await _db.Features.AnyAsync(x => x.Key == key, ct)) return Fail<FeatureDto>("subscription.feature_duplicate", "Feature key already exists.", 409);
        var row = new SubscriptionFeature { Key = key, Name = input.Name.Trim(), Description = CleanDescription(input.Description),
            Type = input.Type, Unit = input.Unit?.Trim(), PubliclyDisplayed = input.PubliclyDisplayed,
            UnlimitedAllowed = input.UnlimitedAllowed && input.Type == EntitlementType.Numeric, Active = true, CreatedAtUtc = UtcNow };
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
        if (!active && await _db.PlanEntitlements.AnyAsync(x => x.FeatureKey == row.Key && x.PlanVersion.Status == PlanStatus.Published, ct))
            return Fail<FeatureDto>("subscription.feature_in_use", "Feature is used by a published plan and cannot be deactivated.", 409);
        row.Active = active;
        await AddAuditAsync(null, active ? "feature.activated" : "feature.deactivated", "feature", Guid.Empty, row.Key, ct);
        await _db.SaveChangesAsync(ct);
        NotifyFeatureEntitlementChanged(row.Key);
        return SubscriptionResult<FeatureDto>.Success(ToFeatureDto(row));
    }

    public async Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, CancellationToken ct = default)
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
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).Skip((page - 1) * pageSize).Take(pageSize)
            .Include(x => x.Versions).ThenInclude(x => x.Entitlements).ToListAsync(ct);
        // Map synchronously from the included collections: firing per-plan queries via Task.WhenAll
        // on one scoped DbContext is both an N+1 and an EF Core concurrency violation (PERF-01).
        return Page(rows.Select(x => ToPlanDto(x, includePrivate ? null : UtcNow, includePrivate)).ToList(), page, pageSize, total);
    }

    public async Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<FeatureDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.Features.AsNoTracking();
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Key).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Page(rows.Select(ToFeatureDto).ToList(), page, pageSize, total);
    }

    // Deliberately not service-guarded (D-030): plan-version metadata is global (no tenant
    // data), the platform endpoint enforces platform.subscriptions.manage, and onboarding's
    // trial auto-start selects the newest effective version through this read as part of its
    // system composition. Every state-changing plan operation above is guarded.
    public async Task<IReadOnlyList<PlanVersionDto>> ListPlanVersionsAsync(Guid planId, CancellationToken ct = default)
    {
        var versions = await _db.PlanVersions.AsNoTracking().Where(x => x.PlanId == planId)
            .OrderByDescending(x => x.VersionNumber).Include(x => x.Entitlements).ToListAsync(ct);
        return versions.Select(ToPlanVersionDto).ToArray();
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
        return null;
    }

    private string? ValidatePlanInput(string code, string name, string category, decimal monthly, decimal annual,
        string currency, int trialDays, int graceDays, IReadOnlyList<EntitlementInput> entitlements)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length > 80) return "Plan code is required and limited to 80 characters.";
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 160) return "Plan name is required and limited to 160 characters.";
        if (string.IsNullOrWhiteSpace(category) || category.Trim().Length > 40) return "Plan category is required and limited to 40 characters.";
        if (ValidateMoney(monthly, "Prices must fit the supported non-negative currency range.",
                "Prices must have at most two decimal places.") is { } monthlyError) return monthlyError;
        if (ValidateMoney(annual, "Prices must fit the supported non-negative currency range.",
                "Prices must have at most two decimal places.") is { } annualError) return annualError;
        if (NormalizeCurrency(currency).Length != 3 || NormalizeCurrency(currency).Any(c => c is < 'A' or > 'Z')) return "Currency must be a three-letter code.";
        if (trialDays is < 0 or > 365 || graceDays is < 0 or > 90) return "Trial and grace periods are outside the supported range.";
        if (entitlements is null) return "Entitlements are required.";
        return null;
    }

    // Synchronous DTO mapping from already-loaded Versions/Entitlements (used by list endpoints,
    // whose queries Include both collections). Never issues a database query.
    // For the PUBLIC listing (effectiveAsOf set) the projected version is the EFFECTIVE one
    // (Published and EffectiveAtUtc <= now), the same rule the purchase path enforces in
    // GetCurrentPlanVersionAsync: a scheduled future version must not be advertised as current
    // with a price the buy flow would reject. Admin listings and detail/publish responses
    // (effectiveAsOf null) keep showing the newest published version, including a scheduled one.
    private static PlanDto ToPlanDto(SubscriptionPlan plan, DateTime? effectiveAsOf, bool includeDraft = false)
    {
        var version = plan.Versions.Where(x => x.Status == PlanStatus.Published
                && (effectiveAsOf == null || x.EffectiveAtUtc <= effectiveAsOf))
            .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        IReadOnlyList<EntitlementInput> entitlements = version is null
            ? Array.Empty<EntitlementInput>()
            : version.Entitlements.OrderBy(x => x.FeatureKey)
                .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited)).ToArray();
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Category, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft) : null);
    }

    private async Task<PlanDto> ToPlanDtoAsync(SubscriptionPlan plan, CancellationToken ct, bool includeDraft = false)
    {
        var version = plan.Versions.Where(x => x.Status == PlanStatus.Published)
            .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        IReadOnlyList<EntitlementInput> entitlements = version is null
            ? Array.Empty<EntitlementInput>() : await ReadEntitlementsAsync(version.Id, ct: ct);
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Category, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft) : null);
    }

    private static PlanVersionDto ToPlanVersionDto(SubscriptionPlanVersion version)
        => new(version.Id, version.VersionNumber, version.Name, version.Status, version.MonthlyPrice,
            version.AnnualPrice, version.Currency, version.TrialDays, version.GracePeriodDays,
            version.EffectiveAtUtc, version.Entitlements.OrderBy(x => x.FeatureKey)
                .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited)).ToArray());

    private static FeatureDto ToFeatureDto(SubscriptionFeature feature)
        => new(feature.Key, feature.Name, feature.Description, feature.Type, feature.Unit, feature.PubliclyDisplayed, feature.UnlimitedAllowed, feature.Active);

    private static string? CleanDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        return clean.Length <= 2000 ? clean : clean[..2000];
    }
}
