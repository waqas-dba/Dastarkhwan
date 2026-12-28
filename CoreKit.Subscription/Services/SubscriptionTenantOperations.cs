using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> AssignAsync(AssignSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<SubscriptionSummaryDto>("subscription.validation", "Subscription assignment details are required.");
        // Shape validation (tenant id, billing cycle, the agreed price's D-100 money
        // standard, the explicit trial length's 0–365 range, override keys) — lifted
        // into AssignSubscriptionRequestValidator. The trial-length rule fires here
        // for an EXPLICIT TrialDays; the effective length below can also come from
        // the plan version, whose stored value the plan validators already bounded.
        if (await FirstValidationErrorAsync(_assignSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        if (_tenantLookup is not null && !await _tenantLookup.ExistsAsync(request.TenantId, ct))
            return Fail<SubscriptionSummaryDto>("subscription.tenant_not_found", "Tenant was not found.", 404);
        var version = await PublishedVersionAsync(request.PlanVersionId, ct);
        if (version is null) return Fail<SubscriptionSummaryDto>("subscription.plan_unavailable", "Plan version is not available for assignment.", 409);
        // B2: assignment enforces mandatory features too — a version published
        // before a feature became mandatory cannot start a new agreement
        // until a compliant version is published.
        var missingMandatory = await MissingMandatoryKeysAsync(version.Entitlements, ct);
        if (missingMandatory.Count > 0)
            return Fail<SubscriptionSummaryDto>("subscription.mandatory_feature_missing", MandatoryMissingMessage(missingMandatory), 409);
        if (await HasCurrentSubscriptionAsync(request.TenantId, ct, crossTenant: true)) return Fail<SubscriptionSummaryDto>("subscription.exists", "Tenant already has a current subscription.", 409);
        var startsAt = request.StartsAtUtc?.ToUniversalTime() ?? UtcNow;
        // Audit B-13: an unbounded start date is an operator-typo footgun
        // (far-past expires before payment; far-future blocks plan choice
        // while granting nothing). Bound it to a year either way — wide
        // enough for deliberate backdating/migration, narrow enough to
        // catch a wrong year.
        if (startsAt < UtcNow.AddDays(-366) || startsAt > UtcNow.AddDays(366))
            return Fail<SubscriptionSummaryDto>("subscription.validation",
                "The subscription start date must be within one year of today.");
        // D-175 / owner no-auto-trials: omitting TrialDays grants NO
        // trial — the plan version's TrialDays is catalogue data,
        // never an automatic grant on any assignment path (default
        // auto-assignment already forced 0; platform assignment now
        // agrees). Only an explicit TrialDays from a platform
        // operator grants a trial, as a deliberate audited act
        // (D-027); explicit 0 and omitted both mean no trial.
        var trialDays = request.TrialDays ?? 0;
        // J-09: explicit agreement terms are validated before anything
        // is staged; an invalid validity window must not half-assign.
        if (request.AgreementTerms is { Length: > 2000 })
            return Fail<SubscriptionSummaryDto>("subscription.validation",
                "Agreement terms must be at most 2000 characters.");
        if (request.AgreementValidUntilUtc is { } agreementUntil
            && agreementUntil.ToUniversalTime() <= startsAt)
            return Fail<SubscriptionSummaryDto>("subscription.validation",
                "The agreement end date must be after the subscription start date.");
        if (request.AgreementRenewalBehaviour is { } behaviour && !Enum.IsDefined(behaviour))
            return Fail<SubscriptionSummaryDto>("subscription.validation", "Renewal behaviour is invalid.");
        var row = NewSubscription(request.TenantId, version, request.BillingCycle, startsAt,
            request.AgreedPrice ?? PriceFor(version, request.BillingCycle), trialDays, request.Reason);
        var overrideError = await ApplyOverridesAsync(row, request.Overrides ?? Array.Empty<EntitlementInput>(), ct);
        if (overrideError is not null) return Fail<SubscriptionSummaryDto>("subscription.invalid_override", overrideError);
        // BILL-07 (§8.5.3): invoice creation + credit application
        // run in a transaction so CreateInvoiceAsync can hold the
        // per-tenant money lock; the unique-race answer is read
        // after rollback, exactly as before.
        var assignStrategy = _db.Database.CreateExecutionStrategy();
        var assignConflict = await assignStrategy.ExecuteAsync(async () =>
        {
            await using var tx = await BeginMoneyTransactionAsync(ct);
            try
            {
                _db.Subscriptions.Add(row);
                // J-09: an explicitly stated price (even equal to the
                // catalogue) or any explicit agreement field records the
                // agreement row in the same transaction, so renewal
                // behaviour never depends on price inference again.
                if (request.AgreedPrice is not null || request.AgreementTerms is not null
                    || request.AgreementValidUntilUtc is not null
                    || request.AgreementRenewalBehaviour is not null)
                {
                    var agreement = StageAgreementForAssignment(row, request, startsAt);
                    await AddAuditAsync(row.TenantId, "subscription.agreement_recorded", "agreement",
                        agreement.Id,
                        $"Agreement at assignment: price {agreement.AgreedPrice:0.00} {agreement.Currency} "
                        + $"({agreement.BillingCycle}), renewal {agreement.RenewalBehaviour}. {request.Reason}", ct);
                }
                if (row.Status == SubscriptionStatus.Pending || row.Status == SubscriptionStatus.Active)
                    await CreateInitialInvoiceAsync(row, ct);
                await AddAuditAsync(row.TenantId, "subscription.assigned", "subscription", row.Id, request.Reason, ct);
                await _db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                return false;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // The filtered unique index (one current subscription per tenant) is the arbiter of races.
                if (tx is not null) await tx.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return true;
            }
        });
        if (assignConflict)
            return Fail<SubscriptionSummaryDto>("subscription.exists", "Tenant already has a current subscription.", 409);
        NotifyEntitlementChanged(request.TenantId);
        return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, ct));
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> SetOverridesAsync(Guid tenantId,
        IReadOnlyList<EntitlementInput> overrides, ChangeSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<SubscriptionSummaryDto>("subscription.validation", "Override change details are required.");
        // Shape validation point (ChangeSubscriptionRequestValidator is rule-free by
        // design). The overrides list itself is validated by ValidateOverridesAsync
        // below — its existence/duplicate/value checks are database-coupled and keep
        // their subscription.invalid_override result.
        if (await FirstValidationErrorAsync(_changeSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var row = await CurrentSubscriptions().IgnoreQueryFilters().Include(x => x.Overrides)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
        var desired = overrides ?? Array.Empty<EntitlementInput>();
        var error = await ValidateOverridesAsync(desired, ct);
        if (error is not null) return Fail<SubscriptionSummaryDto>("subscription.invalid_override", error);
        var currentMap = await EffectiveEntitlementMapAsync(row, ct);
        var targetMap = (await ReadEntitlementsAsync(row.PlanVersionId, null, ct))
            .ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        foreach (var o in desired) targetMap[o.FeatureKey.Trim().ToLowerInvariant()] = o;
        // M-4: platform force path — recorded, reason-required, audited.
        var forcedDowngrade = false;
        if (await DowngradeBlockAsync(tenantId, currentMap, targetMap, ct) is { } downgrade)
        {
            if (!request.ForceDowngrade)
                return Fail<SubscriptionSummaryDto>("subscription.downgrade_blocked", downgrade, 409);
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Fail<SubscriptionSummaryDto>("subscription.validation",
                    "Forcing a downgrade below current usage requires a reason for the audit record.");
            forcedDowngrade = true;
            _logger?.LogWarning(
                "Platform operator forced an override downgrade below current usage for tenant {TenantId}: {Block}",
                tenantId, downgrade);
        }
        var byKey = desired.ToDictionary(x => x.FeatureKey.Trim().ToLowerInvariant(), StringComparer.Ordinal);
        foreach (var current in row.Overrides.ToList())
        {
            if (!byKey.TryGetValue(current.FeatureKey, out var value))
            {
                _db.Overrides.Remove(current);
                continue;
            }
            current.BooleanValue = value.BooleanValue; current.NumericValue = value.NumericValue; current.Unlimited = value.Unlimited;
            current.UpdatedBy = ActorId ?? Guid.Empty; current.UpdatedAtUtc = UtcNow;
            byKey.Remove(current.FeatureKey);
        }
        foreach (var pair in byKey)
            row.Overrides.Add(new SubscriptionOverride { SubscriptionId = row.Id, FeatureKey = pair.Key,
                BooleanValue = pair.Value.BooleanValue, NumericValue = pair.Value.NumericValue, Unlimited = pair.Value.Unlimited,
                UpdatedBy = ActorId ?? Guid.Empty, UpdatedAtUtc = UtcNow });
        row.ConcurrencyStamp = Guid.NewGuid();
        var warnings = EntitlementLossWarnings(currentMap, targetMap, overrideChange: true);
        await AddAuditAsync(tenantId, "subscription.overrides_updated", "subscription", row.Id,
            (forcedDowngrade ? $"FORCED downgrade override: {request.Reason}" : request.Reason)
            + (warnings.Count == 0 ? "" : $" {string.Join(" ", warnings)}"), ct);
        await _db.SaveChangesAsync(ct);
        NotifyEntitlementChanged(tenantId);
        var summary = await ToSummaryAsync(row, ct);
        return SubscriptionResult<SubscriptionSummaryDto>.Success(
            warnings.Count == 0 ? summary : summary with { PlanChangeWarnings = warnings });
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> GetCurrentAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<SubscriptionSummaryDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await CurrentSubscriptions().AsNoTracking().Include(x => x.Overrides)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        return row is null
            ? Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404)
            : SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, ct));
    }

    /// <summary>D-175: merchant initial self-selection is RETIRED.
    /// The platform default plan is auto-assigned at business
    /// creation (AssignDefaultPlanAsync); rejoin after cancel/expire
    /// is default re-assignment (RetryDefaultAssignmentAsync), and
    /// later plan changes keep the established RequestChangeAsync
    /// path. This route refuses ALWAYS — public or private version
    /// id, with or without a current subscription — so a merchant
    /// who guesses a plan-version id cannot self-select a richer
    /// plan and the "merchant does not choose" rule is enforced by
    /// the API, not just unlinked in the UI. Permission leg first,
    /// so a caller without subscription.manage learns nothing.</summary>
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> RequestPlanAsync(TenantPlanRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        return Fail<SubscriptionSummaryDto>("subscription.plan_assigned_by_platform",
            "Your plan is assigned by Dastarkhwan when your shop is created, so there is no plan to choose here. "
            + "If your shop has no plan yet, use the plan setup retry in Plan & bills; "
            + "to change your plan later, use Plan & bills or contact support.", 409);
    }

    /// <summary>D-175 owner extension plan-change policies. The
    /// target price for the CURRENT cycle classifies the change:
    /// dearer = Upgrade, cheaper-or-equal = Downgrade.
    /// Upgrade: full target price invoiced at request for the
    /// current cycle — no proration, credit or refund — renewal
    /// date preserved (invoice period is the current period),
    /// entitlements switch only after verified payment, and
    /// normal operations are restricted while the upgrade bill is
    /// unpaid/awaiting verification (reader + operations gate).
    /// Downgrade: scheduled at next renewal, current entitlements
    /// until then, no refund/credit, next invoice at the target
    /// snapshot; over-limit resources are never auto-deleted and
    /// scheduling is not blocked by usage (additions over the new
    /// limits are refused by the limit gates after it applies).
    /// Cycle never changes here. ONE pending change maximum: a
    /// second request is a plain conflict, never an overwrite —
    /// cancel the pending change first. All under the per-tenant
    /// advisory lock, so concurrent requests yield one pending.</summary>
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> RequestChangeAsync(ChangePlanRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<SubscriptionSummaryDto>("subscription.validation", "Plan change details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<SubscriptionSummaryDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await FirstValidationErrorAsync(_changePlanValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            var row = await CurrentSubscriptions().Include(x => x.Overrides).FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
            if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
            if (row.Status is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue))
                return Fail<SubscriptionSummaryDto>("subscription.transition",
                    row.Status == SubscriptionStatus.Pending
                        ? "Your first plan bill is not paid yet, so your plan cannot be changed here. "
                          + "Pay the first bill first, then you can change plans — "
                          + "or contact support if you need a different plan before paying."
                        : "This subscription cannot change plans in its current status.", 409);
            // One pending change maximum — never overwrite.
            if (row.PendingPlanVersionId is not null)
                return Fail<SubscriptionSummaryDto>("subscription.plan_change_pending",
                    "A plan change is already waiting. Cancel that change first if you want a different one — "
                    + "nothing was changed.", 409);
            // Cycle preservation: no silent monthly/annual switch.
            if (request.BillingCycle != row.BillingCycle)
                return Fail<SubscriptionSummaryDto>("subscription.cycle_change_not_allowed",
                    $"Your billing cycle stays {row.BillingCycle} when you change plans. "
                    + "To change the billing cycle itself, contact support — nothing was changed.", 409);
            var version = await PublishedVersionAsync(request.PlanVersionId, innerCt, requirePublic: true);
            if (version is null) return Fail<SubscriptionSummaryDto>("subscription.plan_unavailable", "The selected public plan version is not available.", 404);
            var missingMandatory = await MissingMandatoryKeysAsync(version.Entitlements, innerCt);
            if (missingMandatory.Count > 0)
                return Fail<SubscriptionSummaryDto>("subscription.mandatory_feature_missing", MandatoryMissingMessage(missingMandatory), 409);
            var effective = row.CurrentPeriodEndsAtUtc ?? row.TrialEndsAtUtc;
            if (effective is null) return Fail<SubscriptionSummaryDto>("subscription.period_missing", "The subscription has no renewal date.", 409);
            var currentMap = await EffectiveEntitlementMapAsync(row, innerCt);
            var targetMap = version.Entitlements.Where(x => x.Feature.Active)
                .ToDictionary(x => x.FeatureKey,
                    x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited),
                    StringComparer.Ordinal);
            foreach (var o in row.Overrides)
                targetMap[o.FeatureKey] = new EntitlementInput(o.FeatureKey, o.BooleanValue, o.NumericValue, o.Unlimited);
            var targetPrice = PriceFor(version, row.BillingCycle);
            var isUpgrade = targetPrice > row.AgreedPrice;
            var warnings = EntitlementLossWarnings(currentMap, targetMap).ToList();
            // Over-limit usage warns, never blocks and never
            // deletes: resources stay, additions over the new limits
            // are refused once the snapshot applies. This covers a
            // downgrade AND a dearer-but-smaller upgrade (price up,
            // limits down) — the warning is about the limits, not
            // the direction of the price.
            if (await DowngradeBlockAsync(tenantId, currentMap, targetMap, innerCt) is { } overLimit)
                warnings.Add(PlanChangeOverLimitWarning(overLimit, isUpgrade));
            row.PendingPlanVersionId = version.Id;
            row.PendingBillingCycle = row.BillingCycle;
            row.PendingChangeKind = isUpgrade
                ? PendingChangeKinds.Upgrade : PendingChangeKinds.Downgrade;
            // Upgrade takes effect on verified payment, not on a
            // date; downgrade takes effect at renewal.
            row.PendingChangeAtUtc = isUpgrade ? null : effective;
            row.PendingChangeRequestedAtUtc = UtcNow;
            row.TermsReason = CleanReason(request.Reason);
            row.ConcurrencyStamp = Guid.NewGuid();
            Guid? upgradeInvoiceId = null;
            string auditReason;
            if (isUpgrade)
            {
                // Full target price, current cycle, current period —
                // renewal date preserved, no proration/credit/refund
                // (applied overpayment credit is the tenant's own
                // money already held, settled by CreateInvoiceAsync
                // exactly as on any other bill).
                var invoice = await CreateInvoiceAsync(row, "PlanChange",
                    $"upgrade:{row.Id:N}:{version.Id:N}:{UtcNow.Ticks}",
                    row.CurrentPeriodStartsAtUtc, effective.Value, targetPrice, innerCt,
                    billedPlanName: version.Name, billedCycle: row.BillingCycle);
                invoice.DueAtUtc = effective.Value;
                upgradeInvoiceId = invoice.Id;
                auditReason =
                    $"Upgrade requested: \"{row.PlanNameSnapshot}\" ({row.Currency} {row.AgreedPrice:0.00}/{row.BillingCycle}) "
                    + $"to \"{version.Name}\" version {version.VersionNumber} "
                    + $"({version.Currency} {targetPrice:0.00}/{row.BillingCycle}); full-price invoice {invoice.Number} issued, "
                    + $"renewal date {effective.Value:yyyy-MM-dd} preserved, operations restricted until payment is verified."
                    + (warnings.Count == 0 ? "" : " " + string.Join(" ", warnings))
                    + (string.IsNullOrWhiteSpace(request.Reason) ? "" : $" {request.Reason}");
                // Credit already held covering the whole bill is
                // verified money: activate now, no restriction.
                // (P1-2: a target archived in the race since the
                // eligibility check converts the credit back to held
                // credit instead of stranding it — then there is no
                // pending change and no bill to point at.)
                if (invoice.Paid >= invoice.Total && invoice.Total > 0m
                    && await ApplyPendingUpgradeAsync(row, invoice, paymentId: null, innerCt)
                        == PendingUpgradeOutcome.ConvertedToCredit)
                {
                    upgradeInvoiceId = null;
                    auditReason += " The target plan became unavailable before the "
                        + "upgrade took effect, so the held credit was returned to "
                        + "the balance and no restriction stands.";
                }
            }
            else
            {
                auditReason =
                    $"Downgrade scheduled: \"{row.PlanNameSnapshot}\" ({row.Currency} {row.AgreedPrice:0.00}/{row.BillingCycle}) "
                    + $"to \"{version.Name}\" version {version.VersionNumber} "
                    + $"({version.Currency} {targetPrice:0.00}/{row.BillingCycle}) at renewal {effective.Value:yyyy-MM-dd}; "
                    + "no refund or credit."
                    + (warnings.Count == 0 ? "" : " " + string.Join(" ", warnings))
                    + (string.IsNullOrWhiteSpace(request.Reason) ? "" : $" {request.Reason}");
            }
            await AddAuditAsync(tenantId, "subscription.plan_change_requested", "subscription", row.Id,
                auditReason, innerCt);
            var summary = await ToSummaryAsync(row, innerCt);
            // The just-issued upgrade bill is authoritative: it is
            // still staged (invisible to the summary's database
            // query), which could otherwise name an unrelated
            // pre-existing open PlanChange bill instead.
            if (upgradeInvoiceId is not null)
                summary = summary with { PendingChangeInvoiceId = upgradeInvoiceId };
            return SubscriptionResult<SubscriptionSummaryDto>.Success(
                warnings.Count == 0 ? summary : summary with { PlanChangeWarnings = warnings });
        }, ct);
        // Restriction (upgrade) / its absence must reach entitlement
        // consumers immediately, not at cache expiry.
        if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
        return result;
    }

    /// <summary>Rewords a DowngradeBlockAsync refusal into the
    /// warning a SCHEDULED/REQUESTED plan change carries. The
    /// change is going ahead, so the warning must never say
    /// "cannot be scheduled yet", "reduce usage first" or "try
    /// again" — including the usage-could-not-be-checked message,
    /// which the old string-replace missed (it matched neither
    /// replaced fragment, so a scheduled downgrade told the owner
    /// to try again).</summary>
    private static string PlanChangeOverLimitWarning(string block, bool isUpgrade)
    {
        if (block.Contains("current usage could not be checked", StringComparison.Ordinal))
            return "Heads up — this change reduces some plan limits, but current usage "
                + "could not be checked just now. Nothing will be deleted; you will not "
                + "be able to add more than the new limits allow once the change "
                + "takes effect.";
        return block.Replace(
                "This downgrade cannot be scheduled yet: ",
                isUpgrade
                    ? "Heads up — when the upgrade takes effect: "
                    : "Heads up — at renewal: ",
                StringComparison.Ordinal)
            .Replace(". Reduce usage first, then try again. Nothing was changed.",
                ". Nothing will be deleted; you will not be able to add more until usage is under the new limits.",
                StringComparison.Ordinal);
    }

    /// <summary>Outcome of settling a pending upgrade's bill:
    /// NotPending (nothing to apply — generic settlement proceeds),
    /// Applied (target snapshot in), ConvertedToCredit (target
    /// unavailable despite the pause/archive guard — the settled
    /// money became held credit, pending markers cleared,
    /// restriction lifted; generic settlement must NOT proceed).</summary>
    private enum PendingUpgradeOutcome { NotPending, Applied, ConvertedToCredit }

    /// <summary>Applies a pending upgrade whose bill is fully
    /// settled (verified payment or held credit): target version,
    /// price and grace snapshot in, pending markers out, period and
    /// renewal date untouched. Caller saves/notifies.
    /// D-175 fix cycle 1 (P1-2): if the target is unavailable at
    /// settlement (archived/unpublished despite the SetPlanStatus
    /// guard — legacy rows, direct data, a race), the settled money
    /// is NEVER stranded: it converts to held overpayment credit,
    /// the pending change clears and the restriction lifts, all
    /// audited. A bill that is not fully settled converts nothing.</summary>
    private async Task<PendingUpgradeOutcome> ApplyPendingUpgradeAsync(
        TenantSubscription row, SubscriptionInvoice invoice, Guid? paymentId, CancellationToken ct)
    {
        if (row.PendingChangeKind != PendingChangeKinds.Upgrade
            || row.PendingPlanVersionId is not { } pendingId)
            return PendingUpgradeOutcome.NotPending;
        var pending = await _db.PlanVersions.Include(x => x.Plan)
            .FirstOrDefaultAsync(x => x.Id == pendingId, ct);
        if (pending is null || pending.Status != PlanStatus.Published
            || pending.Plan.Status is not (PlanStatus.Published or PlanStatus.Inactive))
        {
            if (invoice.Total <= 0m || invoice.Paid < invoice.Total)
                return PendingUpgradeOutcome.NotPending;
            await ConvertStrandedUpgradeToCreditAsync(row, invoice, paymentId, pending, ct);
            return PendingUpgradeOutcome.ConvertedToCredit;
        }
        var oldName = row.PlanNameSnapshot;
        var oldPrice = row.AgreedPrice;
        row.PlanVersionId = pending.Id; row.PlanId = pending.PlanId;
        row.PlanVersionNumber = pending.VersionNumber; row.PlanNameSnapshot = pending.Name;
        row.BillingCycle = row.PendingBillingCycle ?? row.BillingCycle;
        row.AgreedPrice = invoice.Total; row.Currency = pending.Currency;
        row.GracePeriodDays = pending.GracePeriodDays;
        row.PendingPlanVersionId = null; row.PendingBillingCycle = null;
        row.PendingChangeAtUtc = null; row.PendingChangeRequestedAtUtc = null; row.PendingChangeKind = null;
        if (row.Status == SubscriptionStatus.Trialing)
            row.Status = SubscriptionStatus.Active;
        row.ConcurrencyStamp = Guid.NewGuid();
        await AddAuditAsync(row.TenantId, "subscription.plan_changed", "subscription", row.Id,
            $"Upgrade took effect: \"{oldName}\" ({oldPrice:0.00}) to \"{pending.Name}\" "
            + $"version {pending.VersionNumber} ({invoice.Total:0.00} {invoice.Currency}/{row.BillingCycle}); "
            + $"invoice {invoice.Number} settled"
            + (paymentId is { } pid ? $" by verified payment {pid:N}" : " by held credit")
            + $"; renewal date {(row.CurrentPeriodEndsAtUtc?.ToString("yyyy-MM-dd") ?? "unchanged")} preserved.", ct);
        return PendingUpgradeOutcome.Applied;
    }

    /// <summary>P1-2 safety conversion (see ApplyPendingUpgradeAsync):
    /// the upgrade bill is fully settled but its target plan/version
    /// is unavailable, so the change can never apply. The money the
    /// tenant paid for it becomes held overpayment credit on the
    /// correction ledger (applies to the next bill, refundable
    /// excess-first, reversed/clawed back if its source payment is
    /// voided — exactly like any overpayment): applied credit on
    /// the bill returns to the balance, each approved payment's
    /// allocated portion is re-recorded as OverpaymentCredit sourced
    /// to that payment, the bill voids at Paid 0, pending markers
    /// clear and the restriction lifts. Caller saves/notifies; runs
    /// inside the caller's money transaction (the credit lock below
    /// requires it on PostgreSQL).</summary>
    private async Task ConvertStrandedUpgradeToCreditAsync(
        TenantSubscription row, SubscriptionInvoice invoice, Guid? paymentId,
        SubscriptionPlanVersion? pending, CancellationToken ct)
    {
        var targetName = pending?.Name ?? "(deleted plan version)";
        var before = InvoiceFacts(invoice);
        // Applied held credit returns to the balance first (takes
        // its portion off Paid); what remains standing on Paid is
        // real money from approved payments.
        var restored = await RestoreAppliedCreditAsync(invoice,
            "Upgrade target unavailable; applied overpayment credit returned to the balance.", ct);
        var remaining = invoice.Paid;
        var converted = 0m;
        if (remaining > 0m)
        {
            await LockCreditBalanceAsync(row.TenantId, ct);
            var ledger = await CreditLedgerAsync(row.TenantId, invoice.Currency, ct);
            // Platform/system operation: cross-tenant by design (the
            // invoice is already resolved as this subscription's).
            var sources = await _db.Payments.IgnoreQueryFilters()
                .Where(x => x.InvoiceId == invoice.Id
                    && x.Status == ManualPaymentStatus.Approved)
                .OrderBy(x => x.SubmittedAtUtc).ThenBy(x => x.Id)
                .ToListAsync(ct);
            // The settling payment may not be in the database yet
            // (cash/credit recorded in this transaction) or may still
            // read PendingReview there (verification in flight) —
            // include its tracked instance explicitly.
            if (paymentId is { } settlingId && sources.All(x => x.Id != settlingId))
            {
                var settling = _db.ChangeTracker.Entries<ManualPayment>()
                    .Select(e => e.Entity).FirstOrDefault(x => x.Id == settlingId)
                    ?? await _db.Payments.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.Id == settlingId, ct);
                if (settling is not null) sources.Add(settling);
            }
            foreach (var source in sources)
            {
                if (converted >= remaining) break;
                // Allocated = amount minus overpayment credit already
                // recorded for it (ledger includes rows staged in
                // this transaction, e.g. this settlement's excess)
                // minus refunds already handed back.
                var alreadyCredit = ledger
                    .Where(x => x.PaymentId == source.Id
                        && x.Kind == MoneyCorrectionKind.OverpaymentCredit)
                    .Sum(x => x.Amount);
                var allocated = Math.Max(0m, source.Amount - alreadyCredit
                    - await RefundedAsync(source.Id, ct));
                var portion = Math.Min(allocated, remaining - converted);
                if (portion <= 0m) continue;
                StageCorrection(row.TenantId, row.Id, invoice.Id, source.Id,
                    MoneyCorrectionKind.OverpaymentCredit, portion, invoice.Currency, 0,
                    "Upgrade target plan is no longer available, so the verified upgrade "
                    + "payment is held as credit for the next bill (or refundable) instead.",
                    before,
                    $"{CorrectionMoney(portion, invoice.Currency)} of the upgrade payment "
                    + "held as tenant credit; the upgrade did not take effect");
                converted += portion;
            }
            invoice.Paid -= converted;
        }
        var stranded = invoice.Paid;
        if (stranded <= 0m)
        {
            invoice.Paid = 0m;
            invoice.Status = InvoiceStatus.Void;
        }
        invoice.ConcurrencyStamp = Guid.NewGuid();
        row.PendingPlanVersionId = null; row.PendingBillingCycle = null;
        row.PendingChangeAtUtc = null; row.PendingChangeRequestedAtUtc = null;
        row.PendingChangeKind = null; row.TermsReason = null;
        row.ConcurrencyStamp = Guid.NewGuid();
        await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
        if (stranded <= 0m)
            await AddAuditAsync(row.TenantId, "invoice.voided", "invoice", invoice.Id,
                $"Upgrade target \"{targetName}\" is no longer available, so the upgrade "
                + "did not take effect and this bill was cancelled; its settled money "
                + "is held as tenant credit for the next bill (or refundable).", ct);
        await AddAuditAsync(row.TenantId, "subscription.plan_change_cancelled",
            "subscription", row.Id,
            $"Pending upgrade to \"{targetName}\" could not take effect because that plan "
            + "is no longer available. The settled upgrade money "
            + $"({CorrectionMoney(restored + converted, invoice.Currency)}) is held as "
            + "tenant credit for the next bill (or refundable), the pending change is "
            + "cleared and operations are unrestricted again."
            + (stranded > 0m
                ? $" {CorrectionMoney(stranded, invoice.Currency)} standing on invoice "
                  + $"{invoice.Number} has no payment source to credit from and needs "
                  + "support to refund."
                : ""), ct);
        _logger?.LogWarning(
            "Pending upgrade for tenant {TenantId} converted to held credit: target "
            + "unavailable at settlement of invoice {InvoiceId}; {Converted} {Currency} "
            + "held as credit, restriction lifted.",
            row.TenantId, invoice.Id, restored + converted, invoice.Currency);
    }

    // Plan & Bills B1 (owner-approved 2026-12-11): the escape hatch for a
    // scheduled plan change — before this, a tenant who picked the wrong plan
    // could only overwrite the pending change with another one or cancel the
    // whole subscription. Resolution is the current subscription only (the
    // RequestChangeAsync/GetCurrentAsync set), so a change recorded on an
    // episode that has since ended (Cancelled/Expired) is never touched and
    // nothing is resurrected; a change that already applied has no markers
    // left and answers the same no-pending-change conflict as never having
    // scheduled one. Status, period, price and entitlements are exactly as
    // they were, so — like RequestChangeAsync — no entitlement-change signal
    // fires. One invoice consequence (2026-12-11): RenewAsync may already
    // have pre-issued the next period's bill priced from the pending plan
    // (Purpose "PlanChange"); left standing it would stay payable at the
    // wrong plan's price while settlement no longer applies the change, so
    // cancelling the change voids that bill (the next RenewAsync/lifecycle
    // rollover reissues at the current plan's price — see CreateInvoiceAsync)
    // — unless a payment against it is already awaiting review, in which
    // case the cancel refuses until that payment is decided, rather than
    // expiring a payment the tenant may genuinely have made. Phase 6 review
    // (2026-12-11) hardened two more edges: a PlanChange bill that is
    // already PAID while the markers remain (paid-but-unapplied — the
    // target version was unpublished before settlement, the F-03
    // issued-before-request guard held the change back, the period went
    // stale, or a zero-price change was born Paid) must not be withdrawn
    // either, because clearing the markers would strand money the tenant
    // paid for a change that then never applies; that refuses with
    // subscription.plan_change_paid and leaves the markers for support to
    // reconcile. And the whole check-then-void sequence runs under the
    // per-tenant advisory lock SubmitPaymentAsync also takes, so a payment
    // submitted concurrently either lands first (and this cancel sees it
    // awaiting review and refuses) or sees the voided bill and refuses —
    // never a PendingReview payment left standing on a Void invoice.
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> CancelPendingPlanChangeAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<SubscriptionSummaryDto>("tenant.required", "A resolved tenant is required.", 400);
        // The lock wrapper saves and commits after the delegate returns
        // success (the ExtendTrialAsync pattern); a failure result rolls
        // back, so a refused cancel writes nothing.
        var cancelResult = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            var row = await CurrentSubscriptions().Include(x => x.Overrides).FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
            if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
            // PendingPlanVersionId is the marker every reader keys on (the summary's
            // PendingPlanChangeStatus, settlement, the lifecycle rollover); the
            // remaining markers are cleared with it so no orphan state survives.
            if (row.PendingPlanVersionId is null)
                return Fail<SubscriptionSummaryDto>("subscription.no_pending_change", "There is no scheduled plan change to cancel.", 409);
            var pendingChangeAt = row.PendingChangeAtUtc;
            var pendingKind = row.PendingChangeKind;
            var pendingRequestedAt = row.PendingChangeRequestedAtUtc;
            // Paid-but-unapplied (above): any PlanChange bill for the period
            // the change was to take effect in that carries money — Paid
            // status (a zero-price bill is born Paid with Paid == 0) or a
            // positive Paid amount in any status. SubscriptionId-scoped
            // like VoidOpenInvoicesAsync (the row is already resolved as
            // the caller's own current subscription).
            if (await _db.Invoices.IgnoreQueryFilters().AnyAsync(x => x.SubscriptionId == row.Id
                    && x.Purpose == "PlanChange"
                    && (x.Status == InvoiceStatus.Paid || x.Paid > 0m)
                    && (pendingChangeAt == null || x.PeriodStartUtc >= pendingChangeAt.Value)
                    // Upgrade bills are scoped to this request: an
                    // older settled PlanChange bill must not block
                    // cancelling a later pending change.
                    && (pendingKind != PendingChangeKinds.Upgrade
                        || pendingRequestedAt == null
                        || x.IssuedAtUtc >= pendingRequestedAt.Value), innerCt))
                return Fail<SubscriptionSummaryDto>("subscription.plan_change_paid",
                    "The bill for this plan change has already been paid, so the scheduled plan change cannot be cancelled here. Please contact support so we can sort it out for you.", 409);
            // The open PlanChange bill(s) for the same period.
            var planChangeInvoiceIds = await _db.Invoices.IgnoreQueryFilters()
                .Where(x => x.SubscriptionId == row.Id && x.Purpose == "PlanChange"
                    && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                    && (pendingChangeAt == null || x.PeriodStartUtc >= pendingChangeAt.Value)
                    && (pendingKind != PendingChangeKinds.Upgrade
                        || pendingRequestedAt == null
                        || x.IssuedAtUtc >= pendingRequestedAt.Value))
                .Select(x => x.Id).ToListAsync(innerCt);
            if (planChangeInvoiceIds.Count > 0 && await _db.Payments.IgnoreQueryFilters()
                    .AnyAsync(x => planChangeInvoiceIds.Contains(x.InvoiceId)
                        && x.Status == ManualPaymentStatus.PendingReview, innerCt))
                return Fail<SubscriptionSummaryDto>("subscription.payment_pending",
                    "A payment for the renewal bill is being checked, so the scheduled plan change cannot be cancelled until that payment is decided.", 409);
            // Void only those PlanChange bills (alerts resolved, invoice.voided
            // audited, by the shared B5 path); a Renewal-purpose bill for the
            // same period is money still due at the current plan and stands.
            // P1-1: void ONLY the scoped set computed above (for an
            // upgrade, PlanChange bills issued at/after this request) —
            // never every open PlanChange bill on the subscription.
            await VoidOpenInvoicesAsync(row, pendingChangeAt, innerCt, purpose: "PlanChange",
                voidReason: "The scheduled plan change this invoice was priced from was cancelled before its period began.",
                invoiceIds: planChangeInvoiceIds);
            row.PendingPlanVersionId = null; row.PendingBillingCycle = null;
            row.PendingChangeAtUtc = null; row.PendingChangeRequestedAtUtc = null; row.PendingChangeKind = null;
            // RequestChangeAsync overwrote TermsReason with the change's
            // reason, so with the change withdrawn it describes terms that
            // never took effect — clear it with the markers.
            row.TermsReason = null;
            row.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(tenantId, "subscription.plan_change_cancelled", "subscription", row.Id,
                pendingKind == PendingChangeKinds.Upgrade
                    ? "Pending upgrade cancelled before payment; its invoice was voided and operations are unrestricted again."
                    : "Scheduled plan change cancelled before it took effect.", innerCt);
            return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, innerCt));
        }, ct);
        // Cancelling a pending upgrade lifts the restriction.
        if (cancelResult.IsSuccess) NotifyEntitlementChanged(tenantId);
        return cancelResult;
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> RequestCancellationAsync(CancelSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<SubscriptionSummaryDto>("subscription.validation", "Cancellation details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<SubscriptionSummaryDto>("tenant.required", "A resolved tenant is required.", 400);
        // Shape validation point (CancelSubscriptionRequestValidator is rule-free by design).
        if (await FirstValidationErrorAsync(_cancelSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        // BILL-08 P1-1 (BILL-07 review): the whole check-void-save
        // sequence runs under the per-tenant advisory lock, exactly
        // like CancelPendingPlanChangeAsync. Two reasons: (1)
        // VoidOpenInvoicesAsync restores applied overpayment credit
        // through RestoreAppliedCreditAsync, whose money lock
        // fail-closes on PostgreSQL without an ambient transaction
        // (§8.5.3) — unwrapped, cancelling with a future renewal
        // invoice standing threw instead of voiding it; (2) the
        // lock is the one SubmitPaymentAsync takes, so a payment
        // submitted concurrently either lands first (and this
        // cancellation expires it with the voided bill) or sees
        // the void bill and refuses — never a PendingReview payment
        // left standing on a Void invoice. The wrapper saves and
        // commits on success; a failure result rolls back.
        var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            var row = await CurrentSubscriptions().FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
            if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
            // B5: a Pending episode was never activated — there is no paid period
            // to run out, so cancelling it is immediate whatever AtPeriodEnd says,
            // and its initial invoice is voided below instead of standing as
            // money due for a subscription that never started.
            var wasPending = row.Status == SubscriptionStatus.Pending;
            var effective = request.AtPeriodEnd && !wasPending
                ? row.CurrentPeriodEndsAtUtc ?? row.TrialEndsAtUtc : UtcNow;
            if (effective is null) return Fail<SubscriptionSummaryDto>("subscription.period_missing", "The subscription has no end date to cancel against.", 409);
            row.CancelAtUtc = effective; row.CancellationReason = CleanReason(request.Reason); row.ConcurrencyStamp = Guid.NewGuid();
            // A cancellation supersedes any scheduled plan change.
            row.PendingPlanVersionId = null; row.PendingBillingCycle = null;
            row.PendingChangeAtUtc = null; row.PendingChangeRequestedAtUtc = null; row.PendingChangeKind = null;
            if (effective <= UtcNow) { row.Status = SubscriptionStatus.Cancelled; row.CancelledAtUtc = UtcNow; }
            // B5: void the open invoices this cancellation makes unpayable —
            // every open invoice of a never-activated Pending episode; otherwise
            // invoices for periods starting at/after the cancellation date (a
            // renewal invoice already issued for the post-cancellation period).
            // An unpaid invoice for a period already consumed stays due.
            // Commission (and unknown-purpose) debt is never voided
            // here (P1-3) — final commission stays collectible.
            await VoidOpenInvoicesAsync(row, wasPending ? null : effective, innerCt);
            await AddAuditAsync(tenantId, "subscription.cancellation_requested", "subscription", row.Id, request.Reason, innerCt);
            return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, innerCt));
        }, ct);
        if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
        return result;
    }

    // Plan & Bills B2 (owner-approved 2026-12-11): the escape hatch for a
    // scheduled cancellation — before this, an accidental cancel meant a
    // support call while the shop ran out its period. Only a cancellation
    // still in the future can be undone: once CancelAtUtc is reached the
    // episode is ending (the entitlement reader already treats it as
    // cancelled and the sweep finalises it), so a reached date answers the
    // no-scheduled-cancellation conflict rather than reviving the episode,
    // and a Cancelled/Expired episode sits outside the current set entirely
    // (not_found, exactly as GetCurrentAsync answers for it). The recorded
    // cancellation reason is cleared with the date so a later cancellation
    // never inherits a stale one. Like RequestCancellationAsync this changes
    // the tenant's entitlement horizon, so the D-101 signal fires after save.
    // No invoice is restored here (2026-12-11): the cancellation voided any
    // pre-issued renewal bill, and that void stands — payments it expired
    // and alerts it resolved stay expired/resolved. The tenant is made whole
    // by CreateInvoiceAsync instead: the next RenewAsync/lifecycle rollover
    // reissues a fresh payable bill for the period rather than returning
    // the void one.
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> UndoScheduledCancellationAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<SubscriptionSummaryDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await CurrentSubscriptions().Include(x => x.Overrides).FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
        if (row.CancelAtUtc is not { } cancelAt || cancelAt <= UtcNow)
            return Fail<SubscriptionSummaryDto>("subscription.no_scheduled_cancellation", "There is no scheduled cancellation to undo.", 409);
        // CancelledAtUtc clears too: the episode is continuing, so a stale
        // stamp (legacy/direct data) must not claim it already ended.
        row.CancelAtUtc = null; row.CancellationReason = null; row.CancelledAtUtc = null;
        row.ConcurrencyStamp = Guid.NewGuid();
        await AddAuditAsync(tenantId, "subscription.cancellation_undone", "subscription", row.Id, null, ct);
        await _db.SaveChangesAsync(ct);
        NotifyEntitlementChanged(tenantId);
        return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, ct));
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> SuspendAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // Shape validation point (ChangeSubscriptionRequestValidator is rule-free by design).
        if (await FirstValidationErrorAsync(_changeSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        return await ChangeStatusAsync(tenantId, SubscriptionStatus.Suspended, request.Reason, ct);
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> ReactivateAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        // Shape validation point (ChangeSubscriptionRequestValidator is rule-free by design).
        if (await FirstValidationErrorAsync(_changeSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        return await ChangeStatusAsync(tenantId, SubscriptionStatus.Active, request.Reason, ct);
    }

    private async Task<SubscriptionResult<SubscriptionSummaryDto>> ChangeStatusAsync(Guid tenantId, SubscriptionStatus status, string? reason, CancellationToken ct)
    {
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var row = await CurrentSubscriptions().IgnoreQueryFilters().Include(x => x.Overrides).FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null && status == SubscriptionStatus.Active)
        {
            // D-069: Expired sits OUTSIDE CurrentSubscriptions() (the current set is
            // Pending/Trialing/Active/PastDue/Suspended), yet the reactivation
            // transition table below admits Expired — so resolving only inside the
            // current set answered not_found for an existing Expired row, and the
            // transition checks (including the BL-6 period-ended refusal) could
            // never fire for exactly the rows they govern. The fallback mirrors
            // ExtendGracePeriodAsync's no-current-row resolution (newest row by
            // start), narrowed to the one non-current status reactivation admits.
            // Suspend needs no fallback — its whole accepted set is current — and
            // a tenant with no Expired row either keeps the not_found below, so
            // the missing/foreign-tenant semantics are unchanged.
            row = await _db.Subscriptions.IgnoreQueryFilters().Include(x => x.Overrides)
                .OrderByDescending(x => x.StartsAtUtc)
                .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Status == SubscriptionStatus.Expired, ct);
        }
        if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
        var allowed = status == SubscriptionStatus.Suspended
            ? row.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue or SubscriptionStatus.Trialing
            : row.Status is SubscriptionStatus.Suspended or SubscriptionStatus.Expired;
        if (!allowed) return Fail<SubscriptionSummaryDto>("subscription.transition", "Invalid subscription status transition.", 409);
        // BL-6 (D-066): reactivating an Expired row whose period already ended
        // must not land on plain Active — the stored status would claim a live
        // subscription until the next sweep, and Active is a state the sweep
        // itself never assigns to an ended period (it renews into PastDue or
        // expires). The sweep-consistent alternatives were landing on PastDue —
        // which would require fabricating a GraceEndsAtUtc the row does not
        // have — or refusing; refusing with the transition error is the smaller
        // consistent change. The sanctioned revivals stay untouched: the D-041
        // grace extension revives an Expired row into PastDue, and the tenant's
        // RenewAsync accepts an Expired row and issues its renewal invoice. An
        // Expired row whose period has NOT ended (the zero-grace renewal case)
        // keeps the existing behaviour.
        if (status == SubscriptionStatus.Active && row.Status == SubscriptionStatus.Expired
            && row.CurrentPeriodEndsAtUtc is { } periodEnd && periodEnd <= UtcNow)
            return Fail<SubscriptionSummaryDto>("subscription.transition", "An expired subscription whose period has ended cannot be reactivated directly; extend its grace period or let the tenant renew it.", 409);
        // Lane D: reactivating a subscription suspended DURING its trial
        // returns it to Trialing while the trial window is still open —
        // landing on Active silently converted a free trial into a paid
        // period the tenant never bought (and then ExtendTrial refused,
        // "no active trial"). The trial end is the period end for a
        // trialing row, so the dates still identify it after suspension.
        row.Status = status == SubscriptionStatus.Active
                && row.TrialEndsAtUtc is { } trialEnd && trialEnd > UtcNow
                && row.CurrentPeriodEndsAtUtc == row.TrialEndsAtUtc
            ? SubscriptionStatus.Trialing
            : status;
        row.GraceEndsAtUtc = null; row.ConcurrencyStamp = Guid.NewGuid();
        await AddAuditAsync(tenantId, status == SubscriptionStatus.Suspended ? "subscription.suspended" : "subscription.reactivated", "subscription", row.Id, reason, ct);
        // MVP-15: suspended / plan-active inbox alert in the same save.
        await StageInboxAlertAsync(tenantId,
            status == SubscriptionStatus.Suspended
                ? SubscriptionAlertKind.SubscriptionSuspended
                : SubscriptionAlertKind.PlanActive,
            row.PlanNameSnapshot, null, null, 0m, row.Currency,
            row.CurrentPeriodStartsAtUtc,
            row.CurrentPeriodEndsAtUtc ?? UtcNow,
            $"{(status == SubscriptionStatus.Suspended ? "suspended" : "reactivated")}:{row.Id:N}:{UtcNow.Ticks}", ct);
        await _db.SaveChangesAsync(ct);
        NotifyEntitlementChanged(tenantId);
        return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, ct));
    }

    public async Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendTrialAsync(Guid tenantId, int additionalDays,
        ChangeSubscriptionRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (additionalDays is < 1 or > 365) return Fail<SubscriptionSummaryDto>("subscription.validation", "Trial extension must be from 1 to 365 days.");
        // Shape validation point for the request payload (ChangeSubscriptionRequestValidator
        // is rule-free by design; additionalDays is a scalar parameter, not a DTO field,
        // so its range check above stays here).
        if (await FirstValidationErrorAsync(_changeSubscriptionValidator, request, ct) is { } validation)
            return Fail<SubscriptionSummaryDto>("subscription.validation", validation);
        // The advisory-lock wrapper saves and commits after the delegate returns
        // success, so a success result here means the extension has committed —
        // the D-101 signal fires on that, outside the lock's transaction.
        var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var row = await _db.Subscriptions.IgnoreQueryFilters().Include(x => x.Overrides)
                .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Status == SubscriptionStatus.Trialing, innerCt);
            if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No active trial was found.", 404);
            row.TrialEndsAtUtc = (row.TrialEndsAtUtc ?? UtcNow).AddDays(additionalDays);
            row.TrialEndedAtUtc = row.TrialEndsAtUtc;
            row.CurrentPeriodEndsAtUtc = row.TrialEndsAtUtc; row.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(tenantId, "subscription.trial_extended", "subscription", row.Id, request.Reason, innerCt);
            return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, innerCt));
        }, ct);
        if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
        return result;
    }

    // The platform owner extends one tenant's grace period (D-041) — per-store under the
    // one-tenant-one-store model — when the business needs more time to pay. The days
    // accumulate on the subscription (GraceExtensionDays): granted while the subscription
    // is already in grace, the extension shifts GraceEndsAtUtc immediately; granted while
    // Active, it is picked up by the lifecycle when grace next begins, which adds the
    // accumulated days on top of the plan's grace days. The accumulation is CONSUMED BY
    // ONE GRACE EPISODE and then resets to zero (owner's decision after the independent
    // review found the original counter permanent): the reset happens where the episode
    // ends — settlement back to Active in SettleApprovedPaymentAsync, or expiry in the
    // lifecycle sweep. A grant banked while Active is not spent by ordinary renewals; it
    // persists until its first episode actually occurs. Granted to an EXPIRED subscription
    // it revives the subscription into grace (owner's decision, D-041): the status returns
    // to PastDue with a fresh grace window starting now — the old grace end is in the
    // past, so adding days to it would revive nothing. Only a Cancelled subscription is
    // beyond this lever; cancellation is final for it.
    public async Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendGracePeriodAsync(Guid tenantId,
        ExtendGracePeriodRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<SubscriptionSummaryDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<SubscriptionSummaryDto>("subscription.validation", "Grace extension details are required.");
        // Shape validation (days 1–90, reason required and ≤500) — lifted into
        // ExtendGracePeriodRequestValidator. Failures keep this operation's dedicated
        // codes rather than the generic subscription.validation: a days failure maps
        // to grace_extension_days_invalid, a reason failure to
        // grace_extension_reason_required, each with the validator's (identical) message.
        var graceValidation = await _extendGracePeriodValidator.ValidateAsync(request, ct);
        if (!graceValidation.IsValid)
        {
            var error = graceValidation.Errors[0];
            return error.PropertyName == nameof(ExtendGracePeriodRequest.AdditionalDays)
                ? Fail<SubscriptionSummaryDto>("subscription.grace_extension_days_invalid", ToValidationFailure(graceValidation))
                : Fail<SubscriptionSummaryDto>("subscription.grace_extension_reason_required", ToValidationFailure(graceValidation));
        }
        // Post-commit D-101 signal, as in ExtendTrialAsync: the wrapper commits
        // before a success result reaches this point.
        var result = await ExecuteWithAdvisoryLockAsync($"subscription:tenant:{tenantId:N}", async innerCt =>
        {
            // Platform/system operation: cross-tenant by design (permission-guarded).
            var row = await CurrentSubscriptions().IgnoreQueryFilters().Include(x => x.Overrides)
                .FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
            if (row is null)
            {
                // No current subscription: the tenant's latest subscription governs. An Expired
                // one is still extendable (the revival below); a Cancelled one is rejected with
                // the not-allowed code rather than not-found, because a subscription exists and
                // cancellation is what bars it. Only a tenant that never had a subscription is
                // a plain not-found. Latest-by-start mirrors RenewAsync's resolution.
                row = await _db.Subscriptions.IgnoreQueryFilters().Include(x => x.Overrides)
                    .OrderByDescending(x => x.StartsAtUtc)
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId, innerCt);
                if (row is null) return Fail<SubscriptionSummaryDto>("subscription.not_found", "No current subscription was found.", 404);
            }
            if (row.Status is SubscriptionStatus.Cancelled)
                return Fail<SubscriptionSummaryDto>("subscription.grace_extension_not_allowed", "A cancelled subscription cannot have its grace period extended.", 409);
            if (row.Status is not (SubscriptionStatus.Active or SubscriptionStatus.PastDue or SubscriptionStatus.Expired))
                return Fail<SubscriptionSummaryDto>("subscription.grace_extension_not_allowed", "Only an active, past-due or expired subscription can have its grace period extended.", 409);
            var revived = row.Status == SubscriptionStatus.Expired;
            row.GraceExtensionDays += request.AdditionalDays;
            if (revived)
            {
                // Revival into grace (D-041): a fresh window from now, sized by THIS grant.
                // The expiry that preceded the revival already reset the counter, so the
                // accumulated total is this grant alone; the revived episode consumes it
                // when it ends, like any other episode (consume-once, D-041).
                row.Status = SubscriptionStatus.PastDue;
                row.GraceEndsAtUtc = UtcNow.AddDays(request.AdditionalDays);
            }
            else if (row.GraceEndsAtUtc is { } graceEnds)
            {
                row.GraceEndsAtUtc = graceEnds.AddDays(request.AdditionalDays);
            }
            row.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(tenantId, "subscription.grace_extended", "subscription", row.Id,
                $"Grace extended by {request.AdditionalDays} day(s){(revived ? ", reviving the expired subscription into grace" : "")}; accumulated extension is now {row.GraceExtensionDays} day(s). {request.Reason.Trim()}", innerCt);
            return SubscriptionResult<SubscriptionSummaryDto>.Success(await ToSummaryAsync(row, innerCt));
        }, ct);
        if (result.IsSuccess) NotifyEntitlementChanged(tenantId);
        return result;
    }

    public async Task<SubscriptionResult<InvoiceDto>> RenewAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<InvoiceDto>(SubscriptionPermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<InvoiceDto>("tenant.required", "A resolved tenant is required.", 400);
        // B5 (supersedes BL-3/D-066): the LATEST episode governs renewal. The
        // BL-3 widening — newest row in a renewable state — let an older
        // Expired episode resurrect behind a newer Cancelled or Suspended
        // one, bypassing the cancellation/suspension that ended the tenant's
        // current agreement. A newer non-renewable episode therefore answers
        // the same not_found as having no renewable row at all; the tenant
        // starts a fresh agreement (RequestPlanAsync) or the platform lifts
        // the suspension instead.
        var subscription = await _db.Subscriptions
            .OrderByDescending(x => x.StartsAtUtc).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (subscription is null || subscription.Status is not (SubscriptionStatus.Pending
                or SubscriptionStatus.Trialing or SubscriptionStatus.Active
                or SubscriptionStatus.PastDue or SubscriptionStatus.Expired))
            return Fail<InvoiceDto>("subscription.not_found", "No renewable subscription was found.", 404);
        // B5: a scheduled cancellation bars renewal — issuing (and settling) a
        // renewal invoice must not silently revoke the tenant's cancellation.
        // Continuing past a cancellation is a new agreement, not a renewal.
        if (subscription.CancelAtUtc is not null)
            return Fail<InvoiceDto>("subscription.cancellation_scheduled",
                "This subscription is scheduled to cancel and cannot be renewed.", 409);
        // BILL-07 (§8.2/§8.4): an open commission bill never blocks or
        // substitutes for renewal — paying one never requires paying
        // the other first.
        var openInvoice = await _db.Invoices.Include(x => x.Lines).Where(x => x.TenantId == tenantId
                && x.SubscriptionId == subscription.Id && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                // BILL-08 P1-3: subscription-purpose set membership —
                // an unknown-purpose bill never substitutes for renewal.
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose))
            .OrderBy(x => x.IssuedAtUtc).FirstOrDefaultAsync(ct);
        if (openInvoice is not null) return SubscriptionResult<InvoiceDto>.Success(ToInvoiceDto(openInvoice));
        // D-175: a pending upgrade's bill is the only bill to pay;
        // renewal must not price a second PlanChange invoice.
        if (subscription.PendingChangeKind == PendingChangeKinds.Upgrade)
            return Fail<InvoiceDto>("subscription.plan_change_pending",
                "Your plan upgrade is waiting for payment. Pay the upgrade bill in Plan & bills, or cancel the upgrade there.", 409);
        var periodStart = subscription.CurrentPeriodEndsAtUtc ?? subscription.TrialEndsAtUtc ?? UtcNow;
        // Plan changes take effect at renewal, never mid-period (D-025). A manual renewal therefore
        // only *prices* the renewal invoice: when a change is scheduled, the invoice is priced from
        // the pending plan, while the subscription row keeps the current plan (and its entitlements)
        // until the invoice is settled or the lifecycle worker rolls the period over — both of which
        // apply the pending change at the period boundary (SUB-06).
        var renewalPrice = subscription.AgreedPrice;
        var renewalCycle = subscription.BillingCycle;
        var renewalPlanName = subscription.PlanNameSnapshot;
        var changedPlan = false;
        if (subscription.PendingPlanVersionId is { } pendingVersionId)
        {
            var pending = await _db.PlanVersions.Include(x => x.Plan)
                .FirstOrDefaultAsync(x => x.Id == pendingVersionId, ct);
            if (pending is null || pending.Status != PlanStatus.Published
                || pending.Plan.Status is not (PlanStatus.Published or PlanStatus.Inactive))
                return Fail<InvoiceDto>("subscription.plan_unavailable", "The scheduled plan change targets a plan version that is no longer available.", 409);
            renewalCycle = subscription.PendingBillingCycle ?? subscription.BillingCycle;
            renewalPrice = PriceFor(pending, renewalCycle);
            renewalPlanName = pending.Name;
            changedPlan = true;
        }
        else
        {
            // Renewal terms (Project Owner's rule, D-042): with no plan change scheduled,
            // the renewal invoice is priced from the plan's CURRENT terms — the newest
            // published, already-effective version of the same plan — exactly as the
            // lifecycle rollover prices it, never from the price snapshotted when the
            // subscription started. (Both paths create the invoice under the same
            // operation key, so whichever runs first fixes the amount; they must agree.)
            // A custom agreement keeps its negotiated price. When the plan has no
            // published effective version left, no renewal invoice is issued at stale
            // terms — the lifecycle's renewal-blocked outcome, surfaced here as the same
            // plan-unavailable failure the scheduled-change path above already returns.
            var newest = await NewestPublishedVersionAsync(subscription.PlanId, ct, allowPausedPlan: true);
            if (newest is null)
                return Fail<InvoiceDto>("subscription.plan_unavailable", "The current plan is no longer available for renewal.", 409);
            renewalPlanName = newest.Name;
            // Fix cycle 1 (P1-1): the same renewal-price determination
            // the sweep uses — ended/expired/future/FollowCatalogue
            // reprices to catalogue, KeepAgreedPrice and legacy deals
            // keep their price.
            renewalPrice = (await ResolveRenewalPriceAsync(subscription, newest, ct)).Price;
        }
        var periodEnd = AddCycle(periodStart, renewalCycle);
        var key = $"cycle:{subscription.Id:N}:{periodStart.Ticks}";
        // BILL-07 (§8.5.3): creation + credit application + save in
        // one transaction under the per-tenant money lock (taken
        // inside CreateInvoiceAsync). The unique-race winner is
        // re-read after rollback — inside the aborted transaction
        // it could not be read on PostgreSQL.
        var renewStrategy = _db.Database.CreateExecutionStrategy();
        var (renewInvoice, creditActivated, renewConflict) =
            await renewStrategy.ExecuteAsync(async () =>
        {
            await using var tx = await BeginMoneyTransactionAsync(ct);
            try
            {
                var invoice = await CreateInvoiceAsync(subscription, changedPlan ? "PlanChange" : "Renewal", key, periodStart, periodEnd, renewalPrice, ct,
                    billedPlanName: renewalPlanName, billedCycle: renewalCycle);
                // Fully settled by applied overpayment credit at issuance:
                // activate like a verified payment would (must-fix 2), else an
                // Expired/PastDue tenant would owe nothing yet stay inactive.
                var activated = await ActivateForCreditSettledInvoiceAsync(subscription, invoice, ct);
                await AddAuditAsync(tenantId, "subscription.renewal_requested", "invoice", invoice.Id, null, ct);
                await _db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                return (Invoice: (SubscriptionInvoice?)invoice,
                    Activated: activated, Conflict: false);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return (Invoice: (SubscriptionInvoice?)null,
                    Activated: false, Conflict: true);
            }
        });
        if (renewConflict)
        {
            // API-5 (D-066): a concurrent renewal (the lifecycle sweep or a second
            // RenewAsync) won the OperationKey unique index between the pre-insert
            // lookup in CreateInvoiceAsync and this save — the same race the
            // payment-submission path already arbitrates. The winning invoice IS
            // this request's result (same operation key, same terms by
            // construction), so re-read and return it as the replay instead of
            // surfacing the platform's generic concurrency 409. The re-read
            // covers the ":reissue:" successors and takes the non-Void row
            // (2026-12-11): when the race was over reissuing a voided bill,
            // the winner sits under a reissue key and the void original must
            // not be handed back.
            _db.ChangeTracker.Clear();
            var reissuePrefix = key + ":reissue:";
            var winner = await _db.Invoices.IgnoreQueryFilters().Include(x => x.Lines)
                .Where(x => (x.OperationKey == key || x.OperationKey.StartsWith(reissuePrefix))
                    && x.Status != InvoiceStatus.Void)
                .OrderByDescending(x => x.IssuedAtUtc).FirstOrDefaultAsync(ct);
            if (winner is null)
                return Fail<InvoiceDto>("subscription.concurrency_conflict",
                    "The renewal changed concurrently; reload before saving again.", 409);
            return SubscriptionResult<InvoiceDto>.Success(ToInvoiceDto(winner));
        }
        if (creditActivated) NotifyEntitlementChanged(tenantId);
        return SubscriptionResult<InvoiceDto>.Success(ToInvoiceDto(renewInvoice!));
    }

    public async Task<SubscriptionPage<InvoiceDto>> ListTenantInvoicesAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct)) return Page(Array.Empty<InvoiceDto>(), 1, 20, 0);
        if (CurrentTenantId is not { } tenantId) return Page(Array.Empty<InvoiceDto>(), 1, 20, 0);
        return await ListInvoicesCoreAsync(tenantId, page, pageSize, ct);
    }

    public async Task<SubscriptionResult<InvoiceDto>> GetTenantInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<InvoiceDto>(SubscriptionPermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<InvoiceDto>("tenant.required", "A resolved tenant is required.", 400);
        var row = await _db.Invoices.AsNoTracking().Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.Id == invoiceId && x.TenantId == tenantId, ct);
        return row is null ? Fail<InvoiceDto>("subscription.invoice_not_found", "Invoice was not found.", 404)
            : SubscriptionResult<InvoiceDto>.Success(ToInvoiceDto(row));
    }

    public async Task<SubscriptionPage<InvoiceDto>> ListInvoicesAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<InvoiceDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        return await ListInvoicesCoreAsync(tenantId, page, pageSize, ct, crossTenant: true);
    }

    private async Task<SubscriptionPage<InvoiceDto>> ListInvoicesCoreAsync(Guid tenantId, int page, int pageSize, CancellationToken ct,
        bool crossTenant = false)
    {
        (page, pageSize) = NormalizePage(page, pageSize);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // Only the platform caller (ListInvoicesAsync, explicit tenant id) bypasses the tenant
        // filter; the tenant-facing caller passes its own resolved tenant and stays filtered.
        IQueryable<SubscriptionInvoice> source = crossTenant ? _db.Invoices.IgnoreQueryFilters() : _db.Invoices;
        var query = source.AsNoTracking().Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.IssuedAtUtc).Skip((page - 1) * pageSize).Take(pageSize)
            .Include(x => x.Lines).ToListAsync(ct);
        return Page(rows.Select(ToInvoiceDto).ToList(), page, pageSize, total);
    }

    public Task<SubscriptionPage<SubscriptionSummaryDto>> ListSubscriptionsAsync(Guid? tenantId, SubscriptionStatus? status,
        int page, int pageSize, CancellationToken ct = default)
        => ListSubscriptionsAsync(tenantId, status, page, pageSize, null, ct);

    public async Task<SubscriptionPage<SubscriptionSummaryDto>> ListSubscriptionsAsync(Guid? tenantId, SubscriptionStatus? status,
        int page, int pageSize, string? sort, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<SubscriptionSummaryDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var query = _db.Subscriptions.IgnoreQueryFilters().AsNoTracking().Include(x => x.Overrides).AsQueryable();
        if (tenantId.HasValue) query = query.Where(x => x.TenantId == tenantId.Value);
        if (status.HasValue) query = query.Where(x => x.Status == status.Value);
        var total = await query.CountAsync(ct);
        var ordered = string.Equals(sort?.Trim(), "endingSoon", StringComparison.OrdinalIgnoreCase)
            ? query
                .OrderBy(x => (x.TrialEndsAtUtc ?? x.CurrentPeriodEndsAtUtc) == null)
                .ThenBy(x => x.TrialEndsAtUtc ?? x.CurrentPeriodEndsAtUtc)
                .ThenBy(x => x.Id)
            : query.OrderByDescending(x => x.StartsAtUtc);
        var rows = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = await ToSummariesAsync(rows, ct);
        return Page(items, page, pageSize, total);
    }

    public Task<SubscriptionPage<SubscriptionAuditDto>> ListAuditAsync(Guid? tenantId, int page, int pageSize, CancellationToken ct = default)
        => ListAuditAsync(tenantId, page, pageSize, null, ct);

    public async Task<SubscriptionPage<SubscriptionAuditDto>> ListAuditAsync(Guid? tenantId, int page, int pageSize, string? operation, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformAudit, ct))
            return Page(Array.Empty<SubscriptionAuditDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var query = _db.AuditLogs.IgnoreQueryFilters().AsNoTracking().AsQueryable();
        if (tenantId.HasValue) query = query.Where(x => x.TenantId == tenantId.Value);
        var op = operation?.Trim();
        if (!string.IsNullOrEmpty(op)) query = query.Where(x => x.Operation == op);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.OccurredAtUtc).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new SubscriptionAuditDto(x.Id, x.TenantId, x.Operation, x.EntityType, x.EntityId, x.ActorId, x.Reason, x.OccurredAtUtc)).ToListAsync(ct);
        return Page(items, page, pageSize, total);
    }

    // ---------------------------------------------------------------------------
    // Tenant audit + episode history (D-127, B-18): the tenant-facing mirror of
    // the platform audit list above. Scope is the caller's OWN resolved tenant
    // only — the explicit TenantId predicate is the scope guarantee (the alerts
    // inbox pattern), never a caller-supplied id. The projection drops the
    // platform-internal fields (see TenantSubscriptionAuditDto).
    // ---------------------------------------------------------------------------

    public async Task<SubscriptionPage<TenantSubscriptionAuditDto>> ListTenantAuditAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct))
            return Page(Array.Empty<TenantSubscriptionAuditDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        if (CurrentTenantId is not { } tenantId)
            return Page(Array.Empty<TenantSubscriptionAuditDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            // BILL-03 (§10.3): commission audit reasons are internal
            // operator notes (before/after facts + reason) and never
            // reach the tenant projection; the operation itself shows.
            .Select(x => new TenantSubscriptionAuditDto(x.Id, x.Operation, x.EntityType, x.EntityId,
                x.Operation.StartsWith("commission.") ? null : x.Reason, x.OccurredAtUtc))
            .ToListAsync(ct);
        return Page(items, page, pageSize, total);
    }

    public async Task<SubscriptionPage<SubscriptionSummaryDto>> ListTenantSubscriptionHistoryAsync(int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardTenantListAsync(SubscriptionPermissionNames.View, ct))
            return Page(Array.Empty<SubscriptionSummaryDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        if (CurrentTenantId is not { } tenantId)
            return Page(Array.Empty<SubscriptionSummaryDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        // ALL episodes, not just the current set: expired and cancelled rows
        // are the tenant's retained history (D-127, B-16/B-18). The ambient
        // tenant filter plus the explicit predicate keep the read own-tenant.
        var query = _db.Subscriptions.AsNoTracking().Include(x => x.Overrides).Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.StartsAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = await ToSummariesAsync(rows, ct);
        return Page(items, page, pageSize, total);
    }

    // Lane D (2026-12-10): pausing a plan (Inactive) stops NEW agreements
    // only. Renewal resolution passes allowPausedPlan so existing
    // subscribers keep renewing on the plan's current terms — previously a
    // pause silently blocked every renewal (RenewAsync 409, lifecycle
    // renewal_blocked → PastDue → Expired), contradicting the pause
    // wording shown to the owner. Archived still blocks renewal (archive
    // is refused while current subscriptions exist, so this only bites a
    // pending-change target archived after scheduling).
    private async Task<SubscriptionPlanVersion?> PublishedVersionAsync(Guid id, CancellationToken ct,
        bool requirePublic = false, bool allowPausedPlan = false)
        => await _db.PlanVersions.Include(x => x.Plan).Include(x => x.Entitlements).ThenInclude(x => x.Feature)
            .Where(x => x.Id == id && x.Status == PlanStatus.Published && x.EffectiveAtUtc <= UtcNow
                && (x.Plan.Status == PlanStatus.Published
                    || allowPausedPlan && x.Plan.Status == PlanStatus.Inactive))
            .Where(x => !requirePublic || x.Plan.Visibility == PlanVisibility.Public)
            // Only the newest effective published version of a plan may start a NEW agreement.
            // Older published versions stay immutable and keep serving the subscriptions that
            // already reference them, but they are no longer purchasable (IND-03).
            .Where(x => !_db.PlanVersions.Any(other => other.PlanId == x.PlanId && other.VersionNumber > x.VersionNumber
                && other.Status == PlanStatus.Published && other.EffectiveAtUtc <= UtcNow))
            .FirstOrDefaultAsync(ct);

    // The newest published, already-effective version of a plan — the plan's current terms
    // for renewal (D-042). The candidate is picked by version number among the plan's
    // published, effective versions and then passed through PublishedVersionAsync, so the
    // determination itself is made by the one purchasability resolution (IND-03) rather
    // than a second, divergent reading of the same rule. Returns null when the plan has no
    // published effective version right now (plan deactivated or archived, every version
    // unpublished, or the newest version not yet effective with no earlier one effective).
    private async Task<SubscriptionPlanVersion?> NewestPublishedVersionAsync(Guid planId, CancellationToken ct,
        bool allowPausedPlan = false)
    {
        var candidateId = await _db.PlanVersions
            .Where(x => x.PlanId == planId && x.Status == PlanStatus.Published && x.EffectiveAtUtc <= UtcNow)
            .OrderByDescending(x => x.VersionNumber)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
        return candidateId is { } id
            ? await PublishedVersionAsync(id, ct, allowPausedPlan: allowPausedPlan)
            : null;
    }

    private async Task<bool> HasCurrentSubscriptionAsync(Guid tenantId, CancellationToken ct, bool crossTenant = false)
        // Platform/system operation: cross-tenant by design (permission-guarded).
        => await (crossTenant ? CurrentSubscriptions().IgnoreQueryFilters() : CurrentSubscriptions())
            .AnyAsync(x => x.TenantId == tenantId, ct);

    private IQueryable<TenantSubscription> CurrentSubscriptions()
        => _db.Subscriptions.Where(x => x.Status == SubscriptionStatus.Pending
            || x.Status == SubscriptionStatus.Trialing || x.Status == SubscriptionStatus.Active
            || x.Status == SubscriptionStatus.PastDue || x.Status == SubscriptionStatus.Suspended);

    private TenantSubscription NewSubscription(Guid tenantId, SubscriptionPlanVersion version, BillingCycle cycle,
        DateTime startsAt, decimal agreedPrice, int trialDays, string? reason)
    {
        var trialEnd = trialDays > 0 ? startsAt.AddDays(trialDays) : (DateTime?)null;
        var zero = agreedPrice == 0m;
        return new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = version.PlanId, PlanVersionId = version.Id,
            Status = trialEnd.HasValue ? SubscriptionStatus.Trialing : zero ? SubscriptionStatus.Active : SubscriptionStatus.Pending,
            BillingCycle = cycle, AgreedPrice = agreedPrice, Currency = version.Currency,
            PlanNameSnapshot = version.Name, PlanVersionNumber = version.VersionNumber,
            GracePeriodDays = version.GracePeriodDays, TermsReason = CleanReason(reason),
            StartsAtUtc = startsAt, CurrentPeriodStartsAtUtc = startsAt,
            CurrentPeriodEndsAtUtc = trialEnd ?? AddCycle(startsAt, cycle), TrialEndsAtUtc = trialEnd,
            TrialStartedAtUtc = trialEnd.HasValue ? startsAt : (DateTime?)null,
            TrialEndedAtUtc = trialEnd,
            CreatedBy = ActorId, ConcurrencyStamp = Guid.NewGuid()
        };
    }

    private async Task<string?> ApplyOverridesAsync(TenantSubscription subscription, IReadOnlyList<EntitlementInput> overrides, CancellationToken ct)
    {
        var error = await ValidateOverridesAsync(overrides, ct);
        if (error is not null) return error;
        foreach (var value in overrides)
            subscription.Overrides.Add(new SubscriptionOverride { SubscriptionId = subscription.Id,
                FeatureKey = value.FeatureKey.Trim().ToLowerInvariant(), BooleanValue = value.BooleanValue,
                NumericValue = value.NumericValue, Unlimited = value.Unlimited, UpdatedBy = ActorId ?? Guid.Empty, UpdatedAtUtc = UtcNow });
        return null;
    }

    private async Task<string?> ValidateOverridesAsync(IReadOnlyList<EntitlementInput> overrides, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in overrides)
        {
            if (value is null || string.IsNullOrWhiteSpace(value.FeatureKey)) return "Override feature key is required.";
            var key = value.FeatureKey.Trim().ToLowerInvariant();
            if (!seen.Add(key)) return $"Duplicate override '{key}'.";
            var feature = await _db.Features.FirstOrDefaultAsync(x => x.Key == key && x.Active, ct);
            if (feature is null) return $"Unknown or inactive feature '{key}'.";
            // One value rule with plan drafts/publish (T6-02/T6-05):
            // registry key, stored kind matches registry, counts integral.
            var invalid = ValidateEntitlementValue(value, feature);
            if (invalid is not null) return invalid;
            // B2: an override may raise a mandatory feature for one tenant,
            // never switch it off — mandatory means every agreement has it.
            if (feature.Mandatory && !SatisfiesMandatory(feature.Type, value.BooleanValue, value.NumericValue, value.Unlimited))
                return $"Feature '{key}' is mandatory and cannot be switched off by an override (a Boolean must stay on; a Numeric limit must stay above 0 or unlimited).";
        }
        return null;
    }

    private async Task CreateInitialInvoiceAsync(TenantSubscription row, CancellationToken ct)
    {
        // BL-9 (D-066): both callers (AssignAsync, RequestPlanAsync) invoke this
        // only for Pending or Active rows — NewSubscription makes a trialing row
        // Trialing, and neither call site's guard admits that status — so the
        // former Trialing/"TrialConversion" branch here was unreachable and has
        // been removed. Trial-period invoicing belongs to the lifecycle sweep's
        // renewal path, which prices the first paid period when the trial ends.
        var end = AddCycle(row.StartsAtUtc, row.BillingCycle);
        var operation = $"initial:{row.Id:N}";
        var invoice = await CreateInvoiceAsync(row, "Initial", operation, row.StartsAtUtc, end, row.AgreedPrice, ct);
        if (row.AgreedPrice == 0m) row.Status = SubscriptionStatus.Active;
        // Fully settled by applied overpayment credit: activate now,
        // there is no payment left to verify (must-fix 2).
        else await ActivateForCreditSettledInvoiceAsync(row, invoice, ct);
    }

    private static InvoiceDto ToInvoiceDto(SubscriptionInvoice row)
        => new(row.Id, row.Number, row.SubscriptionId, row.IssuedAtUtc, row.DueAtUtc, row.PeriodStartUtc,
            row.PeriodEndUtc, row.Currency, row.Subtotal, row.Total, row.Paid, row.Total - row.Paid, row.Status,
            row.Lines.OrderBy(x => x.Id).Select(x => new InvoiceLineDto(x.Description, x.Quantity, x.UnitPrice, x.Amount,
                x.LineKind, x.CommissionStatementId)).ToArray(),
            row.Purpose);
}
