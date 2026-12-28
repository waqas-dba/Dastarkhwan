using System.Globalization;
using System.Text;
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
        // Shape validation (visibility, name limits, the D-100 money
        // standard, currency, trial/grace ranges, entitlement keys) — lifted into
        // CreatePlanRequestValidator; the first failure message answers exactly as
        // the former ValidatePlanInput checks did.
        if (await FirstValidationErrorAsync(_createPlanValidator, request, ct) is { } validation)
            return Fail<PlanDto>("subscription.validation", validation);
        // BILL-03 SoD (draft-base rule, BILL-02 §3.4): the initial
        // draft's stored base is null, so creating a plan WITH a
        // commission rate additionally requires
        // platform.commission.manage; null needs subscriptions only.
        if (request.CommissionRatePercent is not null
            && await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformCommissionManage, ct) is { } commissionDenied)
            return commissionDenied;
        // T7 (owner 2026-12-13): the plan code is auto-generated from the
        // name — request.Code is ignored (kept in the contract only for
        // backward compatibility). Collisions take the next -2, -3, …
        // suffix automatically; the operator never sees a duplicate-code
        // error for an ordinary same-name plan. A concurrent create can
        // still win the unique index between allocation and save, so a
        // unique violation retries with a freshly allocated suffix,
        // bounded — only exhausting every attempt answers plan_duplicate.
        var baseCode = SlugifyPlanName(request.Name);
        for (var attempt = 0; ; attempt++)
        {
            var code = await AllocatePlanCodeAsync(baseCode, ct);
            var plan = new SubscriptionPlan
            {
                Id = Guid.NewGuid(), Code = code, Name = request.Name.Trim(), Description = CleanDescription(request.Description),
                Visibility = request.Visibility, Status = PlanStatus.Draft,
                DisplayOrder = request.DisplayOrder, Recommended = request.Recommended,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            var version = CreateVersion(plan.Id, 1, request.Name, request.Description, request.MonthlyPrice,
                request.AnnualPrice, request.Currency, request.TrialDays, request.GracePeriodDays,
                request.CommissionRatePercent);
            var error = await AddEntitlementsAsync(version, request.Entitlements, ct);
            if (error is not null) return Fail<PlanDto>("subscription.invalid_entitlement", error);
            plan.Versions.Add(version);
            _db.Plans.Add(plan);
            await AddAuditAsync(null, "plan.created", "plan", plan.Id, null, ct);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
                if (attempt + 1 >= MaxPlanCodeAttempts)
                    return Fail<PlanDto>("subscription.plan_duplicate", "That plan code is already in use.", 409);
                continue;
            }
            return SubscriptionResult<PlanDto>.Success(await ToPlanDtoAsync(plan, ct, includeDraft: true));
        }
    }

    // Bounded unique-violation retries for plan-code allocation (T7): each
    // retry re-reads the taken codes, so it only exhausts under sustained
    // concurrent same-name creation.
    private const int MaxPlanCodeAttempts = 5;
    private const int MaxPlanCodeLength = 80; // SUB_Plans.Code column
    private const string FallbackPlanCode = "PLAN";

    // Upper-case kebab slug of the plan name, matching the UPPER style of
    // existing stored codes: accents fold to their base letter, every run
    // of non-alphanumerics collapses to one '-', edge dashes drop, and the
    // result fits the 80-char column. A name with no Latin letters/digits
    // at all (punctuation-only, Urdu-only, …) falls back to PLAN, whose
    // collisions then suffix like any other base.
    private static string SlugifyPlanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return FallbackPlanCode;
        var slug = new StringBuilder();
        var pendingDash = false;
        foreach (var ch in name.Trim().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue; // accent of the preceding letter
            var upper = char.ToUpperInvariant(ch);
            if (upper is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                if (pendingDash && slug.Length > 0) slug.Append('-');
                pendingDash = false;
                slug.Append(upper);
            }
            else pendingDash = true;
        }
        if (slug.Length == 0) return FallbackPlanCode;
        var code = slug.ToString();
        if (code.Length > MaxPlanCodeLength) code = code[..MaxPlanCodeLength].TrimEnd('-');
        return code.Length == 0 ? FallbackPlanCode : code;
    }

    // First free code in base, base-2, base-3, … against the stored codes
    // (compared upper-case: generated codes are UPPER, legacy rows were
    // upper-cased on create, but a hand-seeded lower-case row must still
    // block its upper-case twin). One prefix read covers every candidate:
    // suffixing a full-length base shortens the stem, so the prefix is
    // capped well inside the shortest possible stem.
    private async Task<string> AllocatePlanCodeAsync(string baseCode, CancellationToken ct)
    {
        var prefix = baseCode[..Math.Min(baseCode.Length, 64)];
        var taken = (await _db.Plans.AsNoTracking()
                .Where(x => x.Code.ToUpper().StartsWith(prefix))
                .Select(x => x.Code).ToListAsync(ct))
            .Select(x => x.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(baseCode)) return baseCode;
        for (var n = 2; ; n++)
        {
            var suffix = $"-{n}";
            var stem = baseCode[..Math.Min(baseCode.Length, MaxPlanCodeLength - suffix.Length)].TrimEnd('-');
            var candidate = stem + suffix;
            if (!taken.Contains(candidate)) return candidate;
        }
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
        // BILL-03 SoD (draft-base rule, BILL-02 §3.4): compare against
        // the value stored on THIS draft, never the published version.
        // Absent keeps the stored rate (a client that does not send
        // the field — the existing FE wizard — neither clears it nor
        // trips this gate); resubmitting the stored value (whole-form
        // resave of a rate a commission-key holder set) likewise needs
        // subscriptions only. Any stated difference — set, change, or
        // explicit-null clear — additionally requires
        // platform.commission.manage.
        var storedRate = draft.CommissionRatePercent;
        var submittedRate = request.CommissionRatePercent.IsPresent
            ? request.CommissionRatePercent.Value
            : storedRate;
        if (submittedRate != storedRate
            && await GuardPlatformAsync<PlanDto>(SubscriptionPermissionNames.PlatformCommissionManage, ct) is { } commissionDenied)
            return commissionDenied;

        plan.Name = request.Name.Trim(); plan.Description = CleanDescription(request.Description);
        plan.Visibility = request.Visibility;
        plan.DisplayOrder = request.DisplayOrder; plan.Recommended = request.Recommended;
        draft.Name = plan.Name; draft.Description = plan.Description; draft.MonthlyPrice = request.MonthlyPrice;
        draft.AnnualPrice = request.AnnualPrice; draft.Currency = NormalizeCurrency(request.Currency);
        draft.TrialDays = request.TrialDays; draft.GracePeriodDays = request.GracePeriodDays;
        draft.CommissionRatePercent = submittedRate;
        draft.ConcurrencyStamp = Guid.NewGuid();
        var error = await ReplaceDraftEntitlementsAsync(draft, request.Entitlements, ct);
        if (error is not null) return Fail<PlanDto>("subscription.invalid_entitlement", error);
        // A draft rate change is a money fact: the draft_updated audit
        // row carries before/after in its reason (the publish audit's
        // shape). An unchanged or absent rate leaves the reason null,
        // exactly as before BILL-03 — no history spam on price saves.
        await AddAuditAsync(null, "plan.draft_updated", "plan", plan.Id,
            submittedRate != storedRate
                ? $"Commission rate changed from {CommissionRateText(storedRate)} to {CommissionRateText(submittedRate)}."
                : null, ct);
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
        // BILL-03: the next draft copies the commission rate — it must
        // never silently lose it (that copied value is also the SoD
        // base for the first draft save, §3.4).
        var draft = CreateVersion(plan.Id, source.VersionNumber + 1, source.Name, source.Description,
            source.MonthlyPrice, source.AnnualPrice, source.Currency, source.TrialDays, source.GracePeriodDays,
            source.CommissionRatePercent);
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
        // T6-02/T6-05: save-time validation now refuses non-registry keys,
        // legacy wrong-kind rows and fractional counts, but a draft written
        // before that (or copied by CreateNextDraft) must not publish them
        // either — publishing is where an inert entitlement starts being sold.
        foreach (var entitlement in draft.Entitlements)
        {
            var invalid = ValidateEntitlementValue(
                new EntitlementInput(entitlement.FeatureKey, entitlement.BooleanValue,
                    entitlement.NumericValue, entitlement.Unlimited), entitlement.Feature);
            if (invalid is not null) return Fail<PlanDto>("subscription.invalid_entitlement", invalid, 409);
        }
        // B2: a version missing an active mandatory feature cannot publish —
        // the backend enforcement behind the plan designer's mandatory rule.
        var missingMandatory = await MissingMandatoryKeysAsync(draft.Entitlements, ct);
        if (missingMandatory.Count > 0)
            return Fail<PlanDto>("subscription.mandatory_feature_missing", MandatoryMissingMessage(missingMandatory), 409);
        // J-07 publish completeness (H-01): every registry key must carry
        // an explicit value on the version being sold — absent means
        // fail-closed for buyers, which reads as breakage, not as a plan
        // boundary. The refusal names each missing key by plain name and
        // key. Explicit off/0 is a complete answer. There is no
        // acknowledgement bypass (fix cycle 1): J-07 granted none, so a
        // partial plan cannot publish, private arrangements included.
        var presentKeys = draft.Entitlements.Select(x => x.FeatureKey).ToHashSet(StringComparer.Ordinal);
        var missingKeys = KnownEntitlementKeys.All.Where(k => !presentKeys.Contains(k.Key)).ToList();
        if (missingKeys.Count > 0)
            return Fail<PlanDto>("subscription.plan_incomplete",
                "This plan cannot be published yet because these plan settings have no value: "
                + string.Join(", ", missingKeys.Select(k => $"{k.Name} ({k.Key})"))
                + ". Set each one — on, off, a number, or unlimited — then publish. "
                + "A setting left unset is refused for every shop on this plan.", 409);
        var effective = request.EffectiveAtUtc.Kind == DateTimeKind.Utc ? request.EffectiveAtUtc : request.EffectiveAtUtc.ToUniversalTime();
        if (effective < UtcNow.AddMinutes(-1)) return Fail<PlanDto>("subscription.validation", "Effective date cannot be in the past.");
        draft.Status = PlanStatus.Published; draft.PublishedAtUtc = UtcNow; draft.EffectiveAtUtc = effective;
        draft.PublishedBy = ActorId; draft.ConcurrencyStamp = Guid.NewGuid();
        if (plan.Status != PlanStatus.Inactive) plan.Status = PlanStatus.Published;
        // Publish needs subscriptions only whatever the draft rate
        // (it could only have entered the draft through a both-keys
        // save or the copy rule); the audit row still records the
        // published rate value (BILL-02 §3.4).
        await AddAuditAsync(null, "plan.version_published", "plan-version", draft.Id,
            draft.CommissionRatePercent is not null
                ? $"Commission rate {CommissionRateText(draft.CommissionRatePercent)}."
                : "No plan commission rate (shops inherit the platform default).", ct);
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
        // D-175: the current default plan cannot be paused or
        // archived out from under new signups — that would strand
        // every new shop in setup-pending. Change the default
        // first, as a deliberate act; it never silently re-points.
        if (await IsCurrentDefaultPlanAsync(planId, ct))
            return Fail<PlanDto>("subscription.default_plan_in_use",
                $"\"{plan.Name}\" is the default plan for new shops, so it cannot be "
                + (status == PlanStatus.Archived ? "archived" : "paused")
                + " yet. Choose a different default plan first, then "
                + (status == PlanStatus.Archived ? "archive" : "pause") + " this one.", 409);
        // D-175 fix cycle 1 (P1-2): a plan that is the TARGET of a
        // pending plan change cannot be paused or archived either —
        // mirror of the default guard above. Archiving an upgrade
        // target stranded a verified payment (invoice Paid, change
        // never applies, restriction forever, cancel refused as
        // paid); archiving a scheduled-downgrade target stranded
        // the renewal the same way. The pending changes must apply
        // or be cancelled first, as a deliberate act.
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var versionIds = plan.Versions.Select(v => v.Id).ToList();
        if (versionIds.Count > 0 && await _db.Subscriptions.IgnoreQueryFilters().AnyAsync(x =>
                x.PendingPlanVersionId != null && versionIds.Contains(x.PendingPlanVersionId.Value)
                && (x.Status == SubscriptionStatus.Pending || x.Status == SubscriptionStatus.Trialing
                    || x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.PastDue
                    || x.Status == SubscriptionStatus.Suspended), ct))
            return Fail<PlanDto>("subscription.plan_pending_change_target",
                $"\"{plan.Name}\" cannot be "
                + (status == PlanStatus.Archived ? "archived" : "paused")
                + " yet: a shop is waiting to move to this plan "
                + "(an upgrade awaiting payment, or a change scheduled for renewal). "
                + "Let that plan change take effect or be cancelled first, then "
                + (status == PlanStatus.Archived ? "archive" : "pause") + " this plan.", 409);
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
        // Registry truth (T6-01, owner 2026-12-13): only keys the
        // application reads can be created. A known key created with the
        // wrong kind would never grant what its name promises — hard
        // refuse. An unknown/custom key is refused unconditionally (the
        // former acknowledgeUnknownKey path is gone; the field is ignored):
        // it would enforce nothing yet could be put on plans, made
        // mandatory and sold on pricing. Legacy custom rows stay deletable
        // via DeleteFeatureAsync, they just cannot be created or sold.
        if (KnownEntitlementKeys.TryGet(key, out var known))
        {
            if (known.Type != input.Type)
                return Fail<FeatureDto>("subscription.feature_kind_mismatch",
                    $"Feature '{key}' is read by the application as a {known.Type} feature ({known.Purpose}) Create it as {known.Type}, not {input.Type}.", 409);
        }
        else
        {
            return Fail<FeatureDto>("subscription.feature_key_unknown",
                $"Feature key '{key}' is not a key the application reads, so it would change nothing for customers and cannot be created. Pick one of the known keys instead.", 400);
        }
        // D-175: kitchen.display is Mandatory=false by ruling —
        // mandatory would force the board on in every plan and
        // forbid override-off, destroying the packaging (Basic
        // excludes the board).
        if (key == KnownEntitlementKeys.KitchenDisplay && input.Mandatory)
            return Fail<FeatureDto>("subscription.feature_mandatory_not_allowed",
                "Kitchen board cannot be a mandatory feature: plans must be able to leave it out. Create it without mandatory.", 409);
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
        {
            // OB-10: the public list must never show a price-less,
            // unbuyable plan — a plan whose only published version takes
            // effect in the future has no effective version to buy yet,
            // so it stays off the public list until that date (the
            // platform list still shows it with its future version).
            var now = UtcNow;
            query = query.Where(x => x.Status == PlanStatus.Published
                && x.Visibility == PlanVisibility.Public
                && x.Versions.Any(v => v.Status == PlanStatus.Published
                    && v.EffectiveAtUtc <= now));
        }
        if (NormalizeSearch(search) is { } term)
            query = query.Where(x => x.Code.ToLower().Contains(term) || x.Name.ToLower().Contains(term));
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
            .Select(x => new { x.Key, x.Name, x.Unit, x.Type, x.PubliclyDisplayed }).ToListAsync(ct);
        var featureDisplay = catalogue.ToDictionary(x => x.Key,
            x => (x.Name, x.Unit, x.Type), StringComparer.Ordinal);
        if (!includePrivate)
            // T6-03: public pricing must never sell a legacy custom key
            // with a tick — only registry keys the application enforces
            // may appear, however the row was created.
            publicKeys = catalogue.Where(x => x.PubliclyDisplayed && KnownEntitlementKeys.IsKnown(x.Key))
                .Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        // Map synchronously from the included collections: firing per-plan queries via Task.WhenAll
        // on one scoped DbContext is both an N+1 and an EF Core concurrency violation (PERF-01).
        return Page(rows.Select(x => ToPlanDto(x, includePrivate ? null : UtcNow, includePrivate, publicKeys, featureDisplay)).ToList(), page, pageSize, total);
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

    // J-07 (H-01): pinned-version counts. Platform-guarded; counts only,
    // never tenant rows, so no cross-tenant detail can leak through it.
    // Every published version appears (zero counts included) so the
    // admin sees the full pin landscape, newest first.
    public async Task<SubscriptionResult<IReadOnlyList<PlanPinnedVersionCountDto>>> ListPlanPinnedCountsAsync(
        Guid planId, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<IReadOnlyList<PlanPinnedVersionCountDto>>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (!await _db.Plans.AnyAsync(x => x.Id == planId, ct))
            return Fail<IReadOnlyList<PlanPinnedVersionCountDto>>("subscription.not_found", "Plan was not found.", 404);
        var versions = await _db.PlanVersions.AsNoTracking()
            .Where(x => x.PlanId == planId && x.Status == PlanStatus.Published)
            .OrderByDescending(x => x.VersionNumber)
            .Select(x => new { x.Id, x.VersionNumber, x.Status, x.EffectiveAtUtc })
            .ToListAsync(ct);
        // Platform/system operation: cross-tenant by design
        // (permission-guarded, counts only).
        var counts = await CurrentSubscriptions().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PlanId == planId)
            .GroupBy(x => x.PlanVersionId)
            .Select(g => new { PlanVersionId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PlanVersionId, x => x.Count, ct);
        var now = UtcNow;
        var currentEffectiveId = versions
            .Where(v => v.EffectiveAtUtc <= now)
            .OrderByDescending(v => v.VersionNumber)
            .Select(v => (Guid?)v.Id).FirstOrDefault();
        IReadOnlyList<PlanPinnedVersionCountDto> rows = versions.Select(v =>
            new PlanPinnedVersionCountDto(planId, v.Id, v.VersionNumber, v.Status,
                v.EffectiveAtUtc, v.Id == currentEffectiveId,
                counts.GetValueOrDefault(v.Id))).ToArray();
        return SubscriptionResult<IReadOnlyList<PlanPinnedVersionCountDto>>.Success(rows);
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
        decimal monthly, decimal annual, string currency, int trialDays, int graceDays,
        decimal? commissionRatePercent = null)
        => new() { Id = Guid.NewGuid(), PlanId = planId, VersionNumber = number, Name = name.Trim(),
            Description = CleanDescription(description), MonthlyPrice = monthly, AnnualPrice = annual,
            Currency = NormalizeCurrency(currency), TrialDays = trialDays, GracePeriodDays = graceDays,
            CommissionRatePercent = commissionRatePercent,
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

    // The one entitlement-value rule for plan drafts, publish and tenant
    // overrides (ValidateOverridesAsync funnels here too). T6-02: the key
    // must be in the registry and the stored kind must match it — a legacy
    // custom row or wrong-kind row can no longer be put on a plan or
    // override, where it would grant nothing while looking sold. T6-05:
    // every registry Numeric key is a count (branches, employees), so its
    // value must be a whole number — pricing and enforcement then agree.
    private string? ValidateEntitlementValue(EntitlementInput input, SubscriptionFeature feature)
    {
        if (!Enum.IsDefined(feature.Type)) return $"Feature '{feature.Key}' has an invalid type.";
        if (!KnownEntitlementKeys.TryGet(feature.Key, out var known))
            return $"Feature '{feature.Key}' is not a key the application reads, so it cannot be put on a plan or override. Remove it; only known keys can be sold.";
        if (known.Type != feature.Type)
            return $"Feature '{feature.Key}' is stored as {feature.Type} but the application reads it as {known.Type}, so it can never take effect. Remove it from every plan, delete it, and recreate it as {known.Type}.";
        if (feature.Type == EntitlementType.Boolean && (input.BooleanValue is null || input.NumericValue is not null || input.Unlimited))
            return $"Boolean feature '{feature.Key}' requires only a Boolean value.";
        if (feature.Type == EntitlementType.Numeric && (input.BooleanValue is not null || input.Unlimited && !feature.UnlimitedAllowed
            || !input.Unlimited && input.NumericValue is null or < 0 || input.NumericValue > _options.MaxEntitlementValue))
            return $"Numeric feature '{feature.Key}' requires a non-negative value or an allowed explicit unlimited value.";
        if (input.NumericValue is { } numeric && decimal.Truncate(numeric) != numeric)
            return $"Numeric feature '{feature.Key}' is a count and must be a whole number (for example 2, not 2.5), or unlimited where allowed.";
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
        HashSet<string>? publiclyDisplayedKeys = null,
        IReadOnlyDictionary<string, (string Name, string? Unit, EntitlementType Type)>? featureDisplay = null)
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
                .Select(x => StampEntitlementDisplay(
                    new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan),
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var f) ? f.Name : x.Feature?.Name,
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var fu) ? fu.Unit : x.Feature?.Unit,
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var ft) ? ft.Type : x.Feature?.Type)).ToArray();
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft, featureDisplay) : null,
            version?.EffectiveAtUtc,
            // BILL-03 (D8): from the same projected version as price —
            // published-effective on the anonymous catalogue, so draft
            // and scheduled rates never leak (T70).
            version?.CommissionRatePercent);
    }

    private async Task<PlanDto> ToPlanDtoAsync(SubscriptionPlan plan, CancellationToken ct, bool includeDraft = false)
    {
        var version = plan.Versions.Where(x => x.Status == PlanStatus.Published)
            .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        var draft = plan.Versions.SingleOrDefault(x => x.Status == PlanStatus.Draft);
        IReadOnlyList<EntitlementInput> entitlements = version is null
            ? Array.Empty<EntitlementInput>() : await ReadEntitlementsAsync(version.Id, ct: ct);
        var draftDisplay = draft is null ? null : await _db.Features.AsNoTracking()
            .Where(x => draft.Entitlements.Select(e => e.FeatureKey).Contains(x.Key))
            .ToDictionaryAsync(x => x.Key, x => (x.Name, x.Unit, x.Type), StringComparer.Ordinal, ct);
        return new PlanDto(plan.Id, plan.Code, plan.Name, plan.Description, plan.Visibility,
            plan.Status, plan.DisplayOrder, plan.Recommended, version?.Id, version?.VersionNumber,
            version?.MonthlyPrice, version?.AnnualPrice, version?.Currency, version?.TrialDays, version?.GracePeriodDays,
            entitlements, includeDraft && draft is not null ? ToPlanVersionDto(draft, draftDisplay) : null,
            version?.EffectiveAtUtc, version?.CommissionRatePercent);
    }

    private static PlanVersionDto ToPlanVersionDto(SubscriptionPlanVersion version,
        IReadOnlyDictionary<string, (string Name, string? Unit, EntitlementType Type)>? featureDisplay = null)
        => new(version.Id, version.VersionNumber, version.Name, version.Status, version.MonthlyPrice,
            version.AnnualPrice, version.Currency, version.TrialDays, version.GracePeriodDays,
            version.EffectiveAtUtc, version.Entitlements.OrderBy(x => x.FeatureKey)
                .Select(x => StampEntitlementDisplay(
                    new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan),
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var f) ? f.Name : x.Feature?.Name,
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var fu) ? fu.Unit : x.Feature?.Unit,
                    featureDisplay is not null && featureDisplay.TryGetValue(x.FeatureKey, out var ft) ? ft.Type : x.Feature?.Type)).ToArray(),
            version.CommissionRatePercent);

    private static FeatureDto ToFeatureDto(SubscriptionFeature feature)
        => new(feature.Key, feature.Name, feature.Description, feature.Type, feature.Unit, feature.PubliclyDisplayed, feature.UnlimitedAllowed, feature.Active, feature.Mandatory,
            IsKnownKey: KnownEntitlementKeys.IsKnown(feature.Key));

    // Audit wording for a plan commission rate value (BILL-03): the
    // percent as entered, or the plain no-rate state. Null is inherit,
    // never rendered as 0%.
    private static string CommissionRateText(decimal? rate)
        => rate is { } value
            ? value.ToString("0.####", CultureInfo.InvariantCulture) + "%"
            : "no rate";

    private static string? CleanDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        return clean;
    }
}
