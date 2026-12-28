using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Platform commission statement reads + shadow preview
/// (BILL-06 endpoints #13, #14, #22, D-174), the BILL-07
/// writes (generate-due #15, stranded-credit conversion #23)
/// and the trusted internal generator surface. Dedicated
/// Commission* service, never a SubscriptionService partial.
///
/// Reads require platform.subscriptions.manage OR
/// platform.commission.manage, re-checked here (D-030), fail
/// closed when actor/checker is absent; tenant scope is proven
/// through ICommissionScopeDirectory where a tenant id is
/// supplied (unknown = 404, unverifiable = 503, no read).
/// Cross-tenant statement list predicates on its optional
/// tenantId filter and page bounds (§3.2 platform-read rule).
/// Preview is non-claiming: it stamps nothing, issues nothing,
/// and shadow rows are never claimed or tenant-visible.
/// </summary>
public sealed class CommissionStatementService
    : ICommissionStatementService, ICommissionStatementGenerator
{
    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage =
        "The current user does not have permission to perform this subscription operation.";

    private readonly SubscriptionDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly ICommissionScopeDirectory? _scopeDirectory;
    private readonly TimeProvider _time;
    private readonly CommissionAccrualCore _core;
    private readonly CommissionStatementEngine _engine;

    public CommissionStatementService(SubscriptionDbContext db, IHttpContextAccessor http,
        TimeProvider time, ISubscriptionPermissionChecker? permissions = null,
        ICommissionScopeDirectory? scopeDirectory = null,
        IFeatureFlagEvaluator? flags = null, ICommissionOrderFactsPort? facts = null,
        ICommissionRefundFactsPort? refundFacts = null)
    {
        _db = db;
        _http = http;
        _permissions = permissions;
        _scopeDirectory = scopeDirectory;
        _time = time;
        _core = new CommissionAccrualCore(db, time, flags, facts,
            refundFacts: refundFacts);
        _engine = new CommissionStatementEngine(db, time, flags, facts, refundFacts);
    }

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    public async Task<SubscriptionResult<SubscriptionPage<CommissionStatementDto>>>
        ListStatementsAsync(Guid? tenantId, int page, int pageSize,
            CancellationToken ct = default)
    {
        if (await GuardReadAsync<SubscriptionPage<CommissionStatementDto>>(ct) is { } denied)
            return denied;
        if (tenantId is { } tenant
            && await ValidateTenantAsync<SubscriptionPage<CommissionStatementDto>>(
                tenant, ct) is { } invalid)
            return invalid;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.CommissionStatements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => tenantId == null || x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.PeriodEndUtc).ThenByDescending(x => x.IssuedAtUtc)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return SubscriptionResult<SubscriptionPage<CommissionStatementDto>>.Success(
            new SubscriptionPage<CommissionStatementDto>(
                rows.Select(CommissionStatementCore.ToDto).ToList(),
                page, pageSize, total));
    }

    public async Task<SubscriptionResult<CommissionStatementDetailDto>> GetStatementAsync(
        Guid statementId, CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionStatementDetailDto>(ct) is { } denied)
            return denied;
        var statement = await _db.CommissionStatements.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == statementId, ct);
        if (statement is null)
            return Fail<CommissionStatementDetailDto>(
                "subscription.commission_statement_not_found",
                "That commission statement was not found.", 404);
        // BILL-11 perf: bands aggregate set-based over the
        // claimed set instead of loading every claimed accrual.
        // BranchName stays null here; the Integration endpoint
        // composes it (degrading to null on enrichment failure).
        var bands = (await CommissionStatementCore.StatementBandsAsync(
                _db, statement.TenantId, statement.Id,
                ignoreFilters: true, ct))
            .Select(band => new CommissionStatementBandDto(
                band.BranchId, band.RatePercent, band.RateSource,
                band.OrderTotal, band.OrderCount, band.CommissionAmount))
            .ToList();
        var adjustments = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.TenantId == statement.TenantId
                && x.StatementId == statement.Id)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        return SubscriptionResult<CommissionStatementDetailDto>.Success(
            new CommissionStatementDetailDto(
                CommissionStatementCore.ToDto(statement),
                bands,
                adjustments.Select(CommissionAccrualCore.ToDto).ToList()));
    }

    public async Task<SubscriptionResult<CommissionPreviewDto>> PreviewAsync(
        Guid tenantId, string mode, CancellationToken ct = default)
    {
        if (await GuardReadAsync<CommissionPreviewDto>(ct) is { } denied) return denied;
        if (mode is not (CommissionEnablementModes.Shadow
                or CommissionEnablementModes.Live))
            return Fail<CommissionPreviewDto>("subscription.validation",
                "Preview mode must be Shadow or Live.");
        if (await ValidateTenantAsync<CommissionPreviewDto>(tenantId, ct) is { } invalid)
            return invalid;
        return SubscriptionResult<CommissionPreviewDto>.Success(
            await _engine.PreviewAsync(tenantId, mode, ct));
    }

    // ------------------------------------------------------------------
    // BILL-07 writes (#15 generate-due, #23 conversion)
    // ------------------------------------------------------------------

    public async Task<SubscriptionResult<CommissionGenerateDueDto>> GenerateDueAsync(
        Guid tenantId, CommissionGenerateDueRequest request,
        CancellationToken ct = default)
    {
        if (await GuardWriteAsync<CommissionGenerateDueDto>(ct) is { } denied)
            return denied;
        if (request.IdempotencyKey is { Length: > 120 })
            return Fail<CommissionGenerateDueDto>("subscription.validation",
                "Idempotency key is too long.");
        if (request.Force && !request.Final)
            return Fail<CommissionGenerateDueDto>("subscription.validation",
                "Force applies to a final statement only.");
        if (request.Force && string.IsNullOrWhiteSpace(request.Reason))
            return Fail<CommissionGenerateDueDto>("subscription.validation",
                "Forcing a final statement past open exceptions needs a reason.");
        if (request.Reason is { Length: > 500 })
            return Fail<CommissionGenerateDueDto>("subscription.validation",
                "Reason is too long.");
        if (await ValidateTenantAsync<CommissionGenerateDueDto>(tenantId, ct)
                is { } invalid)
            return invalid;

        var result = request.Final
            ? await _engine.GenerateFinalAsync(tenantId, ActorId,
                request.Force, request.Reason?.Trim(), ct)
            : await _engine.GenerateDueAsync(tenantId, ActorId, ct);

        // Flag-off is a refusal, not an empty success (§7.2): the
        // dark feature must not look like "nothing due". Nothing
        // was claimed or issued (the engine checks the flag
        // before the pending-issuance drain).
        if (result.BlockedReason == "subscription.commission_disabled")
            return Fail<CommissionGenerateDueDto>(
                "subscription.commission_disabled",
                "Commission billing is not switched on for this business, "
                + "so no statement was generated.", 409);

        // Concurrent/repeated loser shape (§7.2.6): this call
        // created nothing, so answer with the statements already
        // standing for the tenant's due periods (latest final for
        // a final pass, latest canonical slices otherwise) —
        // never a second statement/invoice, never a bare empty
        // that reads as "nothing exists".
        var existing = new List<CommissionStatementDto>();
        if (result.Generated.Count == 0 && result.BlockedReason is null)
        {
            // BILL-08: a final pass filters to final kinds BEFORE
            // taking one — taking the latest statement overall
            // first answered empty whenever a canonical slice was
            // newer than the standing final. A backlog-drain-only
            // pass (Generated empty, BacklogIssued > 0) surfaces
            // the drained statement here with Changed=true.
            var rows = await _db.CommissionStatements.IgnoreQueryFilters()
                .AsNoTracking().Where(x => x.TenantId == tenantId
                    && (!request.Final
                        || x.Kind != CommissionStatementKinds.Canonical))
                .OrderByDescending(x => x.PeriodEndUtc)
                .ThenByDescending(x => x.IssuedAtUtc).ThenByDescending(x => x.Id)
                .Take(request.Final ? 1 : 12).ToListAsync(ct);
            existing = rows.OrderBy(x => x.PeriodStartUtc)
                .Select(CommissionStatementCore.ToDto).ToList();
        }

        return SubscriptionResult<CommissionGenerateDueDto>.Success(
            new CommissionGenerateDueDto(result.Generated, existing,
                result.SkippedZeroCount, result.FinalStatement,
                result.BlockedReason,
                Changed: result.Generated.Count > 0 || result.BacklogIssued > 0));
    }

    public async Task<SubscriptionResult<CommissionCreditConversionDto>>
        ConvertCommissionCreditAsync(Guid tenantId,
            CommissionCreditConversionRequest request,
            CancellationToken ct = default)
    {
        // Both keys, fresh in the service layer (§8.5.4): the
        // endpoint filter requires one, this re-check is the
        // contract (D-030).
        if (ActorId is null || _permissions is null
            || !await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformManage, ct)
            || !await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct))
            return Fail<CommissionCreditConversionDto>(ForbiddenCode,
                ForbiddenMessage, 403);
        if (request.Amount <= 0 || decimal.Round(request.Amount, 2) != request.Amount)
            return Fail<CommissionCreditConversionDto>("subscription.validation",
                "Amount must be more than zero with at most two decimal places.");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            return Fail<CommissionCreditConversionDto>("subscription.validation",
                "A reason is required (500 characters at most).");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)
            || request.IdempotencyKey.Length > 120)
            return Fail<CommissionCreditConversionDto>("subscription.validation",
                "An idempotency key is required (120 characters at most).");
        if (await ValidateTenantAsync<CommissionCreditConversionDto>(tenantId, ct)
                is { } invalid)
            return invalid;

        var reason = request.Reason.Trim();
        var fingerprint = ConversionFingerprint(tenantId, request.Amount, reason);
        var now = _time.GetUtcNow().UtcDateTime;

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
                        if (_db.Database.ProviderName
                                == CommissionAccrualCore.NpgsqlProviderName)
                        {
                            // BILL-08: enablement lock BEFORE the
                            // money lock — the generation claim's
                            // order. The stranded check below reads
                            // enablement state; under the money lock
                            // alone a concurrent enable (enablement
                            // lock) could open a Live interval while
                            // conversion judged the credit stranded
                            // and paid it back under a live tenant.
                            var enablementKey =
                                $"subscription:commission-enablement:{tenantId:N}";
                            await _db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_xact_lock(hashtextextended({enablementKey}, 0))",
                                ct);
                            var moneyKey = $"subscription:tenant:{tenantId:N}";
                            await _db.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_xact_lock(hashtextextended({moneyKey}, 0))",
                                ct);
                        }

                        // Idempotent replay inside the money lock:
                        // same key + same fingerprint returns the
                        // original act; different fingerprint is a
                        // conflict, never a second conversion.
                        var prior = await _db.MoneyCorrections
                            .IgnoreQueryFilters().AsNoTracking()
                            .FirstOrDefaultAsync(x => x.TenantId == tenantId
                                && x.IdempotencyKey == request.IdempotencyKey, ct);
                        if (prior is not null)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            if (prior.Kind
                                    != MoneyCorrectionKind.CommissionCreditRefunded
                                || prior.IdempotencyFingerprint != fingerprint)
                                return Fail<CommissionCreditConversionDto>(
                                    "subscription.idempotency_conflict",
                                    "That idempotency key was already used "
                                    + "for a different request.", 409);
                            var priorApps = await _db.CommissionCreditApplications
                                .IgnoreQueryFilters().AsNoTracking()
                                .Where(x => x.MoneyCorrectionId == prior.Id)
                                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                                .ToListAsync(ct);
                            var balanceAfter = await CommissionStatementCore
                                .CommissionCreditBalanceAsync(_db, tenantId, ct);
                            return SubscriptionResult<CommissionCreditConversionDto>
                                .Success(new CommissionCreditConversionDto(
                                    ToCorrectionDto(prior), prior.Amount,
                                    balanceAfter, Changed: false,
                                    priorApps.Select(ToApplicationDto).ToList()));
                        }

                        // Stranded only: an open Live interval can
                        // still spend the credit on future bills.
                        var liveOpen = await _db.CommissionEnablements
                            .IgnoreQueryFilters().AsNoTracking()
                            .AnyAsync(x => x.TenantId == tenantId
                                && x.Mode == CommissionEnablementModes.Live
                                && x.ToUtc == null, ct);
                        if (liveOpen)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            return Fail<CommissionCreditConversionDto>(
                                "subscription.commission_credit_not_stranded",
                                "Commission is still live for this business, "
                                + "so its credit will offset future commission "
                                + "bills and cannot be paid back yet.", 409);
                        }

                        var sources = await CommissionStatementCore
                            .CommissionCreditSourcesAsync(_db, tenantId, ct);
                        var balance = sources.Sum(x => x.Available);
                        if (request.Amount > balance)
                        {
                            await tx.RollbackAsync(ct);
                            _db.ChangeTracker.Clear();
                            return Fail<CommissionCreditConversionDto>(
                                "subscription.commission_credit_insufficient",
                                $"Only {CommissionAccrualCore.Money(balance)} of "
                                + "commission credit is available to pay back.",
                                409);
                        }

                        var latestEpisode = await _db.Subscriptions
                            .IgnoreQueryFilters().AsNoTracking()
                            .Where(x => x.TenantId == tenantId)
                            .OrderByDescending(x => x.StartsAtUtc)
                            .ThenByDescending(x => x.Id)
                            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);

                        var correction = new SubscriptionMoneyCorrection
                        {
                            Id = Guid.NewGuid(), TenantId = tenantId,
                            SubscriptionId = latestEpisode,
                            InvoiceId = null, PaymentId = null,
                            Kind = MoneyCorrectionKind.CommissionCreditRefunded,
                            Amount = request.Amount, Currency = "PKR", Days = 0,
                            Reason = reason,
                            Before = "Commission credit balance "
                                + CommissionAccrualCore.Money(balance),
                            After = "Commission credit balance "
                                + CommissionAccrualCore.Money(
                                    balance - request.Amount)
                                + "; paid back to the business outside the system",
                            ActorId = ActorId, CreatedAtUtc = now,
                            IdempotencyKey = request.IdempotencyKey,
                            IdempotencyFingerprint = fingerprint,
                        };
                        _db.MoneyCorrections.Add(correction);
                        await _db.SaveChangesAsync(ct);

                        var remaining = request.Amount;
                        var applications = new List<CommissionCreditApplication>();
                        foreach (var (creditId, available) in sources)
                        {
                            if (remaining <= 0) break;
                            var take = Math.Min(available, remaining);
                            var application = new CommissionCreditApplication
                            {
                                Id = Guid.NewGuid(), TenantId = tenantId,
                                CreditId = creditId, StatementId = null,
                                InvoiceId = null,
                                MoneyCorrectionId = correction.Id,
                                Amount = take, CreatedAtUtc = now,
                            };
                            applications.Add(application);
                            _db.CommissionCreditApplications.Add(application);
                            remaining -= take;
                        }
                        _core.StageAudit(tenantId, "commission.credit_converted",
                            "commission-credit", correction.Id.ToString("N"),
                            ActorId,
                            $"Stranded commission credit "
                            + $"{CommissionAccrualCore.Money(request.Amount)} "
                            + $"converted to a recorded cash refund; balance "
                            + $"{CommissionAccrualCore.Money(balance)} to "
                            + $"{CommissionAccrualCore.Money(balance - request.Amount)}",
                            reason, now);
                        await _db.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        _db.ChangeTracker.Clear();
                        return SubscriptionResult<CommissionCreditConversionDto>
                            .Success(new CommissionCreditConversionDto(
                                ToCorrectionDto(correction), request.Amount,
                                balance - request.Amount, Changed: true,
                                applications.Select(ToApplicationDto).ToList()));
                    }
                    catch
                    {
                        try { await tx.RollbackAsync(ct); }
                        finally { _db.ChangeTracker.Clear(); }
                        throw;
                    }
                });
            }
            catch (Exception ex) when (attempt == 0
                && CommissionAccrualCore.IsRetryableRace(ex))
            {
                // Partial-unique idempotency race: the winner's row
                // is now visible; re-enter and replay/conflict.
                _db.ChangeTracker.Clear();
            }
        }
    }

    private static string ConversionFingerprint(Guid tenantId, decimal amount,
        string reason)
    {
        var payload = string.Join("|", tenantId.ToString("N"),
            amount.ToString("0.00", CultureInfo.InvariantCulture), "PKR",
            reason);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    private static MoneyCorrectionDto ToCorrectionDto(SubscriptionMoneyCorrection r)
        => new(r.Id, r.TenantId, r.InvoiceId, r.PaymentId, r.Kind, r.Amount,
            r.Currency, r.Days, r.Reason, r.Before, r.After, r.ActorId,
            r.CreatedAtUtc);

    private static CommissionCreditApplicationDto ToApplicationDto(
        CommissionCreditApplication a)
        => new(a.Id, a.CreditId, a.StatementId, a.InvoiceId,
            a.MoneyCorrectionId, a.Amount, a.CreatedAtUtc);

    private async Task<SubscriptionResult<T>?> GuardWriteAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    // Trusted generator surface: no permission check here —
    // callers authorize first (enablement close, BILL-07
    // generate-due endpoint/lifecycle). See the interface doc.
    public Task<CommissionGenerationResult> GenerateDueAsync(
        Guid tenantId, Guid? actorId, CancellationToken ct = default)
        => _engine.GenerateDueAsync(tenantId, actorId, ct);

    public Task<CommissionGenerationResult> GenerateFinalAsync(
        Guid tenantId, Guid? actorId, bool force, string? reason,
        CancellationToken ct = default)
        => _engine.GenerateFinalAsync(tenantId, actorId, force, reason, ct);

    public Task<CommissionGenerationResult> GenerateEpisodeFinalAsync(
        Guid tenantId, DateTime episodeEndUtc, Guid? actorId,
        CancellationToken ct = default)
        => _engine.GenerateEpisodeFinalAsync(tenantId, episodeEndUtc, actorId, ct);

    private async Task<SubscriptionResult<T>?> GuardReadAsync<T>(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        if (await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformManage, ct)
            || await _permissions.HasPlatformPermissionAsync(
                SubscriptionPermissionNames.PlatformCommissionManage, ct))
            return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    private async Task<SubscriptionResult<T>?> ValidateTenantAsync<T>(
        Guid tenantId, CancellationToken ct)
    {
        if (_scopeDirectory is null)
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now. Try again shortly.", 503);
        try
        {
            return await _scopeDirectory.TenantExistsAsync(tenantId, ct)
                ? null
                : Fail<T>("subscription.tenant_not_found",
                    "That business was not found.", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail<T>("subscription.commission_scope_unverifiable",
                "The business check is unavailable right now. Try again shortly.", 503);
        }
    }

    private static SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);
}
