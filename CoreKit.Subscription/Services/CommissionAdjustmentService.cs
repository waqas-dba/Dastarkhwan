using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Validation;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Platform manual commission adjustments (BILL-05 endpoints
/// #19/#20 + detail, BILL-02 §6.3): the one pre-invoice
/// correction path. Append-only; claimed by the next statement
/// (BILL-06/07); correction of a correction is another
/// adjustment. Grant-credit on an issued invoice is the separate
/// post-invoice act — the two must never both settle the same
/// facts (double-credit closure, §6.3).
///
/// Authorization re-checked here (D-030): create requires
/// platform.commission.manage, reads either platform key, fail
/// closed when actor or checker is absent. Tenant/branch scope
/// is proven through ICommissionScopeDirectory before any read
/// or write (unknown = 404 with no row/audit, unverifiable =
/// 503). Creation is deliberately NOT flag-gated — the flag
/// gates accrual/reversal creation and statement issuance
/// (§2.3), never an operator's recorded correction (waive/
/// disable posture); its state gate is the Live-interval rule:
/// a current or past Live interval must exist, so shadow-only
/// tenants cannot receive money corrections. Exactly one audit
/// row per created adjustment, same transaction; an idempotent
/// replay creates neither row nor audit.
/// </summary>
public sealed class CommissionAdjustmentService : ICommissionAdjustmentService
{
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage =
        "The current user does not have permission to perform this subscription operation.";

    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly ICommissionScopeDirectory? _scopeDirectory;
    private readonly CommissionAccrualCore _core;
    private readonly IValidator<CreateCommissionAdjustmentRequest> _validator;

    public CommissionAdjustmentService(SubscriptionDbContext db, IHttpContextAccessor http,
        TimeProvider time, ISubscriptionPermissionChecker? permissions = null,
        ICommissionScopeDirectory? scopeDirectory = null,
        IValidator<CreateCommissionAdjustmentRequest>? validator = null)
    {
        _db = db;
        _http = http;
        _time = time;
        _permissions = permissions;
        _scopeDirectory = scopeDirectory;
        _core = new CommissionAccrualCore(db, time);
        _validator = validator ?? new CreateCommissionAdjustmentRequestValidator();
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    public async Task<SubscriptionResult<CommissionAdjustmentDto>> CreateManualAdjustmentAsync(
        Guid tenantId, CreateCommissionAdjustmentRequest request,
        CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionAdjustmentDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionAdjustmentDto>("subscription.validation",
                "Commission adjustment details are required.");
        var validation = await _validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Fail<CommissionAdjustmentDto>(
                "subscription.validation", validation.Errors[0].ErrorMessage);
        if (await ValidateTenantAsync<CommissionAdjustmentDto>(tenantId, ct) is { } invalid)
            return invalid;
        if (request.BranchId is { } branch
            && await ValidateBranchAsync<CommissionAdjustmentDto>(tenantId, branch, ct)
                is { } branchInvalid)
            return branchInvalid;

        var kind = request.Kind.Trim();
        var reason = request.Reason.Trim();
        var key = request.IdempotencyKey.Trim();
        var fingerprint = CommissionAccrualCore.AdjustmentFingerprint(
            kind, request.Amount, request.BranchId, request.AccrualId, reason);

        return await ExecuteTenantLockedAsync(tenantId, async token =>
        {
            var now = UtcNow;

            // Idempotent replay decides first, inside the lock: the
            // same key + same payload returns the original row
            // (no second correction, no second audit); the same
            // key + a different payload conflicts.
            var existing = await _db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.TenantId == tenantId && x.IdempotencyKey == key, token);
            if (existing is not null)
            {
                return existing.IdempotencyFingerprint == fingerprint
                    ? Done(CommissionAccrualCore.ToDto(existing))
                    : FailWork<CommissionAdjustmentDto>(
                        "subscription.idempotency_conflict",
                        "This idempotency key was already used with different adjustment details.", 409);
            }

            Guid? branchId = request.BranchId;
            Guid? orderId = null;
            if (request.AccrualId is { } accrualId)
            {
                var accrual = await _db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(
                        x => x.TenantId == tenantId && x.Id == accrualId, token);
                if (accrual is null)
                    return FailWork<CommissionAdjustmentDto>(
                        "subscription.commission_accrual_not_found",
                        "That commission accrual was not found for this business.", 404);
                if (accrual.IsShadow)
                    return FailWork<CommissionAdjustmentDto>(
                        "subscription.commission_not_live",
                        "That accrual is a shadow preview row, so a money correction cannot be attached to it.", 409);
                if (branchId is { } supplied && supplied != accrual.BranchId)
                    return FailWork<CommissionAdjustmentDto>(
                        "subscription.validation",
                        "The branch does not match the branch of the linked commission accrual.", 400);
                branchId = accrual.BranchId;
                orderId = accrual.OrderId;
            }

            // Live-interval rule (§6.3): current or past Live.
            // Shadow-only / never-enabled tenants have no money
            // corrections — shadow corrections are preview notes.
            var everLive = await _db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId
                    && x.Mode == CommissionEnablementModes.Live, token);
            if (!everLive)
                return FailWork<CommissionAdjustmentDto>(
                    "subscription.commission_not_live",
                    "Commission has never been live for this business, so a money correction cannot be posted. Enable commission live first.", 409);

            var adjustment = new CommissionAdjustment
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                BranchId = branchId,
                AccrualId = request.AccrualId,
                OrderId = orderId,
                Kind = kind,
                OrderPaymentId = null,
                IdempotencyKey = key,
                IdempotencyFingerprint = fingerprint,
                Amount = request.Amount,
                Currency = "PKR",
                IsShadow = false,
                Reason = reason,
                ActorId = ActorId,
                CreatedAtUtc = now,
            };
            _db.CommissionAdjustments.Add(adjustment);
            _core.StageAudit(tenantId, "commission.adjustment_created",
                "commission-adjustment", adjustment.Id.ToString("N"), ActorId,
                $"manual {(kind == CommissionAdjustmentKinds.ManualCredit ? "credit" : "debit")} "
                + $"{CommissionAccrualCore.Money(request.Amount)}"
                + (request.AccrualId is { } linked
                    ? $" linked to accrual {linked:N}" : " tenant-level")
                + (branchId is { } b ? $" branch {b:N}" : ""),
                reason, now);
            return Done(CommissionAccrualCore.ToDto(adjustment));
        }, ct);
    }

    public async Task<SubscriptionResult<SubscriptionPage<CommissionAdjustmentDto>>>
        ListAdjustmentsAsync(Guid tenantId, string? kind, Guid? accrualId, Guid? orderId,
            bool? shadow, bool? pending, int page, int pageSize,
            CancellationToken ct = default)
    {
        if (await GuardReadAsync<SubscriptionPage<CommissionAdjustmentDto>>(ct) is { } denied)
            return denied;
        if (await ValidateTenantAsync<SubscriptionPage<CommissionAdjustmentDto>>(tenantId, ct)
            is { } invalid)
            return invalid;
        var effectiveKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
        if (effectiveKind is not null
            && effectiveKind is not (CommissionAdjustmentKinds.RefundReversal
                or CommissionAdjustmentKinds.ManualCredit
                or CommissionAdjustmentKinds.ManualDebit))
            return Fail<SubscriptionPage<CommissionAdjustmentDto>>(
                "subscription.validation",
                "Adjustment kind must be RefundReversal, ManualCredit or ManualDebit.");
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && (effectiveKind == null || x.Kind == effectiveKind)
                && (accrualId == null || x.AccrualId == accrualId)
                && (orderId == null || x.OrderId == orderId)
                && (shadow == null || x.IsShadow == shadow)
                && (pending == null
                    || (pending.Value
                        ? x.StatementId == null && !x.IsShadow
                        : x.StatementId != null || x.IsShadow)));
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return SubscriptionResult<SubscriptionPage<CommissionAdjustmentDto>>.Success(
            new SubscriptionPage<CommissionAdjustmentDto>(
                rows.Select(CommissionAccrualCore.ToDto).ToList(), page, pageSize, total));
    }

    public async Task<SubscriptionResult<CommissionAdjustmentDto>> GetAdjustmentAsync(
        Guid tenantId, Guid adjustmentId, CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionAdjustmentDto>(ct) is { } denied) return denied;
        if (await ValidateTenantAsync<CommissionAdjustmentDto>(tenantId, ct) is { } invalid)
            return invalid;
        var row = await _db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == adjustmentId, ct);
        return row is null
            ? Fail<CommissionAdjustmentDto>("subscription.commission_adjustment_not_found",
                "That commission adjustment was not found for this business.", 404)
            : SubscriptionResult<CommissionAdjustmentDto>.Success(
                CommissionAccrualCore.ToDto(row));
    }

    /// <summary>Per-tenant manual-adjustment lock: idempotency
    /// replays and creates serialize so the unique
    /// (TenantId, IdempotencyKey) arbiter is never the routine
    /// race outcome. One retry on a unique/serialization race,
    /// re-reading inside (enablement-lock precedent).</summary>
    private async Task<SubscriptionResult<T>> ExecuteTenantLockedAsync<T>(Guid tenantId,
        Func<CancellationToken, Task<CommissionAccrualCore.WorkResult<SubscriptionResult<T>>>> work,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var strategy = _db.Database.CreateExecutionStrategy();
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await _db.Database.BeginTransactionAsync(ct);
                    try
                    {
                        if (_db.Database.ProviderName == CommissionAccrualCore.NpgsqlProviderName)
                        {
                            var key = $"commission:adjustments:{tenantId:N}";
                            await _db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
                        }
                        var result = await work(ct);
                        if (!result.Commit)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            return result.Value;
                        }
                        await _db.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        return result.Value;
                    }
                    catch
                    {
                        try { await tx.RollbackAsync(ct); }
                        finally { _db.ChangeTracker.Clear(); }
                        throw;
                    }
                });
            }
            catch (Exception ex) when (attempt == 0 && CommissionAccrualCore.IsRetryableRace(ex))
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    private static CommissionAccrualCore.WorkResult<SubscriptionResult<T>> Done<T>(T value)
        => new(SubscriptionResult<T>.Success(value), Commit: true);

    private static CommissionAccrualCore.WorkResult<SubscriptionResult<T>> FailWork<T>(
        string code, string message, int status)
        => new(SubscriptionResult<T>.Fail(code, message, status), Commit: false);

    private async Task<SubscriptionResult<T>?> GuardReadAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        if (await _permissions.HasPlatformPermissionAsync(SubscriptionPermissionNames.PlatformManage, ct)
            || await _permissions.HasPlatformPermissionAsync(SubscriptionPermissionNames.PlatformCommissionManage, ct))
            return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    private async Task<SubscriptionResult<T>?> GuardWriteAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>The authoritative scope guard (§3.2), same shape as
    /// CommissionBillingService: unknown tenant/branch 404 before
    /// any read/write, absent/failing port 503 fail-closed.</summary>
    private async Task<SubscriptionResult<T>?> ValidateTenantAsync<T>(
        Guid tenantId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now, so commission was not changed. Try again shortly.", 503);
        try
        {
            return await _scopeDirectory.TenantExistsAsync(tenantId, ct)
                ? null
                : Fail<T>("subscription.tenant_not_found", "That business was not found.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now, so commission was not changed. Try again shortly.", 503);
        }
    }

    private async Task<SubscriptionResult<T>?> ValidateBranchAsync<T>(
        Guid tenantId, Guid branchId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.", 503);
        try
        {
            return await _scopeDirectory.BranchBelongsToTenantAsync(tenantId, branchId, ct)
                ? null
                : Fail<T>("subscription.branch_not_found",
                    "That branch was not found for this business.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The branch check is unavailable right now. Try again shortly.", 503);
        }
    }

    private static SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);
}
