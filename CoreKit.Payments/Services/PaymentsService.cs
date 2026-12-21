using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Payments.Contracts;
using CoreKit.Shared;
using CoreKit.Payments.Domain;
using CoreKit.Payments.Persistence;
using CoreKit.Payments.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Payments.Services;

/// <summary>D-149 COD lifecycle service. Cross-module facts arrive only
/// through Payments.Contracts ports (implemented in Integration); this
/// module references no Orders/Delivery/Store contracts. The cash ledger
/// row itself is appended in Orders through the order port, so the same
/// collection is never counted twice.</summary>
public sealed partial class PaymentsService : IPaymentsService
{
    private readonly PaymentsDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IPaymentsPermissionChecker? _permissions;
    private readonly IPaymentsTenantStatusChecker? _tenantStatus;
    private readonly IPaymentsOrderPort? _orders;
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<PaymentsService>? _logger;
    private readonly IValidator<CollectCodRequest> _collectValidator;
    private readonly IValidator<FailCodRequest> _failValidator;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly IPaymentsNotificationPort? _notify;

    public PaymentsService(PaymentsDbContext db, ICurrentTenant tenant, IHttpContextAccessor http,
        TimeProvider time,
        IPaymentsPermissionChecker? permissions = null,
        IPaymentsTenantStatusChecker? tenantStatus = null,
        IPaymentsOrderPort? orders = null,
        IRlsSystemScope? rls = null,
        ILogger<PaymentsService>? logger = null,
        IValidator<CollectCodRequest>? collectValidator = null,
        IValidator<FailCodRequest>? failValidator = null,
        IBranchAccessGuard? branchGuard = null,
        IPaymentsNotificationPort? notify = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _permissions = permissions; _tenantStatus = tenantStatus;
        _orders = orders; _rls = rls; _logger = logger;
        _collectValidator = collectValidator ?? new CollectCodRequestValidator();
        _failValidator = failValidator ?? new FailCodRequestValidator();
        _branchGuard = branchGuard;
        _notify = notify;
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
    private Guid? CurrentTenantId => _tenant.IsResolved ? _tenant.Id : null;

    private static PaymentsResult<T> Fail<T>(string code, string message, int status = 400)
        => PaymentsResult<T>.Fail(code, message, status);

    private async Task<PaymentsResult<T>?> GuardAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>("payments.forbidden", "The current user does not have permission to perform this payment operation.", 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        if (!allowed && _branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
        {
            var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
            allowed = branches is null || branches.Count > 0;
        }
        return allowed ? null
            : Fail<T>("payments.forbidden", "The current user does not have permission to perform this payment operation.", 403);
    }

    private async Task<PaymentsResult<T>?> GuardBranchAsync<T>(
        Guid branchId, string permission, bool fresh, CancellationToken ct)
        => _branchGuard is null
           || await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct)
            ? null
            : Fail<T>("payments.forbidden", "The current user does not have permission to perform this payment operation.", 403);

    private async Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct)
    {
        if (_tenantStatus is null) return false;
        try { return await _tenantStatus.IsActiveAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<(Guid TenantId, PaymentsResult<T>? Failure)> PreambleAsync<T>(
        string permission, bool fresh, CancellationToken ct)
    {
        if (await GuardAsync<T>(permission, fresh, ct) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await IsTenantActiveAsync(tenantId, ct))
            return (Guid.Empty, Fail<T>("payments.tenant_suspended", "The tenant is not active; payment operations are unavailable.", 403));
        return (tenantId, null);
    }

    private static CodPaymentDto ToDto(CodPayment row) => new(
        row.Id, row.OrderId, row.BranchId, row.Status, row.ExpectedAmount,
        row.CollectedAmount, row.Currency, row.CollectedByUserId,
        row.CollectedAtUtc, row.FailureReason, row.CreatedAtUtc,
        row.UpdatedAtUtc, row.ConcurrencyStamp);

    // Review R3 (H-3/low): synthetic read uses the injected TimeProvider and
    // tells the truth about a paid/cancelled order with no row yet — a
    // zero-total or already-paid order is Collected, a cancelled/rejected
    // one is Cancelled, never a misleading Pending with due 0.
    private CodPaymentDto SyntheticDto(PaymentsOrderFactsDto order)
    {
        var netPaid = order.AmountPaid - order.AmountRefunded;
        var status = order.OrderStatus is "Cancelled" or "Rejected" && order.Outstanding > 0
            ? CodPaymentStatus.Cancelled
            : order.Outstanding <= 0 ? CodPaymentStatus.Collected
            : CodPaymentStatus.Pending;
        return new CodPaymentDto(
            Guid.Empty, order.OrderId, order.BranchId, status,
            status == CodPaymentStatus.Collected ? Math.Max(netPaid, 0m) : Math.Max(order.Outstanding, 0m),
            status == CodPaymentStatus.Collected ? Math.Max(netPaid, 0m) : null,
            order.Currency, null, null, null,
            UtcNow, null, Guid.Empty, IsSynthetic: true);
    }

    /// <summary>Review R3 (M-2): ExpectedAmount means "the amount this COD
    /// collection is expected to collect" — the CURRENT outstanding for a
    /// Pending/Failed row (so expected-collected is the true due after a
    /// partial prior payment or refund), and the amount that was expected
    /// at collection time for a Collected row. L4 F-1: a Collected row
    /// whose cash was refunded (outstanding &gt; 0 again) projects as the
    /// reopened Pending/Cancelled state it reconciles to on the next
    /// write path, never as a misleading Collected.</summary>
    private static CodPaymentDto ToDto(CodPayment row, PaymentsOrderFactsDto? order)
    {
        if (order is null) return ToDto(row);
        if (row.Status is CodPaymentStatus.Pending or CodPaymentStatus.Failed)
            return ToDto(row) with { ExpectedAmount = Math.Max(order.Outstanding, 0m) };
        if (row.Status == CodPaymentStatus.Collected && order.Outstanding > 0)
            return ToDto(row) with
            {
                Status = order.OrderStatus is "Cancelled" or "Rejected"
                    ? CodPaymentStatus.Cancelled : CodPaymentStatus.Pending,
                ExpectedAmount = order.Outstanding,
                CollectedAmount = null,
                CollectedByUserId = null,
                CollectedAtUtc = null,
            };
        return ToDto(row);
    }

    /// <summary>L4 F-1: reopen a Collected row whose collected cash was
    /// refunded — outstanding is due again, so the lifecycle returns to
    /// Pending (Cancelled when the order itself was cancelled/rejected
    /// after the refund) and re-collection becomes possible. The prior
    /// collection's idempotency key/reference are KEPT: replaying that
    /// key must conflict, never silently re-collect through the Orders
    /// ledger replay (the cash row for that key already exists there);
    /// re-collection requires a new key, which overwrites them. Caller
    /// saves. Returns whether the row changed.</summary>
    private bool ReopenRefunded(CodPayment row, PaymentsOrderFactsDto order)
    {
        if (row.Status != CodPaymentStatus.Collected || order.Outstanding <= 0)
            return false;
        var from = row.Status;
        row.Status = order.OrderStatus is "Cancelled" or "Rejected"
            ? CodPaymentStatus.Cancelled : CodPaymentStatus.Pending;
        row.ExpectedAmount = order.Outstanding;
        row.CollectedAmount = null;
        row.CollectedByUserId = null;
        row.CollectedAtUtc = null;
        row.FailureReason = null;
        row.UpdatedAtUtc = UtcNow;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageHistory(row, from, order.Outstanding,
            "Collected cash was refunded; cash on delivery is due again.", ActorId);
        StageAudit(row.TenantId, row.BranchId, "payments.cod_reopened_after_refund",
            row.Id, "Collected cash was refunded; cash on delivery is due again.");
        return true;
    }

    /// <summary>Review R3 (H-3): heal a Pending/Failed row whose order is
    /// already net-paid (zero-total order, cash recorded but the Payments
    /// save crashed, or prepaid in full). No ledger row is appended — the
    /// money is already in Orders; this only makes the lifecycle row tell
    /// the truth so completion/delivery gates can pass. Caller saves.</summary>
    private void HealCollected(CodPayment row, PaymentsOrderFactsDto order, string reason)
    {
        var from = row.Status;
        var netPaid = Math.Max(order.AmountPaid - order.AmountRefunded, 0m);
        row.Status = CodPaymentStatus.Collected;
        row.ExpectedAmount = netPaid;
        row.CollectedAmount = netPaid;
        row.CollectedAtUtc ??= UtcNow;
        row.FailureReason = null;
        row.UpdatedAtUtc = UtcNow;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageHistory(row, from, netPaid, reason, ActorId);
        StageAudit(row.TenantId, row.BranchId, "payments.cod_healed_collected", row.Id, reason);
    }

    /// <summary>P1: canonical COD-collection payload fingerprint —
    /// tenant, order, amount and normalized reference. The concurrency
    /// stamp is deliberately excluded (it is a guard, not payload).</summary>
    private static string CollectionFingerprint(
        Guid tenantId, Guid orderId, CollectCodRequest request)
        => IdempotencyFingerprint.Compute(
            "cod-collect", tenantId.ToString("N"), orderId.ToString("N"),
            IdempotencyFingerprint.Amount(request.Amount),
            string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim());

    private Task<CodPayment?> RowAsync(Guid tenantId, Guid orderId, bool tracking, CancellationToken ct)
    {
        var q = _db.CodPayments.IgnoreQueryFilters();
        if (!tracking) q = q.AsNoTracking();
        return q.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.OrderId == orderId, ct);
    }

    private async Task<PaymentsOrderFactsDto?> OrderAsync(Guid tenantId, Guid orderId, CancellationToken ct)
        => _orders is null ? null : await _orders.GetOrderAsync(tenantId, orderId, ct);

    private static PaymentsResult<CodPaymentDto>? OrderGate(PaymentsOrderFactsDto? order)
    {
        if (order is null)
            return Fail<CodPaymentDto>("payments.not_found", "The order was not found.", 404);
        if (order.OrderType != "Delivery")
            return Fail<CodPaymentDto>("payments.not_cod",
                "Cash on delivery applies to delivery orders only; this order settles at the counter.", 409);
        return null;
    }

    private void StageHistory(CodPayment row, CodPaymentStatus? from, decimal? amount,
        string? reason, Guid? actor)
        => _db.History.Add(new CodPaymentHistory
        {
            Id = Guid.NewGuid(), TenantId = row.TenantId, CodPaymentId = row.Id,
            OrderId = row.OrderId, FromStatus = from, ToStatus = row.Status,
            Amount = amount, Reason = reason, ActorUserId = actor, CreatedAtUtc = UtcNow
        });

    private void StageAudit(Guid tenantId, Guid? branchId, string operation, Guid entityId, string? reason)
        => _db.AuditLogs.Add(new PaymentsAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
            Operation = operation, EntityType = "cod_payment",
            EntityId = entityId.ToString("N"), ActorId = ActorId,
            Reason = string.IsNullOrWhiteSpace(reason) ? null
                : reason.Trim()[..Math.Min(500, reason.Trim().Length)],
            OccurredAtUtc = UtcNow
        });

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) is "23505")
                return true;
            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task<PaymentsResult<T>?> TrySaveAsync<T>(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("payments.concurrency_conflict",
                "The payment record was changed by someone else; reload and retry.", 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("payments.concurrency_conflict",
                "The payment record was changed by someone else; reload and retry.", 409);
        }
    }

    private CodPayment NewRow(Guid tenantId, PaymentsOrderFactsDto order)
    {
        var row = new CodPayment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, OrderId = order.OrderId,
            BranchId = order.BranchId, Status = CodPaymentStatus.Pending,
            ExpectedAmount = order.Outstanding, Currency = order.Currency,
            CreatedAtUtc = UtcNow
        };
        _db.CodPayments.Add(row);
        StageHistory(row, null, null, null, ActorId);
        return row;
    }

    public async Task<PaymentsResult<CodPaymentDto>> GetCodAsync(Guid orderId, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<CodPaymentDto>(PaymentsPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var order = await OrderAsync(tenantId, orderId, ct);
        if (OrderGate(order) is { } gate) return gate;
        if (await GuardBranchAsync<CodPaymentDto>(order!.BranchId, PaymentsPermissionNames.View, fresh: false, ct) is { } branchGuard) return branchGuard;
        var row = await RowAsync(tenantId, orderId, tracking: false, ct);
        return PaymentsResult<CodPaymentDto>.Success(
            row is null ? SyntheticDto(order!) : ToDto(row, order));
    }

    public async Task<PaymentsResult<CodPaymentDto>> EnsureCodAsync(Guid orderId, CancellationToken ct = default)
    {
        // Ensure WRITES (creates/heals/reopens the COD row, stages
        // audit/history), so it requires the collection permission,
        // fresh-checked — a read-only viewer (e.g. Kitchen) must not
        // mutate by rendering (01 §4.5). Every stock template that
        // collects cash holds payments.confirm, and CollectAsync
        // materialises the row itself, so no legitimate flow needs a
        // viewer-triggered ensure; the FE never calls this route.
        var (tenantId, failure) = await PreambleAsync<CodPaymentDto>(PaymentsPermissionNames.Collect, fresh: true, ct);
        if (failure is not null) return failure;
        var order = await OrderAsync(tenantId, orderId, ct);
        if (OrderGate(order) is { } gate) return gate;
        if (await GuardBranchAsync<CodPaymentDto>(order!.BranchId, PaymentsPermissionNames.Collect, fresh: true, ct) is { } branchGuard) return branchGuard;
        var row = await RowAsync(tenantId, orderId, tracking: true, ct);
        var created = row is null;
        row ??= NewRow(tenantId, order!);
        if (created)
            StageAudit(tenantId, row.BranchId, "payments.cod_created", row.Id, null);
        // H-3: a zero-total / already-paid order auto-collects at ensure;
        // a cancelled/rejected unpaid order materialises as Cancelled.
        // L4 F-1: a refunded Collected row reopens here too (the board's
        // heal path), so ensure never reports it Collected while due.
        var dirty = created || ReopenRefunded(row, order!);
        if (row.Status is CodPaymentStatus.Pending or CodPaymentStatus.Failed)
        {
            if (order!.Outstanding <= 0)
            {
                HealCollected(row, order, "Order already paid in full; nothing to collect.");
                dirty = true;
            }
            else if (order.OrderStatus is "Cancelled" or "Rejected")
            {
                var from = row.Status;
                row.Status = CodPaymentStatus.Cancelled;
                row.ExpectedAmount = Math.Max(order.Outstanding, 0m);
                row.UpdatedAtUtc = UtcNow;
                row.ConcurrencyStamp = Guid.NewGuid();
                StageHistory(row, from, null, "Order cancelled or rejected.", ActorId);
                dirty = true;
            }
            else if (row.ExpectedAmount != order.Outstanding)
            {
                // M-2: keep the stored expectation at the true outstanding
                // after partial payments/refunds.
                row.ExpectedAmount = order.Outstanding;
                row.UpdatedAtUtc = UtcNow;
                dirty = true;
            }
        }
        if (!dirty) return PaymentsResult<CodPaymentDto>.Success(ToDto(row, order));
        if (await TrySaveAsync<CodPaymentDto>(ct) is { } conflict)
        {
            var winner = await RowAsync(tenantId, orderId, tracking: false, ct);
            return winner is null ? conflict : PaymentsResult<CodPaymentDto>.Success(ToDto(winner, order));
        }
        return PaymentsResult<CodPaymentDto>.Success(ToDto(row, order));
    }

    public async Task<PaymentsResult<CodPaymentDto>> CollectAsync(
        Guid orderId, CollectCodRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<CodPaymentDto>(PaymentsPermissionNames.Collect, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CodPaymentDto>("payments.validation", "A collection is required.");
        var validation = await _collectValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Fail<CodPaymentDto>("payments.validation", validation.Errors[0].ErrorMessage);
        var order = await OrderAsync(tenantId, orderId, ct);
        if (OrderGate(order) is { } gate) return gate;
        if (await GuardBranchAsync<CodPaymentDto>(order!.BranchId, PaymentsPermissionNames.Collect, fresh: true, ct) is { } branchGuard) return branchGuard;
        if (order!.OrderStatus is "Cancelled" or "Rejected")
            return Fail<CodPaymentDto>("payments.invalid_transition",
                "Cash cannot be collected against a cancelled or rejected order.", 409);

        var row = await RowAsync(tenantId, orderId, tracking: true, ct);
        // L4 F-1: a refunded Collected row reopens BEFORE the replay /
        // already-collected checks, so re-collection (new key, exact
        // outstanding) proceeds and replaying the ORIGINAL collection key
        // conflicts instead of pretending the refunded cash is held. The
        // caller's expected stamp is judged against the pre-reopen row —
        // the stamp a Get projection showed — then the reopen persists.
        var reopened = false;
        if (row is not null && row.Status == CodPaymentStatus.Collected && order.Outstanding > 0)
        {
            if (request.ExpectedConcurrencyStamp is { } expectedStamp
                && row.ConcurrencyStamp != Guid.Empty
                && expectedStamp != row.ConcurrencyStamp)
                return Fail<CodPaymentDto>("payments.concurrency_conflict",
                    "The payment record was changed by someone else; reload and retry.", 409);
            reopened = ReopenRefunded(row, order);
            if (reopened && await TrySaveAsync<CodPaymentDto>(ct) is { } reopenConflict)
                return reopenConflict;
        }
        // P1 payload binding: the key is tenant-scoped (unique index
        // (TenantId, CollectIdempotencyKey)), so reuse on a DIFFERENT
        // order conflicts here, before any ledger row is written —
        // previously it surfaced only as a generic save conflict after
        // Orders had already ledgered the cash.
        var fingerprint = CollectionFingerprint(tenantId, orderId, request);
        var keyOwner = await _db.CodPayments.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId
                && x.CollectIdempotencyKey == request.IdempotencyKey, ct);
        if (keyOwner is not null && keyOwner.OrderId != orderId)
            return Fail<CodPaymentDto>("payments.idempotency_conflict",
                "Idempotency key was already used with different collection details.", 409);
        // Idempotent replay: same key + same payload fingerprint returns
        // the collected record; same key + different payload conflicts
        // (money §14 rule). Rows collected before the fingerprint shipped
        // (null) fall back to the legacy field comparison.
        if (row is not null && row.CollectIdempotencyKey == request.IdempotencyKey)
        {
            var same = row.Status == CodPaymentStatus.Collected
                && (row.CollectIdempotencyFingerprint is not null
                    ? row.CollectIdempotencyFingerprint == fingerprint
                    : row.CollectedAmount == request.Amount
                        && string.Equals(row.CollectReference,
                            string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
                            StringComparison.Ordinal));
            return same
                ? PaymentsResult<CodPaymentDto>.Success(ToDto(row))
                : Fail<CodPaymentDto>("payments.idempotency_conflict",
                    "Idempotency key was already used with different collection details.", 409);
        }
        if (row is not null && row.Status == CodPaymentStatus.Collected)
        {
            // Zero-total replay: collecting 0 against an auto-collected
            // row is idempotent success, not a double-collect. A positive
            // amount under a different key still refuses (existing
            // contract; the caller re-reads the Collected row).
            if (order.Outstanding <= 0 && request.Amount == 0)
                return PaymentsResult<CodPaymentDto>.Success(ToDto(row, order));
            return Fail<CodPaymentDto>("payments.already_collected",
                "This order's cash has already been collected.", 409);
        }
        if (row is not null && row.Status == CodPaymentStatus.Cancelled)
            return Fail<CodPaymentDto>("payments.invalid_transition",
                "This cash-on-delivery record was cancelled with its order.", 409);
        if (!reopened && request.ExpectedConcurrencyStamp is { } expected
            && row is not null && row.ConcurrencyStamp != Guid.Empty
            && expected != row.ConcurrencyStamp)
            return Fail<CodPaymentDto>("payments.concurrency_conflict",
                "The payment record was changed by someone else; reload and retry.", 409);
        if (order.Outstanding <= 0)
        {
            // H-3 crash-heal / zero-total: the order is net-paid but the
            // lifecycle row is missing or still Pending/Failed (cash was
            // recorded and the Payments save crashed, the total is zero,
            // or the customer prepaid). Heal the row to Collected
            // regardless of the idempotency key presented — no money
            // moves here, so accepting the retry cannot double-collect.
            // A missing row materialises directly as Collected.
            var healRow = row ?? NewRow(tenantId, order);
            HealCollected(healRow, order,
                "Order already paid in full; collection healed without a new ledger row.");
            if (await TrySaveAsync<CodPaymentDto>(ct) is { } healConflict)
            {
                var winner = await RowAsync(tenantId, orderId, tracking: false, ct);
                return winner is not null && winner.Status == CodPaymentStatus.Collected
                    ? PaymentsResult<CodPaymentDto>.Success(ToDto(winner, order))
                    : healConflict;
            }
            return PaymentsResult<CodPaymentDto>.Success(ToDto(healRow, order));
        }
        if (request.Amount != order.Outstanding)
            return Fail<CodPaymentDto>("payments.invalid_amount",
                "Collect the full outstanding balance; partial cash collection is not supported.", 400);
        if (_orders is null)
            return Fail<CodPaymentDto>("payments.unavailable",
                "Payment recording is unavailable; nothing was collected.", 503);

        // Ledger first (Orders appends the one money row, idempotency-keyed
        // with a cod: prefix so a retry after a crash here replays safely),
        // then the lifecycle row. A crash between the two heals on retry:
        // the Orders replay succeeds and this row is then marked Collected.
        var recorded = await _orders.RecordCollectionAsync(tenantId, orderId, ActorId!.Value,
            request.Amount, $"cod:{request.IdempotencyKey}", request.Reference, ct);
        if (!recorded.IsSuccess)
            return Fail<CodPaymentDto>(recorded.Code ?? "payments.invalid_amount",
                recorded.Message ?? "The collection could not be recorded.", recorded.HttpStatus);

        var from = row?.Status;
        row ??= NewRow(tenantId, order);
        row.Status = CodPaymentStatus.Collected;
        row.ExpectedAmount = order.Outstanding; // M-2: expected = amount this collection had to collect
        row.CollectedAmount = request.Amount;
        row.CollectIdempotencyKey = request.IdempotencyKey;
        row.CollectIdempotencyFingerprint = fingerprint;
        row.CollectReference = string.IsNullOrWhiteSpace(request.Reference)
            ? null : request.Reference.Trim();
        row.CollectedByUserId = ActorId;
        row.CollectedAtUtc = UtcNow;
        row.FailureReason = null;
        row.UpdatedAtUtc = UtcNow;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageHistory(row, from, request.Amount, row.CollectReference, ActorId);
        StageAudit(tenantId, row.BranchId, "payments.cod_collected", row.Id, row.CollectReference);
        if (await TrySaveAsync<CodPaymentDto>(ct) is { } conflict)
        {
            var winner = await RowAsync(tenantId, orderId, tracking: false, ct);
            if (winner is not null && winner.Status == CodPaymentStatus.Collected
                && winner.CollectIdempotencyKey == request.IdempotencyKey
                && (winner.CollectIdempotencyFingerprint is null
                    || winner.CollectIdempotencyFingerprint == fingerprint)
                && winner.CollectedAmount == request.Amount)
                return PaymentsResult<CodPaymentDto>.Success(ToDto(winner));
            return conflict;
        }
        _logger?.LogInformation("COD collected for order {OrderId} of tenant {TenantId}.", orderId, tenantId);
        return PaymentsResult<CodPaymentDto>.Success(ToDto(row));
    }

    public async Task<PaymentsResult<CodPaymentDto>> FailAsync(
        Guid orderId, FailCodRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<CodPaymentDto>(PaymentsPermissionNames.Collect, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<CodPaymentDto>("payments.validation", "A failure reason is required.");
        var validation = await _failValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Fail<CodPaymentDto>("payments.validation", validation.Errors[0].ErrorMessage);
        var order = await OrderAsync(tenantId, orderId, ct);
        if (OrderGate(order) is { } gate) return gate;
        if (await GuardBranchAsync<CodPaymentDto>(order!.BranchId, PaymentsPermissionNames.Collect, fresh: true, ct) is { } branchGuard) return branchGuard;
        // M-2: a cancelled/rejected order has no collectable COD to fail,
        // and an already-paid order cannot fail either.
        if (order!.OrderStatus is "Cancelled" or "Rejected")
            return Fail<CodPaymentDto>("payments.invalid_transition",
                "Cash collection cannot be marked failed for a cancelled or rejected order.", 409);
        if (order.Outstanding <= 0)
            return Fail<CodPaymentDto>("payments.already_collected",
                "This order has already been paid in full.", 409);
        var row = await RowAsync(tenantId, orderId, tracking: true, ct)
            ?? NewRow(tenantId, order!);
        // L4 F-1: a refunded Collected row reopens to Pending first, so
        // the re-collection can be marked failed like any pending one.
        // The expected stamp is judged pre-reopen (the Get projection's).
        var reopened = false;
        if (row.Status == CodPaymentStatus.Collected && order.Outstanding > 0)
        {
            if (request.ExpectedConcurrencyStamp is { } expectedStamp
                && row.ConcurrencyStamp != Guid.Empty
                && expectedStamp != row.ConcurrencyStamp)
            {
                _db.ChangeTracker.Clear();
                return Fail<CodPaymentDto>("payments.concurrency_conflict",
                    "The payment record was changed by someone else; reload and retry.", 409);
            }
            reopened = ReopenRefunded(row, order);
        }
        if (row.Status is CodPaymentStatus.Collected or CodPaymentStatus.Cancelled)
        {
            _db.ChangeTracker.Clear();
            return Fail<CodPaymentDto>("payments.invalid_transition",
                "Only a pending cash collection can be marked failed.", 409);
        }
        // M-2 idempotence: repeat-fail returns the existing Failed row
        // unchanged — the first reason stands, no extra history/audit.
        if (row.Status == CodPaymentStatus.Failed)
        {
            var episodeStartedAtUtc = row.UpdatedAtUtc ?? row.CreatedAtUtc;
            _db.ChangeTracker.Clear();
            // CodFailed recovery (2026-12-21): the inbox raise is
            // post-commit best-effort, so a lost first raise used to
            // be permanently unrecoverable. Re-raise episode-keyed:
            // Orders dedupes against the episode, so this creates
            // the row only when the first raise never landed.
            if (_notify is not null)
            {
                try { await _notify.CodFailedAsync(tenantId, orderId, ct, episodeStartedAtUtc); }
                catch (Exception) when (!ct.IsCancellationRequested) { /* inbox never fails COD */ }
            }
            return PaymentsResult<CodPaymentDto>.Success(ToDto(row, order));
        }
        if (!reopened && request.ExpectedConcurrencyStamp is { } expected
            && row.ConcurrencyStamp != Guid.Empty && expected != row.ConcurrencyStamp)
        {
            _db.ChangeTracker.Clear();
            return Fail<CodPaymentDto>("payments.concurrency_conflict",
                "The payment record was changed by someone else; reload and retry.", 409);
        }
        var from = row.Status;
        row.ExpectedAmount = order.Outstanding;
        row.Status = CodPaymentStatus.Failed;
        row.FailureReason = request.Reason.Trim();
        row.UpdatedAtUtc = UtcNow;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageHistory(row, from, null, row.FailureReason, ActorId);
        StageAudit(tenantId, row.BranchId, "payments.cod_failed", row.Id, row.FailureReason);
        if (await TrySaveAsync<CodPaymentDto>(ct) is { } conflict) return conflict;
        // MVP-15: COD-failed staff inbox row (best-effort, post-commit),
        // episode-keyed to this fail transition for dedupe/recovery.
        if (_notify is not null)
        {
            try { await _notify.CodFailedAsync(tenantId, orderId, ct, row.UpdatedAtUtc); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* inbox never fails COD */ }
        }
        return PaymentsResult<CodPaymentDto>.Success(ToDto(row));
    }

    public async Task<PaymentsResult<IReadOnlyList<CodPaymentDto>>> ListCodAsync(
        Guid? branchId, CodPaymentStatus? status, CancellationToken ct = default)
    {
        var page = await ListCodPageAsync(branchId, status, ct);
        return page.IsSuccess
            ? PaymentsResult<IReadOnlyList<CodPaymentDto>>.Success(page.Value!.Items)
            : PaymentsResult<IReadOnlyList<CodPaymentDto>>.Fail(
                page.Failure!.Code, page.Failure.Message, page.Failure.HttpStatus);
    }

    /// <summary>Review R3 (M-2): bounded list WITH a truncation signal,
    /// aligned with the delivery board: active (Pending/Failed) rows come
    /// oldest-first — the same 200 the board shows — then terminal rows
    /// newest-first fill any remaining room. Total/Truncated ride the
    /// HTTP headers (board D-04 pattern); the body stays the bare array.</summary>
    public async Task<PaymentsResult<CodListPageDto>> ListCodPageAsync(
        Guid? branchId, CodPaymentStatus? status, CancellationToken ct = default)
    {
        const int cap = 200;
        var (tenantId, failure) = await PreambleAsync<CodListPageDto>(
            PaymentsPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var q = _db.CodPayments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        if (_branchGuard is not null
            && await _branchGuard.AuthorizedBranchIdsAsync(PaymentsPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        if (status is { } wanted) q = q.Where(x => x.Status == wanted);
        var total = await q.CountAsync(ct);
        var active = await q
            .Where(x => x.Status == CodPaymentStatus.Pending || x.Status == CodPaymentStatus.Failed)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(cap).ToListAsync(ct);
        var rows = new List<CodPayment>(active);
        if (rows.Count < cap)
        {
            var terminal = await q
                .Where(x => x.Status == CodPaymentStatus.Collected || x.Status == CodPaymentStatus.Cancelled)
                .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
                .Take(cap - rows.Count).ToListAsync(ct);
            rows.AddRange(terminal);
        }
        return PaymentsResult<CodListPageDto>.Success(new CodListPageDto(
            rows.Select(ToDto).ToArray(), total, total > rows.Count));
    }

    public async Task EnsureCodForOrderAsync(Guid tenantId, Guid orderId, Guid branchId,
        decimal expectedAmount, string currency, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        if (await RowAsync(tenantId, orderId, tracking: true, ct) is { } existing)
        {
            // L4 F-1: an idempotent replay's ensure also reconciles a
            // refunded Collected row instead of leaving it stranded.
            if (await OrderAsync(tenantId, orderId, ct) is { } facts
                && ReopenRefunded(existing, facts))
                await _db.SaveChangesAsync(ct);
            return;
        }
        // H-3: a zero-expected (zero-total) order has nothing to collect;
        // materialise directly as Collected so completion never deadlocks.
        var zero = expectedAmount <= 0;
        var row = new CodPayment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, OrderId = orderId,
            BranchId = branchId,
            Status = zero ? CodPaymentStatus.Collected : CodPaymentStatus.Pending,
            ExpectedAmount = Math.Max(expectedAmount, 0m),
            CollectedAmount = zero ? 0m : null,
            CollectedAtUtc = zero ? UtcNow : null,
            Currency = currency,
            CreatedAtUtc = UtcNow
        };
        _db.CodPayments.Add(row);
        StageHistory(row, null, null, null, null);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            if (await RowAsync(tenantId, orderId, tracking: false, ct) is null) throw;
        }
    }

    public async Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await RowAsync(tenantId, orderId, tracking: true, ct);
        if (row is null || row.Status == CodPaymentStatus.Cancelled)
            return;
        // L4 F-1: a Collected row is voided only when a refund left money
        // outstanding (refund-then-cancel); a net-paid Collected row is
        // the record of cash held and stays. Without order facts the row
        // alone decides, as before.
        if (row.Status == CodPaymentStatus.Collected)
        {
            var facts = await OrderAsync(tenantId, orderId, ct);
            if (facts is null || facts.Outstanding <= 0) return;
            row.CollectedAmount = null;
            row.CollectedByUserId = null;
            row.CollectedAtUtc = null;
            row.ExpectedAmount = facts.Outstanding;
        }
        var from = row.Status;
        row.Status = CodPaymentStatus.Cancelled;
        row.UpdatedAtUtc = UtcNow;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageHistory(row, from, null, "Order cancelled or rejected.", ActorId);
        StageAudit(tenantId, row.BranchId, "payments.cod_cancelled", row.Id, null);
        await _db.SaveChangesAsync(ct);
    }

    public async Task OnOrderRefundedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await RowAsync(tenantId, orderId, tracking: true, ct);
        if (row is null) return;
        // Without order facts the outstanding cannot be judged; the
        // gate/collect/ensure reconciliation still reopens the row.
        if (await OrderAsync(tenantId, orderId, ct) is not { } order) return;
        if (ReopenRefunded(row, order))
            await _db.SaveChangesAsync(ct);
    }

    public async Task<bool> IsCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await RowAsync(tenantId, orderId, tracking: true, ct);
        // Without the order port the row alone decides (fail closed for
        // a missing/Pending row, as before).
        if (_orders is null) return row?.Status == CodPaymentStatus.Collected;
        var order = await OrderAsync(tenantId, orderId, ct);
        if (order is null || order.OrderType != "Delivery")
            return row?.Status == CodPaymentStatus.Collected && order is null;
        // L4 F-1: Collected is NOT a short-circuit — a refund makes the
        // cash due again, so the gate refuses and the row reopens here
        // even if the refund hook never ran. The save is best-effort:
        // the outstanding fact already decides the gate.
        if (row is not null && ReopenRefunded(row, order))
        {
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (!ct.IsCancellationRequested)
            {
                _db.ChangeTracker.Clear();
                _logger?.LogWarning(ex,
                    "COD reopen after refund failed for order {OrderId} of tenant {TenantId}; " +
                    "the gate still refuses and the row reconciles on its next touch.",
                    orderId, tenantId);
            }
        }
        // H-3: outstanding <= 0 is collected in substance — zero-total
        // orders and cash recorded before a crash must not deadlock
        // completion/delivery waiting for a row state nobody can reach.
        return order.Outstanding <= 0;
    }
}
