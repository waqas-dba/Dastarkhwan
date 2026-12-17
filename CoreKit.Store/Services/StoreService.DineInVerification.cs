using System.Text.Json;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch dine-in verification configuration (table ordering,
/// 2026-12-16): the dedicated operation for the area + policy a QR
/// guest's phone location is checked against at placement. Same
/// guard discipline as the table surface — reads tables.view |
/// store.view, writes fresh tables.manage | store.manage, both
/// branch-guarded (GuardTablesBranchAsync), Closed store/branch
/// frozen, one audit row per mutation. Enabling a non-qr_only
/// policy requires the ordering.dine_in entitlement (the channels
/// precedent: configuration that creates function is entitled;
/// switching back to qr_only / disabled is always allowed, so an
/// entitlement loss never traps a branch in strict). An absent row
/// reads disabled + qr_only + 100 m.
/// </summary>
public sealed partial class StoreService
{
    internal static BranchDineInVerificationDto DefaultDineInVerification(Guid branchId) => new(
        branchId, DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
        null, null, null, null, 100, DineInActivationModes.ScanAndOrder);

    internal static BranchDineInVerificationDto ToDineInVerificationDto(BranchDineInVerification row) => new(
        row.BranchId, row.AreaMode, row.Policy, row.CenterLatitude, row.CenterLongitude,
        row.RadiusMeters, ParseDineInPolygon(row.PolygonJson), row.MaxAccuracyMeters,
        // A blank/unknown stored value (pre-E-01 row shape) reads as
        // the scan_and_order default, never as waiter activation.
        row.ActivationMode == DineInActivationModes.WaiterActivation
            ? DineInActivationModes.WaiterActivation
            : DineInActivationModes.ScanAndOrder);

    internal static IReadOnlyList<DineInPolygonPointDto>? ParseDineInPolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<DineInPolygonPointDto>>(json); }
        catch (JsonException) { return null; }
    }

    public async Task<StoreResult<BranchDineInVerificationDto>> GetBranchDineInVerificationAsync(
        Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchDineInVerificationDto>(
            fresh: false, ct, StorePermissionNames.TablesView, StorePermissionNames.View);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchDineInVerificationDto>(
            tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchDineInVerificationDto>();
        if (await GuardTablesBranchAsync<BranchDineInVerificationDto>(branch.Id, write: false, ct)
            is { } branchGuard)
            return branchGuard;
        var row = await _db.BranchDineInVerifications.AsNoTracking()
            .FirstOrDefaultAsync(x => x.BranchId == branch.Id && x.TenantId == tenantId, ct);
        return StoreResult<BranchDineInVerificationDto>.Success(
            row is null ? DefaultDineInVerification(branch.Id) : ToDineInVerificationDto(row));
    }

    public async Task<StoreResult<BranchDineInVerificationDto>> SaveBranchDineInVerificationAsync(
        Guid branchId, SaveBranchDineInVerificationRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchDineInVerificationDto>(
            fresh: true, ct, StorePermissionNames.TablesManage, StorePermissionNames.Manage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null)
            return Fail<BranchDineInVerificationDto>(
                "store.validation", "Dine-in verification details are required.");
        if (request.BranchId is { } bodyBranchId && bodyBranchId != branchId)
            return Fail<BranchDineInVerificationDto>(
                "store.validation", "The branch in the request does not match the branch being saved.");
        var (store, storeFailure) = await BranchStoreAsync<BranchDineInVerificationDto>(
            tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var branch = await BranchRowAsync(store!, branchId, ct);
        if (branch is null) return BranchNotFound<BranchDineInVerificationDto>();
        if (await GuardTablesBranchAsync<BranchDineInVerificationDto>(branch.Id, write: true, ct)
            is { } branchGuard)
            return branchGuard;
        if (branch.Status == StoreBranchStatus.Closed)
            return Fail<BranchDineInVerificationDto>("store.invalid_transition",
                "A Closed branch's dine-in verification can no longer be changed.", 409);
        if (await FirstValidationErrorAsync(_saveDineInVerificationValidator, request, ct)
            is { } validation)
            return Fail<BranchDineInVerificationDto>("store.validation", validation);

        var areaMode = request.AreaMode.Trim().ToLowerInvariant();
        var policy = request.Policy.Trim().ToLowerInvariant();

        // Entitlement leg: turning verification ON (any policy past
        // qr_only) requires ordering.dine_in, checked like a channel
        // enable. Disabling / qr_only never needs it.
        if (policy != DineInVerificationPolicies.QrOnly
            && !await _entitlements.HasFeatureAsync(tenantId, StoreFeatureKeys.DineIn, ct))
        {
            _logger?.LogWarning(
                "Dine-in verification enable denied for branch {BranchId} of tenant {TenantId}: feature {FeatureKey} is not entitled.",
                branchId, tenantId, StoreFeatureKeys.DineIn);
            return Fail<BranchDineInVerificationDto>("store.channel_not_entitled",
                "The tenant's plan does not include the dine-in channel.", 403);
        }

        var row = await _db.BranchDineInVerifications
            .FirstOrDefaultAsync(x => x.BranchId == branch.Id && x.TenantId == tenantId, ct);
        row ??= new BranchDineInVerification
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branch.Id,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        if (_db.Entry(row).State == EntityState.Detached)
            _db.BranchDineInVerifications.Add(row);
        row.AreaMode = areaMode;
        row.Policy = policy;
        row.CenterLatitude = areaMode == DineInVerificationAreaModes.Radius
            ? request.CenterLatitude : null;
        row.CenterLongitude = areaMode == DineInVerificationAreaModes.Radius
            ? request.CenterLongitude : null;
        row.RadiusMeters = areaMode == DineInVerificationAreaModes.Radius
            ? request.RadiusMeters : null;
        row.PolygonJson = areaMode == DineInVerificationAreaModes.Polygon
            ? JsonSerializer.Serialize(request.Polygon) : null;
        row.MaxAccuracyMeters = request.MaxAccuracyMeters;
        // E-01: null preserves the stored mode (older clients); a
        // sent mode is stored normalized. Switching mode never
        // touches live sessions or printed QRs — it only changes
        // how the NEXT sitting starts.
        if (request.ActivationMode is not null)
            row.ActivationMode = request.ActivationMode.Trim().ToLowerInvariant();
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageBranchChildAudit(store!, branch, "branch.dine_in_verification_saved",
            "branch_dine_in_verification", row.Id, $"{areaMode}/{policy}/{row.ActivationMode}");
        if (await TrySaveTablesAsync<BranchDineInVerificationDto>(ct) is { } conflict)
            return conflict;
        _logger?.LogInformation(
            "Dine-in verification saved for branch {BranchId} of tenant {TenantId} ({AreaMode}/{Policy}/{ActivationMode}).",
            branch.Id, tenantId, areaMode, policy, row.ActivationMode);
        return StoreResult<BranchDineInVerificationDto>.Success(ToDineInVerificationDto(row));
    }
}
