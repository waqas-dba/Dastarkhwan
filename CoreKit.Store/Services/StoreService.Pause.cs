using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Manual branch pause (OB-14): the owner's temporary lever — "stop
/// orders at this branch for a while" — without lifecycle ceremony.
/// A pause is an AVAILABILITY leg on an Active branch, never a status:
/// the branch stays Active, keeps its main flag, channels, hours and
/// completeness, and setup-complete is unaffected; the availability
/// verdict (StoreResolver) simply reads closed-paused, so every
/// channel's eligibility stops immediately and placement refuses on
/// the existing legs. PausedUntilUtc auto-resumes by evaluation (no
/// job, no sweep); null means paused until the owner resumes by hand.
/// Suspend/Close/Reactivate clear the pause columns in their funnel —
/// a lifecycle move always lands unpaused.
///
/// Who may pause: fresh store.manage, the same discipline as channels
/// and lifecycle (branch-manager write scope is the separate G-20
/// question; pause does not widen it). One audit row per pause/resume,
/// the reason carrying the resume instant for the record.
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreBranchDto>> PauseBranchAsync(
        Guid branchId, PauseBranchRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Pause details are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        if (row.Status != StoreBranchStatus.Active)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "Only an open branch can be paused. Open the branch first, then pause orders if you need to.", 409);
        var until = request.PausedUntilUtc is { } raw
            ? DateTime.SpecifyKind(raw, DateTimeKind.Utc)
            : (DateTime?)null;
        if (until is { } resumeAt && resumeAt <= UtcNow)
            return Fail<StoreBranchDto>("store.validation",
                "The pause must end in the future. Pick a later time, or pause until you turn orders back on yourself.");

        // Re-pausing an already-paused branch updates the resume
        // instant (extend/shorten/switch to indefinite) — one lever,
        // one current truth, still one audit row for the change.
        row.PausedAtUtc = UtcNow;
        row.PausedUntilUtc = until;
        Touch(row);
        var reason = until is { } at
            ? $"until {at:yyyy-MM-ddTHH:mm:ssZ}" + (string.IsNullOrWhiteSpace(request.Reason) ? "" : $"; {request.Reason.Trim()}")
            : request.Reason;
        StageBranchAudit(store!, row, "branch.paused", reason);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation(
            "Branch {BranchId} of tenant {TenantId} paused until {PausedUntilUtc}.",
            row.Id, tenantId, until);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    public async Task<StoreResult<StoreBranchDto>> ResumeBranchAsync(
        Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        // Not paused (never, already resumed, or the instant passed):
        // idempotent success, no save, no audit row — the dedicated-
        // operation no-change discipline. Stale expired columns are
        // cleared quietly on the next real write; verdicts already
        // read resumed.
        if (!BranchPause.IsPausedAt(row.PausedAtUtc, row.PausedUntilUtc, UtcNow))
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.PausedAtUtc = null;
        row.PausedUntilUtc = null;
        Touch(row);
        StageBranchAudit(store!, row, "branch.resumed", request?.Reason);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Branch {BranchId} of tenant {TenantId} resumed.", row.Id, tenantId);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    // -------------------------------------------------------------------
    // Delivery-channel pause (2027-01-02): one channel, one branch.
    // Unlike the whole-branch pause above (store.manage only), the
    // branch manager who runs the branch may pause its delivery:
    // fresh store.manage (tenant) OR branches.manage on that exact
    // branch (GuardBranchWriteAsync). Plan truth: pausing records the
    // state whether or not delivery is currently entitled/configured
    // — eligibility already reads false then, and the pause simply
    // also holds when the plan/config later turns delivery on. No
    // entitlement is invented or required to STOP a channel.
    // -------------------------------------------------------------------

    public Task<StoreResult<StoreBranchDto>> PauseDeliveryAsync(
        Guid branchId, CancellationToken ct = default)
        => SetDeliveryPausedAsync(branchId, paused: true, ct);

    public Task<StoreResult<StoreBranchDto>> ResumeDeliveryAsync(
        Guid branchId, CancellationToken ct = default)
        => SetDeliveryPausedAsync(branchId, paused: false, ct);

    private async Task<StoreResult<StoreBranchDto>> SetDeliveryPausedAsync(
        Guid branchId, bool paused, CancellationToken ct)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<StoreBranchDto>(
            fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardBranchWriteAsync<StoreBranchDto>(branchId, ct) is { } branchWriteGuard)
            return branchWriteGuard;
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        if (paused && row.Status != StoreBranchStatus.Active)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "Only an open branch can pause delivery. Open the branch first.", 409);
        // Idempotent: already in the asked state = success, no save,
        // no audit row (the resume no-change discipline above).
        if (row.DeliveryPaused == paused)
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.DeliveryPaused = paused;
        Touch(row);
        StageBranchAudit(store!, row,
            paused ? "branch.delivery_paused" : "branch.delivery_resumed", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation(
            "Delivery at branch {BranchId} of tenant {TenantId} {State}.",
            row.Id, tenantId, paused ? "paused" : "resumed");
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
