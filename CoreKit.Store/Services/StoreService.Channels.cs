using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch channel configuration (ST-07, STR-FR-017): the dedicated operation that
/// flips the three capability columns on a branch. The four concepts of STR-FR-016
/// stay separate here — this operation owns CONFIGURATION only. An enable
/// (false → true) is granted only when the tenant's subscription entitles the
/// channel, read through the ST-02 gate (the sole entitlement-reader call site);
/// a disable is always allowed, because turning a channel off creates no
/// function and must stay possible even while Subscription is unreachable.
/// Entitlement loss never rewrites these columns: the configuration survives a
/// downgrade intact and only eligibility (StoreResolver) stops honouring it.
///
/// Check order (STR-FR-017, composed with the shared branch-write discipline):
/// fresh store.manage → tenant context → T-3 → store resolution (a Closed store
/// freezes all branch writes) → branch resolution (foreign ≡ missing, 404) →
/// entitlement for each enable, in the fixed channel order → the Closed-branch
/// freeze → apply. The entitlement leg precedes the branch-status leg exactly as
/// STR-FR-017 orders them, and the Closed freeze precedes the no-change
/// shortcut (the ST-06 hours precedent): a no-op request on a Closed branch is
/// a 409, not a quiet success. Only Closed freezes — a Draft branch must be
/// configurable before activation, and a Suspended branch's configuration is
/// harmless while its availability verdict stays closed.
/// </summary>
public sealed partial class StoreService
{
    /// <summary>One channel's wiring: its entitlement key, the names the denial
    /// message and the audit reason use, and its column accessors. The array order
    /// is the fixed evaluation order (the BranchChannel member order): the first
    /// denied enable in this order is the one reported.</summary>
    private sealed record ChannelSpec(string FeatureKey, string DisplayName, string AuditToken,
        Func<StoreBranch, bool> Current, Func<UpdateBranchChannelsRequest, bool> Desired,
        Action<StoreBranch, bool> Apply);

    private static readonly ChannelSpec[] ChannelSpecs =
    {
        new(StoreFeatureKeys.DineIn, "dine-in", "dine-in",
            row => row.DineInEnabled, request => request.DineInEnabled,
            (row, value) => row.DineInEnabled = value),
        new(StoreFeatureKeys.Takeaway, "takeaway", "takeaway",
            row => row.TakeawayEnabled, request => request.TakeawayEnabled,
            (row, value) => row.TakeawayEnabled = value),
        new(StoreFeatureKeys.WhatsAppOrdering, "WhatsApp ordering", "whatsapp",
            row => row.WhatsAppOrderingEnabled, request => request.WhatsAppOrderingEnabled,
            (row, value) => row.WhatsAppOrderingEnabled = value),
    };

    public async Task<StoreResult<StoreBranchDto>> UpdateBranchChannelsAsync(
        Guid branchId, UpdateBranchChannelsRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<StoreBranchDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Channel configuration is required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (await GuardBranchWriteAsync<StoreBranchDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;

        // Shape validation (FluentValidation Stage 4): UpdateBranchChannelsRequestValidator
        // is deliberately rule-free (three booleans, every combination a legal desired
        // configuration), so this execution point can never fail today. The entitlement
        // leg below is a subscription business rule and stays here verbatim.
        if (await FirstValidationErrorAsync(_updateBranchChannelsValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);

        // Transitions are computed against the PERSISTED row, never the request:
        // a channel already on is not an enable, so a mid-cycle entitlement loss
        // can never freeze the branch's other channels or block a disable riding
        // in the same request (STR-FR-017: entitlement loss blocks function,
        // never configuration management).
        var flips = ChannelSpecs
            .Select(spec => (Spec: spec, From: spec.Current(row), To: spec.Desired(request)))
            .Where(flip => flip.From != flip.To)
            .ToArray();

        // Entitlement leg: enables only, fixed order, first denial wins. The
        // denial is one code and one shape for every fail-closed cause
        // (unconfigured, false, mis-typed, Subscription down) — the gate already
        // collapses them to a bool, and the message names only the channel the
        // caller themselves asked for, never plan detail.
        foreach (var flip in flips.Where(flip => flip.To))
        {
            if (!await _entitlements.HasFeatureAsync(tenantId, flip.Spec.FeatureKey, ct))
            {
                _logger?.LogWarning(
                    "Channel enable denied for branch {BranchId} of tenant {TenantId}: feature {FeatureKey} is not entitled.",
                    branchId, tenantId, flip.Spec.FeatureKey);
                return Fail<StoreBranchDto>("store.channel_not_entitled",
                    $"The tenant's plan does not include the {flip.Spec.DisplayName} channel.", 403);
            }
        }

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "A Closed branch's channels can no longer be changed.", 409);
        if (row.Status == StoreBranchStatus.Active
            && !request.DineInEnabled && !request.TakeawayEnabled && !request.WhatsAppOrderingEnabled)
        {
            var deliveryEnabled = _delivery is not null
                && (await _delivery.GetSettingsForBranchSystemAsync(tenantId, branchId, ct))?.Enabled == true;
            if (!deliveryEnabled)
                return Fail<StoreBranchDto>("store.incomplete", "An open branch must keep at least one way for customers to order. Suspend the branch first if you need to turn every channel off.", 409);
        }
        // OB-07 keep-complete: on an open branch every channel left ON
        // must keep its prerequisite, or customers see a channel that
        // refuses every order. Draft/Suspended configuration stays
        // unrestricted — the activation gate names the same legs.
        if (row.Status == StoreBranchStatus.Active)
        {
            if (request.WhatsAppOrderingEnabled
                && string.IsNullOrWhiteSpace(row.WhatsAppNumber))
                return Fail<StoreBranchDto>("store.incomplete", "Add this branch's WhatsApp number before turning WhatsApp ordering on — customers send their order to that number.", 409);
            if ((request.TakeawayEnabled || request.DineInEnabled)
                && !row.CashAtCounterEnabled)
                return Fail<StoreBranchDto>("store.incomplete", "Turn cash at the counter on before takeaway or dine-in — those customers pay at the counter.", 409);
            if (request.DineInEnabled
                && !await _db.BranchTables.AnyAsync(x => x.BranchId == row.Id && x.IsActive, ct))
                return Fail<StoreBranchDto>("store.incomplete", "Add at least one table before turning dine-in on — dine-in customers order from their table.", 409);
        }

        // No transitions: a pure re-statement of the current configuration —
        // success with no save and no audit row (the SetMain/hours precedent).
        if (flips.Length == 0) return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        foreach (var flip in flips) flip.Spec.Apply(row, flip.To);
        Touch(row);
        // One audit row for the mutation, its reason recording exactly which
        // channels flipped and in which direction: a channel flip is the
        // exercise of a billing entitlement, so the row must later prove which
        // ones were checked and granted (STR-SEC-016).
        var flipSummary = string.Join("; ", flips.Select(flip =>
            $"{flip.Spec.AuditToken}:{(flip.From ? "on" : "off")}->{(flip.To ? "on" : "off")}"));
        StageBranchAudit(store!, row, "branch.channels_updated", flipSummary);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Channels updated for branch {BranchId} of tenant {TenantId}: {Flips}.",
            row.Id, tenantId, flipSummary);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
