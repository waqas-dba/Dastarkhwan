using System.Data;
using System.Globalization;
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
/// Commission rate configuration (BILL-03, D-174): platform-only
/// effective-dated rates at Platform/Tenant/Branch scope, implementing
/// the BILL-02 §3.3 write state machine exactly — scheduled successor
/// survives an effective-now PUT as an interim rate, future PUT
/// replaces a scheduled row, DELETE is idempotent, replay safety is
/// natural dedupe under the per-scope advisory lock (no client
/// idempotency key), and backdated general rates are refused.
///
/// Dedicated service class, never a SubscriptionService partial
/// (programme shape). Authorization is re-checked here (D-030): reads
/// either platform key, writes platform.commission.manage only, fail
/// closed when actor or checker is absent. Unlike SubscriptionService
/// this service does NOT honour SubscriptionSystemCall: rate authority
/// is money authority, and the platform default rate is operator
/// configuration through the API with actor + reason, never a seed or
/// background act (BILL-02 §12.1).
///
/// Scope existence is proven through ICommissionScopeDirectory before
/// any read or write for tenant/branch scope (the authoritative guard,
/// BILL-02 §3.2): unknown tenant/branch is 404 with no row and no
/// audit row; an unregistered/unavailable port fails closed with 503.
/// Platform-scope operations need no validation.
///
/// Platform reads/writes IgnoreQueryFilters only after the platform
/// permission guard and always with the explicit scope predicate the
/// route promised — never a bare cross-tenant scan.
/// </summary>
public sealed class CommissionRateService : ICommissionRateService
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this subscription operation.";
    private static readonly TimeSpan BackdateTolerance = TimeSpan.FromMinutes(5);

    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly ICommissionScopeDirectory? _scopeDirectory;
    private readonly ICommissionBranchDirectory? _branchDirectory;
    private readonly IValidator<SetCommissionRateRequest> _setValidator;
    private readonly IValidator<ClearCommissionRateRequest> _clearValidator;

    public CommissionRateService(SubscriptionDbContext db, IHttpContextAccessor http, TimeProvider time,
        ISubscriptionPermissionChecker? permissions = null,
        ICommissionScopeDirectory? scopeDirectory = null,
        ICommissionBranchDirectory? branchDirectory = null,
        IValidator<SetCommissionRateRequest>? setValidator = null,
        IValidator<ClearCommissionRateRequest>? clearValidator = null)
    {
        _db = db; _http = http; _time = time;
        _permissions = permissions; _scopeDirectory = scopeDirectory;
        _branchDirectory = branchDirectory;
        _setValidator = setValidator ?? new SetCommissionRateRequestValidator();
        _clearValidator = clearValidator ?? new ClearCommissionRateRequestValidator();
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

    /// <summary>One rate scope identity: exactly the scope's key columns
    /// are non-null, mirroring the table's scope-shape check.</summary>
    private readonly record struct RateScope(CommissionRateScope Scope, Guid? TenantId, Guid? BranchId)
    {
        public static RateScope Platform => new(CommissionRateScope.Platform, null, null);
        public static RateScope ForTenant(Guid tenantId) => new(CommissionRateScope.Tenant, tenantId, null);
        public static RateScope ForBranch(Guid tenantId, Guid branchId) => new(CommissionRateScope.Branch, tenantId, branchId);

        public string LockKey =>
            $"subscription:commission-rate:{Scope}:{TenantId?.ToString("N") ?? "-"}:{BranchId?.ToString("N") ?? "-"}";

        // Audit TenantId (BILL-02 §3.2): platform facts carry null so
        // they never enter a tenant's audit projection; tenant/branch
        // facts carry the route tenant (branch id rides in EntityId).
        public Guid? AuditTenantId => Scope == CommissionRateScope.Platform ? null : TenantId;

        public string AuditEntityId => Scope switch
        {
            CommissionRateScope.Platform => "platform",
            CommissionRateScope.Tenant => TenantId!.Value.ToString("N"),
            _ => $"{TenantId!.Value:N}:{BranchId!.Value:N}",
        };

        public string AuditOperation(bool set) =>
            $"commission.{Scope.ToString().ToLowerInvariant()}_rate_{(set ? "set" : "cleared")}";
    }

    // ------------------------------------------------------------------
    // Endpoint surface (#1-#9): thin scope adapters over the core below.
    // ------------------------------------------------------------------

    public Task<SubscriptionResult<CommissionRateStateDto>> GetDefaultRateAsync(CancellationToken ct = default)
        => GetStateAsync(RateScope.Platform, ct);
    public Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetDefaultRateHistoryAsync(int page, int pageSize, CancellationToken ct = default)
        => GetHistoryAsync(RateScope.Platform, page, pageSize, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> SetDefaultRateAsync(SetCommissionRateRequest request, CancellationToken ct = default)
        => SetRateAsync(RateScope.Platform, request, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> ClearDefaultRateAsync(ClearCommissionRateRequest request, CancellationToken ct = default)
        => ClearRateAsync(RateScope.Platform, request, ct);

    public Task<SubscriptionResult<CommissionRateStateDto>> GetTenantRateAsync(Guid tenantId, CancellationToken ct = default)
        => GetStateAsync(RateScope.ForTenant(tenantId), ct);
    public Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetTenantRateHistoryAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
        => GetHistoryAsync(RateScope.ForTenant(tenantId), page, pageSize, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> SetTenantRateAsync(Guid tenantId, SetCommissionRateRequest request, CancellationToken ct = default)
        => SetRateAsync(RateScope.ForTenant(tenantId), request, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> ClearTenantRateAsync(Guid tenantId, ClearCommissionRateRequest request, CancellationToken ct = default)
        => ClearRateAsync(RateScope.ForTenant(tenantId), request, ct);

    public Task<SubscriptionResult<CommissionRateStateDto>> GetBranchRateAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => GetStateAsync(RateScope.ForBranch(tenantId, branchId), ct);
    public Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetBranchRateHistoryAsync(Guid tenantId, Guid branchId, int page, int pageSize, CancellationToken ct = default)
        => GetHistoryAsync(RateScope.ForBranch(tenantId, branchId), page, pageSize, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> SetBranchRateAsync(Guid tenantId, Guid branchId, SetCommissionRateRequest request, CancellationToken ct = default)
        => SetRateAsync(RateScope.ForBranch(tenantId, branchId), request, ct);
    public Task<SubscriptionResult<CommissionRateChangeDto>> ClearBranchRateAsync(Guid tenantId, Guid branchId, ClearCommissionRateRequest request, CancellationToken ct = default)
        => ClearRateAsync(RateScope.ForBranch(tenantId, branchId), request, ct);

    /// <summary>BILL-11 branch directory: either money key
    /// (GuardReadAsync), tenant scope proven through the scope
    /// directory, id + name only from the branch directory
    /// port. Unregistered/throwing port fails closed 503 —
    /// never an empty list dressed as "no branches".</summary>
    public async Task<SubscriptionResult<IReadOnlyList<CommissionBranchDto>>>
        GetTenantBranchesAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await GuardReadAsync<IReadOnlyList<CommissionBranchDto>>(ct)
            is { } denied) return denied;
        if (await ValidateScopeAsync<IReadOnlyList<CommissionBranchDto>>(
                RateScope.ForTenant(tenantId), ct) is { } invalid)
            return invalid;
        if (_branchDirectory is null)
            return Fail<IReadOnlyList<CommissionBranchDto>>(
                "subscription.commission_scope_unverifiable",
                "The branch list is unavailable right now. Try again shortly.",
                503);
        try
        {
            var branches = await _branchDirectory.ListBranchesAsync(
                tenantId, ct);
            return SubscriptionResult<IReadOnlyList<CommissionBranchDto>>
                .Success(branches
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.BranchId)
                    .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<IReadOnlyList<CommissionBranchDto>>(
                "subscription.commission_scope_unverifiable",
                "The branch list is unavailable right now. Try again shortly.",
                503);
        }
    }

    // ------------------------------------------------------------------
    // Reads
    // ------------------------------------------------------------------

    private async Task<SubscriptionResult<CommissionRateStateDto>> GetStateAsync(RateScope scope, CancellationToken ct)
    {
        if (await GuardReadAsync<CommissionRateStateDto>(ct) is { } denied) return denied;
        if (await ValidateScopeAsync<CommissionRateStateDto>(scope, ct) is { } invalid) return invalid;
        var rows = await LoadLiveRowsAsync(scope, ct);
        return SubscriptionResult<CommissionRateStateDto>.Success(ToStateDto(scope, rows, UtcNow));
    }

    private async Task<SubscriptionResult<SubscriptionPage<CommissionRateDto>>> GetHistoryAsync(
        RateScope scope, int page, int pageSize, CancellationToken ct)
    {
        if (await GuardReadAsync<SubscriptionPage<CommissionRateDto>>(ct) is { } denied) return denied;
        if (await ValidateScopeAsync<SubscriptionPage<CommissionRateDto>>(scope, ct) is { } invalid) return invalid;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var now = UtcNow;
        var query = ScopeQuery(scope).AsNoTracking();
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.EffectiveFromUtc).ThenByDescending(x => x.CreatedAtUtc)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return SubscriptionResult<SubscriptionPage<CommissionRateDto>>.Success(
            new SubscriptionPage<CommissionRateDto>(
                rows.Select(x => ToDto(x, now)).ToList(), page, pageSize, total));
    }

    // ------------------------------------------------------------------
    // Writes (§3.3 state machine; all transitions under the scope lock
    // with state re-read inside the lock at lock-time now)
    // ------------------------------------------------------------------

    private async Task<SubscriptionResult<CommissionRateChangeDto>> SetRateAsync(
        RateScope scope, SetCommissionRateRequest request, CancellationToken ct)
    {
        if (await GuardWriteAsync<CommissionRateChangeDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionRateChangeDto>("subscription.validation", "Commission rate details are required.");
        if (await FirstValidationErrorAsync(_setValidator, request, ct) is { } validation)
            return Fail<CommissionRateChangeDto>("subscription.validation", validation);
        if (await ValidateScopeAsync<CommissionRateChangeDto>(scope, ct) is { } invalid) return invalid;

        return await ExecuteLockedWithRetryAsync(scope, async token =>
        {
            var now = UtcNow;
            var requested = request.EffectiveFromUtc is { } raw ? NormalizeUtc(raw) : (DateTime?)null;
            if (requested is { } past && past < now - BackdateTolerance)
                return Fail<CommissionRateChangeDto>("subscription.commission_rate_backdated",
                    "A commission rate cannot start in the past. Choose now or a future date; past orders keep the rate that applied when they completed.", 409);
            // Within the skew tolerance a past instant normalizes to now;
            // a future instant is a scheduled change.
            var future = requested is { } f && f > now;
            var effectiveFrom = future ? requested!.Value : now;
            var reason = request.Reason.Trim();

            var rows = await LoadLiveRowsAsync(scope, token);
            var (current, scheduled) = DeriveState(rows, now);

            if (!future)
            {
                // Natural dedupe (b): effective-now PUT at the current
                // rate changes nothing at any instant; a surviving
                // scheduled row is unaffected.
                if (current is not null && current.RatePercent == request.RatePercent)
                    return SubscriptionResult<CommissionRateChangeDto>.Success(
                        ToChangeDto(scope, rows, now, changed: false));

                var previous = current;
                if (current is not null) CloseOrCancel(current, now);
                // The scheduled successor SURVIVES unchanged: the new
                // row is an interim rate [now, scheduledFrom).
                var inserted = Insert(scope, request.RatePercent, now, scheduled?.EffectiveFromUtc, reason, now);
                rows.Add(inserted);
                StageAudit(scope, set: true,
                    $"before {(previous is null ? "no rate" : Percent(previous.RatePercent))}, "
                    + $"after {Percent(request.RatePercent)} from {Instant(now)}, "
                    + (scheduled is null
                        ? "no scheduled change"
                        : $"scheduled {Percent(scheduled.RatePercent)} from {Instant(scheduled.EffectiveFromUtc)} still set"),
                    reason, now);
                return SubscriptionResult<CommissionRateChangeDto>.Success(
                    ToChangeDto(scope, rows, now, changed: true));
            }

            // Future PUT.
            // Natural dedupe (a): identical to the existing scheduled row.
            if (scheduled is not null && scheduled.RatePercent == request.RatePercent
                && scheduled.EffectiveFromUtc == effectiveFrom)
                return SubscriptionResult<CommissionRateChangeDto>.Success(
                    ToChangeDto(scope, rows, now, changed: false));
            // Natural dedupe (c): no scheduled row and the rate equals
            // the current rate — nothing would change at From. (With a
            // different scheduled row this is NOT a no-op: it cancels
            // that scheduled change, below.)
            if (scheduled is null && current is not null && current.RatePercent == request.RatePercent)
                return SubscriptionResult<CommissionRateChangeDto>.Success(
                    ToChangeDto(scope, rows, now, changed: false));

            var replaced = scheduled;
            if (scheduled is not null) scheduled.CancelledAtUtc = now;
            // Predecessor adjustment: the current row (never the old
            // scheduled row) now ends at the new From. Legal only while
            // that boundary is future — effectiveFrom > now guarantees it.
            if (current is not null) current.EffectiveToUtc = effectiveFrom;
            var scheduledRow = Insert(scope, request.RatePercent, effectiveFrom, null, reason, now);
            rows.Add(scheduledRow);
            StageAudit(scope, set: true,
                $"before {(current is null ? "no rate" : Percent(current.RatePercent))}, "
                + $"after {Percent(request.RatePercent)} from {Instant(effectiveFrom)}"
                + (replaced is null
                    ? ", no scheduled change replaced"
                    : $", replaced scheduled {Percent(replaced.RatePercent)} from {Instant(replaced.EffectiveFromUtc)}"),
                reason, now);
            return SubscriptionResult<CommissionRateChangeDto>.Success(
                ToChangeDto(scope, rows, now, changed: true));
        }, ct);
    }

    private async Task<SubscriptionResult<CommissionRateChangeDto>> ClearRateAsync(
        RateScope scope, ClearCommissionRateRequest request, CancellationToken ct)
    {
        if (await GuardWriteAsync<CommissionRateChangeDto>(ct) is { } denied) return denied;
        if (request is null)
            return Fail<CommissionRateChangeDto>("subscription.validation", "A reason is required for clearing a commission rate.");
        // Reason validated even for a no-op clear (§3.3).
        if (await FirstValidationErrorAsync(_clearValidator, request, ct) is { } validation)
            return Fail<CommissionRateChangeDto>("subscription.validation", validation);
        if (await ValidateScopeAsync<CommissionRateChangeDto>(scope, ct) is { } invalid) return invalid;

        return await ExecuteLockedWithRetryAsync(scope, async token =>
        {
            var now = UtcNow;
            var rows = await LoadLiveRowsAsync(scope, token);
            var (current, scheduled) = DeriveState(rows, now);
            if (current is null && scheduled is null)
            {
                // Idempotent no-op: known scope, nothing set. No audit
                // row — no mutation occurred. 404 stays reserved for an
                // unknown tenant/branch.
                return SubscriptionResult<CommissionRateChangeDto>.Success(
                    ToChangeDto(scope, rows, now, changed: false));
            }
            if (current is not null) CloseOrCancel(current, now);
            if (scheduled is not null) scheduled.CancelledAtUtc = now;
            StageAudit(scope, set: false,
                "cleared "
                + string.Join(" and ", new[]
                {
                    current is null ? null : $"current {Percent(current.RatePercent)}",
                    scheduled is null ? null : $"scheduled {Percent(scheduled.RatePercent)} from {Instant(scheduled.EffectiveFromUtc)}",
                }.Where(x => x is not null)),
                request.Reason.Trim(), now);
            return SubscriptionResult<CommissionRateChangeDto>.Success(
                ToChangeDto(scope, rows, now, changed: true));
        }, ct);
    }

    // ------------------------------------------------------------------
    // State derivation and row helpers
    // ------------------------------------------------------------------

    /// <summary>Platform path: IgnoreQueryFilters behind the platform
    /// guard, always with the explicit scope predicate (§3.2).</summary>
    private IQueryable<CommissionRate> ScopeQuery(RateScope scope)
        => _db.CommissionRates.IgnoreQueryFilters()
            .Where(x => x.Scope == scope.Scope && x.TenantId == scope.TenantId && x.BranchId == scope.BranchId);

    private async Task<List<CommissionRate>> LoadLiveRowsAsync(RateScope scope, CancellationToken ct)
        => await ScopeQuery(scope)
            .Where(x => x.CancelledAtUtc == null)
            .OrderBy(x => x.EffectiveFromUtc)
            .ToListAsync(ct);

    /// <summary>Derived states (§3.3): current governs now, scheduled
    /// starts in the future; ended rows are history. At most one of
    /// each exists by construction; latest/earliest wins defensively.</summary>
    private static (CommissionRate? Current, CommissionRate? Scheduled) DeriveState(
        IReadOnlyList<CommissionRate> liveRows, DateTime now)
    {
        var current = liveRows
            .Where(x => x.EffectiveFromUtc <= now && (x.EffectiveToUtc is null || x.EffectiveToUtc > now))
            .OrderByDescending(x => x.EffectiveFromUtc).FirstOrDefault();
        var scheduled = liveRows
            .Where(x => x.EffectiveFromUtc > now)
            .OrderBy(x => x.EffectiveFromUtc).FirstOrDefault();
        return (current, scheduled);
    }

    private static string StateOf(CommissionRate row, DateTime now)
        => row.CancelledAtUtc is not null ? "Cancelled"
            : row.EffectiveFromUtc > now ? "Scheduled"
            : row.EffectiveToUtc is null || row.EffectiveToUtc > now ? "Current"
            : "Ended";

    /// <summary>Zero-length guard (§3.3): closing at an instant at or
    /// before the row's From (same-tick create-then-replace) cancels it
    /// instead of writing To &lt;= From.</summary>
    private static void CloseOrCancel(CommissionRate row, DateTime now)
    {
        if (now <= row.EffectiveFromUtc) row.CancelledAtUtc = now;
        else row.EffectiveToUtc = now;
    }

    private CommissionRate Insert(RateScope scope, decimal ratePercent, DateTime fromUtc,
        DateTime? toUtc, string reason, DateTime now)
    {
        var row = new CommissionRate
        {
            Id = Guid.NewGuid(),
            Scope = scope.Scope,
            TenantId = scope.TenantId,
            BranchId = scope.BranchId,
            RatePercent = ratePercent,
            EffectiveFromUtc = fromUtc,
            EffectiveToUtc = toUtc,
            Reason = reason,
            CreatedBy = ActorId,
            CreatedAtUtc = now,
        };
        _db.CommissionRates.Add(row);
        return row;
    }

    private static CommissionRateDto ToDto(CommissionRate row, DateTime now)
        => new(row.Id, row.RatePercent, row.EffectiveFromUtc, row.EffectiveToUtc,
            row.CancelledAtUtc, StateOf(row, now), row.Reason, row.CreatedBy, row.CreatedAtUtc);

    private static CommissionRateStateDto ToStateDto(RateScope scope, List<CommissionRate> liveRows, DateTime now)
    {
        var (current, scheduled) = DeriveState(
            liveRows.Where(x => x.CancelledAtUtc is null).ToList(), now);
        return new CommissionRateStateDto(scope.Scope.ToString(), scope.TenantId, scope.BranchId,
            current is null ? null : ToDto(current, now),
            scheduled is null ? null : ToDto(scheduled, now));
    }

    private static CommissionRateChangeDto ToChangeDto(
        RateScope scope, List<CommissionRate> liveRows, DateTime now, bool changed)
    {
        var state = ToStateDto(scope, liveRows, now);
        return new CommissionRateChangeDto(state.Scope, state.TenantId, state.BranchId,
            state.Current, state.Scheduled, changed);
    }

    // ------------------------------------------------------------------
    // Guards, scope validation, audit, locking
    // ------------------------------------------------------------------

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

    /// <summary>The authoritative scope guard (§3.2): tenant existence,
    /// then branch↔tenant pairing, bool-only through the port. Unknown
    /// scope is 404 before any read/write (no orphan row, no audit);
    /// an absent or failing port fails closed with 503.</summary>
    private async Task<SubscriptionResult<T>?> ValidateScopeAsync<T>(RateScope scope, CancellationToken ct)
    {
        if (scope.Scope == CommissionRateScope.Platform) return null;
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business/branch check is unavailable right now, so the commission rate was not changed. Try again shortly.", 503);
        try
        {
            if (!await _scopeDirectory.TenantExistsAsync(scope.TenantId!.Value, ct))
                return Fail<T>("subscription.tenant_not_found", "That business was not found.", 404);
            if (scope.Scope == CommissionRateScope.Branch
                && !await _scopeDirectory.BranchBelongsToTenantAsync(scope.TenantId.Value, scope.BranchId!.Value, ct))
                return Fail<T>("subscription.branch_not_found", "That branch was not found for this business.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business/branch check is unavailable right now, so the commission rate was not changed. Try again shortly.", 503);
        }
        return null;
    }

    /// <summary>Exactly one audit row per mutation, same transaction
    /// (Invariant 8): before/after facts plus the operator's reason.
    /// The reason text is platform-internal — the tenant audit
    /// projection nulls it for commission.* operations (§10.3).</summary>
    private void StageAudit(RateScope scope, bool set, string facts, string reason, DateTime now)
    {
        var text = $"{facts}. Reason: {reason}";
        _db.AuditLogs.Add(new SubscriptionAuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = scope.AuditTenantId,
            Operation = scope.AuditOperation(set),
            EntityType = "commission-rate",
            EntityId = scope.AuditEntityId,
            ActorId = ActorId,
            Reason = text.Length <= 500 ? text : text[..500],
            OccurredAtUtc = now,
        });
    }

    /// <summary>Per-scope advisory lock + transaction (the module's
    /// ExecuteWithAdvisoryLockAsync shape): concurrent identical PUTs
    /// serialize on PostgreSQL and the loser re-reads state inside the
    /// lock and dedupes — never a duplicate version, never a 500. One
    /// retry covers a unique-index race on providers without advisory
    /// locks; the retry re-reads and dedupes the same way.</summary>
    private async Task<SubscriptionResult<CommissionRateChangeDto>> ExecuteLockedWithRetryAsync(
        RateScope scope,
        Func<CancellationToken, Task<SubscriptionResult<CommissionRateChangeDto>>> work,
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
                        if (_db.Database.ProviderName == NpgsqlProviderName)
                        {
                            await _db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_xact_lock(hashtextextended({scope.LockKey}, 0))", ct);
                        }
                        var result = await work(ct);
                        if (!result.IsSuccess)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            return result;
                        }
                        await _db.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        return result;
                    }
                    catch
                    {
                        // Clear before the rethrow reaches either the
                        // execution strategy's own retry (which re-runs
                        // this delegate) or the unique-violation retry
                        // below: staged inserts/closes from the failed
                        // attempt must not ride into the next attempt
                        // or linger on a reused context after a
                        // propagated failure.
                        try { await tx.RollbackAsync(ct); }
                        finally { _db.ChangeTracker.Clear(); }
                        throw;
                    }
                });
            }
            catch (DbUpdateException ex) when (attempt == 0 && IsUniqueViolation(ex))
            {
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return Fail<CommissionRateChangeDto>("subscription.concurrency_conflict",
                    "The commission rate changed concurrently; reload before saving again.", 409);
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: "23505" })
                return true;
        return false;
    }

    private static async Task<string?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        return validation.IsValid ? null : validation.Errors[0].ErrorMessage;
    }

    /// <summary>The API effective instant is a UTC timestamp (§3.3): a
    /// zoned value converts, an unzoned value is read as UTC (never
    /// server-local — the FE converts its Karachi date pick to UTC).</summary>
    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static string Percent(decimal rate)
        => rate.ToString("0.####", CultureInfo.InvariantCulture) + "%";

    private static string Instant(DateTime utc)
        => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);
}

/// <summary>One resolved commission rate: the percent, which level
/// supplied it (Branch | Tenant | PlanVersion | Platform — the §9
/// vocabulary; the plan leg is a pinned plan VERSION, never a plan in
/// the abstract), and the rate row identity/interval when a table row
/// supplied it (null for the plan leg). A null resolution means no
/// rate anywhere: an exception, never silent 0%.</summary>
public sealed record CommissionRateResolution(decimal RatePercent, string Source,
    Guid? RateId, DateTime? EffectiveFromUtc, DateTime? EffectiveToUtc);

/// <summary>
/// Rate resolution (BILL-02 §3.2) for BILL-04 accrual and previews:
/// Branch → Tenant → pinned plan version column → Platform, first hit
/// wins including explicit 0%, as at the given instant (order
/// completion). The plan leg uses the PlanVersionId captured for the
/// order, never the subscription's current pinned version. All table
/// legs are read in ONE query; on PostgreSQL the plan leg joins the
/// same REPEATABLE READ snapshot when the caller is not already in a
/// transaction, so scopes from different instants cannot tear. The
/// pinned published version is immutable in any case.
///
/// Trusted internal caller only: this resolver performs no permission
/// check — the calling service authorizes (platform guard for
/// previews, system scope for accrual). It IgnoreQueryFilters with
/// explicit tenant/branch/scope predicates, per §3.2. Caller
/// conditions (the no-guard stance is deliberate, BILL-03 review):
/// the caller must validate that branchId belongs to tenantId before
/// passing it (through ICommissionScopeDirectory on request paths;
/// the accrual path trusts the Orders fact pairing) — the resolver
/// trusts the pairing and never 404s — and the caller must never
/// expose the resolution chain tenant-side: a tenant surface gets
/// only its own effective rate and source label, never the other
/// legs' values and never a rate Reason.
/// </summary>
public sealed class CommissionRateResolver
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private readonly SubscriptionDbContext _db;

    public CommissionRateResolver(SubscriptionDbContext db) => _db = db;

    public async Task<CommissionRateResolution?> ResolveAsync(
        Guid tenantId, Guid? branchId, Guid? planVersionId, DateTime atUtc,
        CancellationToken ct = default)
        => (await ResolveChainAsync(tenantId, branchId, planVersionId, atUtc, ct)).Resolution;

    /// <summary>The full inheritance chain at the instant (BILL-04
    /// effective-rate preview, endpoint #10): every leg with its
    /// state (Set | Inherit | Missing) plus the winning resolution.
    /// Same snapshot discipline as ResolveAsync — the preview can
    /// never show a chain torn across instants. Platform-only
    /// surface: callers must never expose other legs tenant-side.</summary>
    public async Task<CommissionRateChain> ResolveChainAsync(
        Guid tenantId, Guid? branchId, Guid? planVersionId, DateTime atUtc,
        CancellationToken ct = default)
    {
        var at = atUtc.Kind == DateTimeKind.Utc ? atUtc
            : atUtc.Kind == DateTimeKind.Local ? atUtc.ToUniversalTime()
            : DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);

        if (_db.Database.ProviderName == NpgsqlProviderName && _db.Database.CurrentTransaction is null)
        {
            var strategy = _db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(
                    IsolationLevel.RepeatableRead, ct);
                var result = await ResolveCoreAsync(tenantId, branchId, planVersionId, at, ct);
                await tx.CommitAsync(ct);
                return result;
            });
        }
        return await ResolveCoreAsync(tenantId, branchId, planVersionId, at, ct);
    }

    private async Task<CommissionRateChain> ResolveCoreAsync(
        Guid tenantId, Guid? branchId, Guid? planVersionId, DateTime at, CancellationToken ct)
    {
        // One query for every table leg, explicit predicates per leg.
        var rows = await _db.CommissionRates.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CancelledAtUtc == null
                && x.EffectiveFromUtc <= at
                && (x.EffectiveToUtc == null || x.EffectiveToUtc > at)
                && ((branchId != null && x.Scope == CommissionRateScope.Branch
                        && x.TenantId == tenantId && x.BranchId == branchId)
                    || (x.Scope == CommissionRateScope.Tenant && x.TenantId == tenantId)
                    || x.Scope == CommissionRateScope.Platform))
            // Deterministic leg pick even if history were corrupt:
            // the latest-starting row containing the instant wins.
            .OrderByDescending(x => x.EffectiveFromUtc)
            .ToListAsync(ct);

        var branch = rows.FirstOrDefault(x => x.Scope == CommissionRateScope.Branch);
        var tenant = rows.FirstOrDefault(x => x.Scope == CommissionRateScope.Tenant);
        var platform = rows.FirstOrDefault(x => x.Scope == CommissionRateScope.Platform);

        decimal? planRate = null;
        if (planVersionId is { } versionId)
        {
            // Published versions only: a draft version's rate is an
            // unpublished intention and an unknown id is no leg at
            // all — both fall through to the platform leg below,
            // exactly as a published version with a null rate does.
            // (A captured pinned version is published by construction;
            // this keeps a stray/draft id from ever pricing an order.)
            planRate = await _db.PlanVersions.AsNoTracking()
                .Where(x => x.Id == versionId && x.Status == PlanStatus.Published)
                .Select(x => x.CommissionRatePercent)
                .FirstOrDefaultAsync(ct);
        }

        var legs = new List<CommissionRateLegDto>();
        if (branchId is not null)
            legs.Add(Leg("Branch", branch));
        legs.Add(Leg("Tenant", tenant));
        legs.Add(planRate is { } pr
            ? new CommissionRateLegDto("PlanVersion", "Set", pr, null, null, null)
            : new CommissionRateLegDto("PlanVersion", "Inherit", null, null, null, null));
        legs.Add(platform is null
            ? new CommissionRateLegDto("Platform", "Missing", null, null, null, null)
            : Leg("Platform", platform));

        // First hit wins, explicit 0% included.
        var resolution =
            branch is not null ? new CommissionRateResolution(branch.RatePercent, "Branch",
                branch.Id, branch.EffectiveFromUtc, branch.EffectiveToUtc)
            : tenant is not null ? new CommissionRateResolution(tenant.RatePercent, "Tenant",
                tenant.Id, tenant.EffectiveFromUtc, tenant.EffectiveToUtc)
            : planRate is { } rate ? new CommissionRateResolution(rate, "PlanVersion", null, null, null)
            : platform is not null ? new CommissionRateResolution(platform.RatePercent, "Platform",
                platform.Id, platform.EffectiveFromUtc, platform.EffectiveToUtc)
            : null;
        return new CommissionRateChain(legs, resolution);

        static CommissionRateLegDto Leg(string level, CommissionRate? row)
            => row is null
                ? new CommissionRateLegDto(level, "Inherit", null, null, null, null)
                : new CommissionRateLegDto(level, "Set", row.RatePercent, row.Id,
                    row.EffectiveFromUtc, row.EffectiveToUtc);
    }
}

/// <summary>Every inheritance leg at an instant plus the winning
/// resolution (null = missing everywhere, an exception — never
/// silent 0%).</summary>
public sealed record CommissionRateChain(
    IReadOnlyList<CommissionRateLegDto> Legs, CommissionRateResolution? Resolution);
