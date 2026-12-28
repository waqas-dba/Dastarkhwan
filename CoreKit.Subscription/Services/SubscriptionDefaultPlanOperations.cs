using System.Globalization;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

/// <summary>
/// D-175: platform default plan + auto-assignment. The platform
/// admin selects ONE default plan VERSION; every new shop is
/// assigned it at business creation (the merchant never chooses a
/// plan — D-146F's merchant-selection leg is reversed, its
/// no-auto-trial and no-plan-no-operations legs stand). The config
/// references the specific version (owner extension 2026-12-28):
/// assignment re-checks that version's eligibility fresh and pins
/// the new subscription to exactly that version — a newer
/// published version never silently becomes the default; the card
/// flags when the configured version is no longer current and the
/// admin re-points deliberately. Monthly catalogue price, trial forced
/// to 0. Auto-assignment is not payment: free lands Active, paid
/// lands Pending with the initial invoice and the period clock
/// running from assignment. Missing/ineligible default assigns
/// NOTHING — no fallback to Recommended/cheapest/last-used — the
/// shop shell exists, operations fail closed, the failure is
/// audited and platform-visible, and a retry heals after the
/// platform fixes the default. Existing shops are never touched:
/// a current subscription always wins, and changing the default
/// affects future signups only.
/// </summary>
public sealed partial class SubscriptionService : IDefaultPlanAssignmentService
{
    internal const string DefaultChangedOperation = "subscription.default_changed";
    internal const string DefaultAssignedOperation = "subscription.default_assigned";
    internal const string DefaultAssignmentFailedOperation = "subscription.default_assignment_failed";

    private const string SetupPendingMessage =
        "Your shop is created. We are finishing its plan setup — if this does not clear soon, please contact support.";

    // ------------------------------------------------------------------
    // Platform card: GET / PUT /platform/subscription/default-plan
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<DefaultPlanSettingsDto>> GetDefaultPlanAsync(
        CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<DefaultPlanSettingsDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        return SubscriptionResult<DefaultPlanSettingsDto>.Success(
            await BuildDefaultPlanSettingsAsync(ct));
    }

    public async Task<SubscriptionResult<DefaultPlanSettingsDto>> SetDefaultPlanAsync(
        SetDefaultPlanRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<DefaultPlanSettingsDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null || request.PlanId == Guid.Empty || request.VersionId == Guid.Empty)
            return Fail<DefaultPlanSettingsDto>("subscription.validation",
                "Choose the plan version new shops should start on.");
        var reason = CleanReason(request.Reason);
        if (reason is null)
            return Fail<DefaultPlanSettingsDto>("subscription.validation",
                "A reason is required when changing the default plan. It is kept in the change history.");
        // Eligibility is judged at set time AND re-checked at every
        // assignment: refusing to save an ineligible default is the
        // first line of defence, assignment-time re-check is the
        // second (eligibility can rot after saving).
        var evaluation = await EvaluateDefaultEligibilityAsync(request.PlanId, request.VersionId, ct);
        if (evaluation.Plan is null)
            return Fail<DefaultPlanSettingsDto>("subscription.not_found", "Plan was not found.", 404);
        if (evaluation.Version is null && evaluation.Issues.Count == 0)
            return Fail<DefaultPlanSettingsDto>("subscription.not_found", "Plan version was not found.", 404);
        if (evaluation.Issues.Count > 0)
            return Fail<DefaultPlanSettingsDto>("subscription.default_plan_ineligible",
                $"\"{evaluation.Plan.Name}\" cannot be the default plan yet: "
                + string.Join(" ", evaluation.Issues), 409);

        // Platform/system operation: the config row has no tenant leg
        // (query filter matches nothing; RLS platform/system only),
        // and this path sits behind platform.subscriptions.manage.
        var config = await _db.DefaultPlans.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        var expectedToken = ParseConcurrencyToken(request.ConcurrencyToken);
        if (config is null)
        {
            if (expectedToken is not null)
                return DefaultPlanConflict<DefaultPlanSettingsDto>();
        }
        else if (expectedToken != config.ConcurrencyStamp)
        {
            return DefaultPlanConflict<DefaultPlanSettingsDto>();
        }

        if (config is not null && config.PlanId == request.PlanId && config.PlanVersionId == request.VersionId)
        {
            // Already the default: a truthful no-op, no history spam.
            return SubscriptionResult<DefaultPlanSettingsDto>.Success(
                await BuildDefaultPlanSettingsAsync(ct));
        }

        var oldPlan = config is null ? null
            : await _db.Plans.AsNoTracking().FirstOrDefaultAsync(x => x.Id == config.PlanId, ct);
        var oldVersion = config is null ? null
            : await _db.PlanVersions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == config.PlanVersionId, ct);
        if (config is null)
        {
            config = new SubscriptionDefaultPlan { Id = 1 };
            _db.DefaultPlans.Add(config);
        }
        config.PlanId = request.PlanId;
        config.PlanVersionId = request.VersionId;
        config.ChangedBy = ActorId;
        config.ChangedAtUtc = UtcNow;
        config.Reason = reason;
        config.ConcurrencyStamp = Guid.NewGuid();
        _db.DefaultPlanChanges.Add(new SubscriptionDefaultPlanChange
        {
            Id = Guid.NewGuid(),
            OldPlanId = oldPlan?.Id,
            OldPlanName = oldPlan?.Name,
            OldPlanVersionId = oldVersion?.Id,
            OldVersionNumber = oldVersion?.VersionNumber,
            NewPlanId = evaluation.Plan.Id,
            NewPlanName = evaluation.Plan.Name,
            NewPlanVersionId = evaluation.Version!.Id,
            NewVersionNumber = evaluation.Version.VersionNumber,
            ActorId = ActorId,
            Reason = reason,
            ChangedAtUtc = UtcNow,
        });
        await AddAuditAsync(null, DefaultChangedOperation, "default-plan", evaluation.Plan.Id,
            $"Default plan for new shops changed from "
            + $"{(oldPlan is null ? "(none set)" : $"\"{oldPlan.Name}\" version {oldVersion?.VersionNumber}")} "
            + $"to \"{evaluation.Plan.Name}\" version {evaluation.Version!.VersionNumber}. {reason}", ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return DefaultPlanConflict<DefaultPlanSettingsDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Two admins setting the first default at once: the
            // singleton primary key is the arbiter.
            _db.ChangeTracker.Clear();
            return DefaultPlanConflict<DefaultPlanSettingsDto>();
        }
        return SubscriptionResult<DefaultPlanSettingsDto>.Success(
            await BuildDefaultPlanSettingsAsync(ct));
    }

    private SubscriptionResult<T> DefaultPlanConflict<T>()
        => Fail<T>("subscription.concurrency_conflict",
            "The default plan was changed by someone else just now. Reload this page to see the current default before changing it.", 409);

    private static Guid? ParseConcurrencyToken(string? token)
        => Guid.TryParse(token, out var parsed) && parsed != Guid.Empty ? parsed : null;

    private async Task<DefaultPlanSettingsDto> BuildDefaultPlanSettingsAsync(CancellationToken ct)
    {
        // Fresh read, never cached: a cached default that keeps
        // assigning a just-paused plan is the failure this avoids.
        // Platform/system operation: no tenant leg on these tables.
        var config = await _db.DefaultPlans.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        DefaultPlanCurrentDto? current = null;
        if (config is not null)
        {
            var evaluation = await EvaluateDefaultEligibilityAsync(
                config.PlanId, config.PlanVersionId, ct);
            var plan = evaluation.Plan;
            var version = evaluation.Version;
            var latest = plan is null ? null : LatestPublishedVersion(plan);
            current = new DefaultPlanCurrentDto(
                config.PlanId,
                plan?.Name ?? "(deleted plan)",
                version?.Id ?? config.PlanVersionId, version?.VersionNumber,
                version?.MonthlyPrice, version?.Currency,
                BillingCycle.Monthly,
                plan?.Visibility == PlanVisibility.Private,
                evaluation.Issues.Count == 0,
                evaluation.Issues,
                ChangedByName: null,
                config.ChangedAtUtc, config.Reason,
                config.ConcurrencyStamp.ToString(),
                version?.CommissionRatePercent,
                config.ChangedBy,
                IsCurrentVersion: latest is not null && version is not null
                    && latest.Id == version.Id,
                LatestVersionId: latest?.Id,
                LatestVersionNumber: latest?.VersionNumber,
                IsCurrentPublishedVersion: latest is not null && version is not null
                    && latest.Id == version.Id,
                CurrentPublishedVersionId: latest?.Id,
                CurrentPublishedVersionNumber: latest?.VersionNumber);
        }

        // Eligible entries are VERSIONS: every published, effective,
        // complete version of a published plan may be pinned as the
        // default, newest first within its plan.
        var plans = await _db.Plans.AsNoTracking()
            .Include(x => x.Versions)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name)
            .ToListAsync(ct);
        var eligible = new List<DefaultPlanOptionDto>();
        foreach (var plan in plans)
        {
            var latest = LatestPublishedVersion(plan);
            foreach (var candidate in plan.Versions
                         .Where(v => v.Status == PlanStatus.Published
                             && v.EffectiveAtUtc <= UtcNow)
                         .OrderByDescending(v => v.VersionNumber))
            {
                var evaluation = await EvaluateDefaultEligibilityAsync(
                    plan.Id, candidate.Id, ct);
                if (evaluation.Issues.Count == 0 && evaluation.Version is not null)
                {
                    eligible.Add(new DefaultPlanOptionDto(
                        plan.Id, plan.Name,
                        evaluation.Version.Id, evaluation.Version.VersionNumber,
                        evaluation.Version.MonthlyPrice, evaluation.Version.Currency,
                        BillingCycle.Monthly,
                        plan.Visibility == PlanVisibility.Private,
                        evaluation.Version.CommissionRatePercent,
                        await FormatDefaultPlanFeaturesAsync(evaluation.Version, ct),
                        IsCurrentVersion: latest is not null
                            && latest.Id == candidate.Id,
                        IsCurrentPublishedVersion: latest is not null
                            && latest.Id == candidate.Id));
                }
            }
        }

        // Platform/system operation: structured history, newest first.
        var history = await _db.DefaultPlanChanges.IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(x => x.ChangedAtUtc).ThenByDescending(x => x.Id)
            .Take(50)
            .Select(x => new DefaultPlanHistoryDto(
                x.OldPlanName, x.NewPlanName, null, x.Reason, x.ChangedAtUtc, x.ActorId,
                x.OldVersionNumber, x.NewVersionNumber))
            .ToListAsync(ct);

        return new DefaultPlanSettingsDto(current, eligible, history,
            await BuildDefaultPlanAttentionAsync(ct));
    }

    private async Task<DefaultPlanAttentionDto> BuildDefaultPlanAttentionAsync(CancellationToken ct)
    {
        // Platform/system operation: assignment failures are platform
        // audit rows (tenant-scoped to the shop that failed).
        var failureRows = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == DefaultAssignmentFailedOperation && x.TenantId != null)
            .OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id)
            .Take(200)
            .Select(x => new { TenantId = x.TenantId!.Value, x.Reason, x.OccurredAtUtc })
            .ToListAsync(ct);
        var latestByTenant = failureRows
            .GroupBy(x => x.TenantId)
            .Select(g => g.First())
            .ToList();
        // Platform/system operation: cross-tenant current-subscription
        // set, explicit ids only.
        var currentTenantIds = (await CurrentSubscriptions().IgnoreQueryFilters().AsNoTracking()
                .Select(x => x.TenantId).Distinct().ToListAsync(ct))
            .ToHashSet();
        var failures = latestByTenant
            .Where(x => !currentTenantIds.Contains(x.TenantId))
            .OrderByDescending(x => x.OccurredAtUtc)
            .Take(20)
            .Select(x => new DefaultAssignmentFailureDto(
                x.TenantId, null, x.Reason ?? "Default assignment failed.", x.OccurredAtUtc))
            .ToList();

        int planLess;
        if (_tenantLookup is not null)
        {
            var allTenantIds = await _tenantLookup.ListAllTenantIdsAsync(ct);
            planLess = allTenantIds.Count(id => !currentTenantIds.Contains(id));
        }
        else
        {
            // No tenant directory wired (hand-built compositions):
            // the audited unresolved failures are the honest floor.
            planLess = latestByTenant.Count(x => !currentTenantIds.Contains(x.TenantId));
        }
        return new DefaultPlanAttentionDto(failures, planLess);
    }

    private async Task<IReadOnlyList<DefaultPlanFeatureDto>> FormatDefaultPlanFeaturesAsync(
        SubscriptionPlanVersion version, CancellationToken ct)
    {
        var catalogue = await _db.Features.AsNoTracking()
            .ToDictionaryAsync(x => x.Key, StringComparer.Ordinal, ct);
        var byKey = version.Entitlements.ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        var features = new List<DefaultPlanFeatureDto>();
        foreach (var known in KnownEntitlementKeys.All)
        {
            if (!byKey.TryGetValue(known.Key, out var row)) continue;
            var name = catalogue.TryGetValue(known.Key, out var feature)
                && !string.IsNullOrWhiteSpace(feature.Name)
                && !string.Equals(feature.Name.Trim(), known.Key, StringComparison.OrdinalIgnoreCase)
                ? feature.Name.Trim() : known.Name;
            var value = known.Type == EntitlementType.Boolean
                ? row.BooleanValue == true ? "On" : "Off"
                : row.Unlimited
                    ? "Unlimited"
                    : (row.NumericValue ?? 0m).ToString("0.##", CultureInfo.InvariantCulture);
            features.Add(new DefaultPlanFeatureDto(known.Key, name, value));
        }
        return features;
    }

    // ------------------------------------------------------------------
    // Eligibility: one rule for set-time, assignment-time and the
    // launch-readiness check, so the three can never drift.
    // ------------------------------------------------------------------

    private sealed record DefaultEligibility(
        SubscriptionPlan? Plan, SubscriptionPlanVersion? Version, List<string> Issues);

    private SubscriptionPlanVersion? LatestPublishedVersion(SubscriptionPlan plan)
        => plan.Versions
            .Where(v => v.Status == PlanStatus.Published && v.EffectiveAtUtc <= UtcNow)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefault();

    /// <summary>Eligibility of ONE specific version as the default:
    /// plan published, version published and already effective,
    /// explicit value for every registry key, mandatory features
    /// satisfied. The configured version is judged as itself — a
    /// newer version publishing never changes the verdict.</summary>
    private async Task<DefaultEligibility> EvaluateDefaultEligibilityAsync(
        Guid planId, Guid versionId, CancellationToken ct)
    {
        var issues = new List<string>();
        var plan = await _db.Plans.AsNoTracking()
            .Include(x => x.Versions).ThenInclude(x => x.Entitlements).ThenInclude(x => x.Feature)
            .FirstOrDefaultAsync(x => x.Id == planId, ct);
        if (plan is null)
            return new DefaultEligibility(null, null,
                new List<string> { "The plan no longer exists." });
        if (plan.Status != PlanStatus.Published)
            issues.Add(plan.Status switch
            {
                PlanStatus.Inactive =>
                    "This plan is paused, so new shops cannot start on it. Resume it or choose another default.",
                PlanStatus.Archived =>
                    "This plan is archived, so new shops cannot start on it. Choose another default.",
                _ => "This plan is not published yet, so new shops cannot start on it.",
            });
        // The configured version itself, resolved even for a paused
        // plan so the card can show the facts; eligibility still
        // refuses above.
        var version = plan.Versions.FirstOrDefault(v => v.Id == versionId);
        if (version is null)
        {
            issues.Add("This plan version no longer exists on the plan. Choose another default.");
            return new DefaultEligibility(plan, null, issues);
        }
        if (version.Status != PlanStatus.Published)
            issues.Add("This plan version is not published, so new shops cannot start on it.");
        else if (version.EffectiveAtUtc > UtcNow)
            issues.Add("This plan version is not in effect yet. Choose a version whose start date has arrived.");
        // Completeness: an explicit value for EVERY registry key
        // (14 since D-175; explicit off/0 is complete, a missing or
        // valueless row is not). A version published before a key
        // existed is therefore ineligible as a default until a
        // complete version is published — new shops must never be
        // assigned a plan that silently refuses a feature.
        var byKey = version.Entitlements.ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        var incomplete = new List<string>();
        foreach (var known in KnownEntitlementKeys.All)
        {
            if (!byKey.TryGetValue(known.Key, out var row) || !HasExplicitValue(row, known.Type))
                incomplete.Add($"{known.Name} ({known.Key})");
            else if (!row.Feature.Active)
                issues.Add($"{known.Name} ({known.Key}) is switched off in the feature list, so it would not work for new shops.");
            else if (row.Feature.Type != known.Type)
                issues.Add($"{known.Name} ({known.Key}) is stored as the wrong kind of setting and would not work for new shops.");
        }
        if (incomplete.Count > 0)
            issues.Add("These plan settings have no value yet: "
                + string.Join(", ", incomplete)
                + ". Set each one — on, off, a number, or unlimited — and publish, then choose this plan.");
        var missingMandatory = await MissingMandatoryKeysAsync(version.Entitlements, ct);
        if (missingMandatory.Count > 0)
            issues.Add(MandatoryMissingMessage(missingMandatory));
        // D-175: kitchen.display is Mandatory=false by ruling.
        if (byKey.TryGetValue(KnownEntitlementKeys.KitchenDisplay, out var kitchen)
            && kitchen.Feature.Mandatory)
            issues.Add("Kitchen board must not be a mandatory feature. Switch mandatory off for Kitchen board first.");
        return new DefaultEligibility(plan, version, issues);
    }

    /// <summary>Pause/archive guard: the current default cannot be
    /// paused or archived out from under new signups — the admin
    /// changes the default first, as a deliberate act.</summary>
    internal async Task<bool> IsCurrentDefaultPlanAsync(Guid planId, CancellationToken ct)
        // Platform/system operation: config row has no tenant leg.
        => await _db.DefaultPlans.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.Id == 1 && x.PlanId == planId, ct);

    /// <summary>Launch-readiness leg: default not set / ineligible
    /// is a launch failure, named plainly (R-05).</summary>
    internal async Task<LaunchCheckDto> DefaultPlanReadinessCheckAsync(CancellationToken ct)
    {
        // Platform/system operation: config row has no tenant leg.
        var config = await _db.DefaultPlans.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (config is null)
            return new LaunchCheckDto(
                "default-plan", "Default plan for new shops", false,
                "No default plan is set. New shops would be created with no plan and could not trade. "
                + "Choose the default plan under Platform → Plans before launch.");
        var evaluation = await EvaluateDefaultEligibilityAsync(config.PlanId, config.PlanVersionId, ct);
        if (evaluation.Issues.Count > 0 || evaluation.Plan is null || evaluation.Version is null)
            return new LaunchCheckDto(
                "default-plan", "Default plan for new shops", false,
                $"The default plan \"{evaluation.Plan?.Name ?? "(deleted plan)"}\" cannot be given to new shops right now: "
                + string.Join(" ", evaluation.Issues));
        return new LaunchCheckDto(
            "default-plan", "Default plan for new shops", true,
            $"New shops start on \"{evaluation.Plan.Name}\" version {evaluation.Version.VersionNumber} "
            + $"at {evaluation.Version.Currency} {evaluation.Version.MonthlyPrice:0.##}/month"
            + (evaluation.Plan.Visibility == PlanVisibility.Private
                ? " (private plan — it stays off the public pricing page)." : "."));
    }

    // ------------------------------------------------------------------
    // Auto-assignment (business creation + heal retry)
    // ------------------------------------------------------------------

    /// <summary>Trusted system entry (see the contract): the only
    /// production caller is onboarding. Runs in RLS system scope —
    /// the config table has no tenant leg, and the caller has
    /// already authorized the act (the owner creating their shop,
    /// or the permission-guarded retry below).
    /// D-175 fix cycle 1: this onboarding entry heals ONLY a
    /// never-subscribed / setup-pending shop. A shop whose episode
    /// has ENDED (cancelled/expired) is not silently rejoined by
    /// re-running business creation (the AlreadyExisted path) —
    /// rejoin is the explicit, permission-guarded retry endpoint
    /// below, a deliberate act by the owner.</summary>
    public Task<DefaultAssignmentDto> AssignDefaultPlanAsync(
        Guid tenantId, CancellationToken ct = default)
        => AssignDefaultPlanCoreAsync(tenantId, allowRejoinAfterEndedEpisode: false, ct);

    private async Task<DefaultAssignmentDto> AssignDefaultPlanCoreAsync(
        Guid tenantId, bool allowRejoinAfterEndedEpisode, CancellationToken ct)
    {
        using var systemScope = _rls?.EnterSystem();

        // Existing current subscription always wins — never replaced,
        // topped up or "corrected" to the default.
        var existing = await CurrentSubscriptionForAssignmentAsync(tenantId, ct);
        if (existing is not null)
            return await AssignmentDtoAsync("existing", existing, ct);

        if (!allowRejoinAfterEndedEpisode)
        {
            // Platform/system operation: explicit tenant id, system scope.
            var ended = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId
                    && (x.Status == SubscriptionStatus.Cancelled
                        || x.Status == SubscriptionStatus.Expired))
                .OrderByDescending(x => x.StartsAtUtc)
                .FirstOrDefaultAsync(ct);
            if (ended is not null)
            {
                _logger?.LogInformation(
                    "Onboarding assignment heal skipped for tenant {TenantId}: "
                    + "previous episode ended ({Status}); rejoin is the explicit "
                    + "Plan & bills retry.", tenantId, ended.Status);
                return new DefaultAssignmentDto(
                    "setup_pending", false, null, ended.Status.ToString(),
                    null, null, null,
                    "Your previous plan has ended. To start again, use the plan "
                    + "setup retry in Plan & bills — creating your shop again "
                    + "does not restart a plan by itself.");
            }
        }

        // Read the config fresh inside the assignment step, never
        // cached, and re-check eligibility at assignment time.
        // Platform/system operation: config row has no tenant leg.
        var config = await _db.DefaultPlans.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (config is null)
            return await AssignmentFailedAsync(tenantId,
                "No default plan is set, so this new shop was created with no plan. "
                + "Set the default plan under Platform → Plans, then the owner can retry from Plan & bills.", ct);

        var evaluation = await EvaluateDefaultEligibilityAsync(config.PlanId, config.PlanVersionId, ct);
        if (evaluation.Issues.Count > 0 || evaluation.Version is null || evaluation.Plan is null)
            return await AssignmentFailedAsync(tenantId,
                $"The default plan \"{evaluation.Plan?.Name ?? "(deleted plan)"}\" is not eligible right now, "
                + $"so this new shop was created with no plan. {string.Join(" ", evaluation.Issues)}", ct);

        var version = evaluation.Version;
        // Server-fixed terms: monthly cycle, catalogue price, trial
        // forced to 0 even when the version carries trial days, no
        // overrides, no agreement row. The browser chooses none of it.
        var row = NewSubscription(tenantId, version, BillingCycle.Monthly, UtcNow,
            version.MonthlyPrice, trialDays: 0,
            "Default plan assigned automatically for a new shop.");
        var strategy = _db.Database.CreateExecutionStrategy();
        var conflict = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await BeginMoneyTransactionAsync(ct);
            try
            {
                _db.Subscriptions.Add(row);
                if (row.Status is SubscriptionStatus.Pending or SubscriptionStatus.Active)
                    await CreateInitialInvoiceAsync(row, ct);
                await AddAuditAsync(tenantId, DefaultAssignedOperation, "subscription", row.Id,
                    $"Default plan assigned automatically: \"{evaluation.Plan.Name}\" "
                    + $"version {version.VersionNumber} at {version.Currency} {version.MonthlyPrice:0.##}/month. "
                    + "The merchant did not choose this plan.", ct);
                await _db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                return false;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // One-current-subscription index arbitrates the race:
                // a concurrent assignment/platform assign won.
                if (tx is not null) await tx.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return true;
            }
        });
        if (conflict)
        {
            var winner = await CurrentSubscriptionForAssignmentAsync(tenantId, ct);
            if (winner is not null)
                return await AssignmentDtoAsync("existing", winner, ct);
            return await AssignmentFailedAsync(tenantId,
                "Default assignment raced another assignment and no current subscription could be read back. "
                + "The owner can retry from Plan & bills.", ct);
        }
        NotifyEntitlementChanged(tenantId);
        return await AssignmentDtoAsync("assigned", row, ct);
    }

    private async Task<TenantSubscription?> CurrentSubscriptionForAssignmentAsync(
        Guid tenantId, CancellationToken ct)
        // Platform/system operation: explicit tenant id, system scope.
        => await CurrentSubscriptions().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.StartsAtUtc)
            .FirstOrDefaultAsync(ct);

    private async Task<DefaultAssignmentDto> AssignmentFailedAsync(
        Guid tenantId, string platformReason, CancellationToken ct)
    {
        // Shell succeeds, NO subscription/invoice, failure audited
        // for the platform attention surface, plain words for the
        // merchant (never naming a private default plan).
        _logger?.LogError(
            "Default plan assignment failed for tenant {TenantId}: {Reason}",
            tenantId, platformReason);
        await AddAuditAsync(tenantId, DefaultAssignmentFailedOperation, "subscription",
            tenantId, platformReason, ct);
        await _db.SaveChangesAsync(ct);
        return new DefaultAssignmentDto(
            "setup_pending", false, null, null, null, null, null, SetupPendingMessage);
    }

    private async Task<DefaultAssignmentDto> AssignmentDtoAsync(
        string state, TenantSubscription row, CancellationToken ct)
    {
        // Platform/system operation: explicit subscription id.
        var amountDue = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.SubscriptionId == row.Id
                && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose))
            .SumAsync(x => x.Total - x.Paid, ct);
        var effective = EffectiveStatusOf(row, UtcNow);
        var message = effective switch
        {
            SubscriptionStatus.Active =>
                $"Your plan is {row.PlanNameSnapshot} and it is active.",
            SubscriptionStatus.Pending =>
                $"Your plan is {row.PlanNameSnapshot}. Pay the first bill of {row.Currency} {amountDue:0.##} "
                + "to start using plan features — your shop setup can continue meanwhile where the app allows it.",
            SubscriptionStatus.Trialing =>
                $"Your plan is {row.PlanNameSnapshot} and your trial is running.",
            _ => $"Your plan is {row.PlanNameSnapshot}. Check Plan & bills for its current status.",
        };
        return new DefaultAssignmentDto(
            state, true, row.PlanNameSnapshot, effective.ToString(),
            amountDue, row.Currency, row.CurrentPeriodEndsAtUtc, message);
    }

    /// <summary>Heal/rejoin for the caller's own shop. Owner-grade
    /// permission (subscription.manage, fresh) — the same key plan
    /// changes use; kitchen/cashier staff cannot trigger billing
    /// assignment. Idempotent: existing wins, missing default
    /// answers setup_pending truthfully.</summary>
    public async Task<SubscriptionResult<DefaultAssignmentDto>> RetryDefaultAssignmentAsync(
        CancellationToken ct = default)
    {
        if (await GuardTenantAsync<DefaultAssignmentDto>(
                SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId)
            return Fail<DefaultAssignmentDto>("tenant.required", "A resolved tenant is required.", 400);
        // The explicit retry is the ONE rejoin path after an ended
        // episode (see AssignDefaultPlanAsync's heal gate).
        return SubscriptionResult<DefaultAssignmentDto>.Success(
            await AssignDefaultPlanCoreAsync(
                tenantId, allowRejoinAfterEndedEpisode: true, ct));
    }

    /// <summary>Kitchen-board verdict for any authenticated tenant
    /// member (no subscription.view, no billing facts).</summary>
    public async Task<SubscriptionResult<KitchenBoardAccessDto>> GetKitchenBoardAccessAsync(
        CancellationToken ct = default)
    {
        if (!IsSystemCall && ActorId is null)
            return Fail<KitchenBoardAccessDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (CurrentTenantId is not { } tenantId)
            return Fail<KitchenBoardAccessDto>("tenant.required", "A resolved tenant is required.", 400);
        var reader = new SubscriptionEntitlementReader(_db, _time, _rls);
        return SubscriptionResult<KitchenBoardAccessDto>.Success(
            await reader.GetKitchenBoardAccessAsync(tenantId, ct));
    }
}
