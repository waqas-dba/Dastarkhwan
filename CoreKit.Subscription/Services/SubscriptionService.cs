using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

public interface ISubscriptionLifecycleProcessor
{
    Task<int> ProcessDueAsync(int batchSize, CancellationToken ct = default);
}

public sealed partial class SubscriptionService : ISubscriptionService, ISubscriptionLifecycleProcessor,
    IPaymentProofReferenceReader
{
    private const int MaxEntitlementsPerPlanVersion = 100;
    private readonly SubscriptionDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ITenantIdLookup? _tenantLookup;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly SubscriptionOptions _options;
    private readonly ISubscriptionAlertSender? _alerts;
    private readonly ILogger<SubscriptionService>? _logger;
    private readonly IEntitlementChangeNotifier? _entitlementChanges;
    private readonly ISubscriptionUsagePort? _usage;
    private readonly IRlsSystemScope? _rls;
    private readonly CommissionReconciliationSnapshot? _reconciliation;
    private readonly IPaymentProofVerifier? _proofVerifier;
    private readonly IPlatformPaymentSubmittedNotifier? _paymentSubmittedNotifier;
    private readonly IValidator<CreatePlanRequest> _createPlanValidator;
    private readonly IValidator<UpdateDraftPlanRequest> _updateDraftPlanValidator;
    private readonly IValidator<CreateFeatureRequest> _createFeatureValidator;
    private readonly IValidator<PublishPlanRequest> _publishPlanValidator;
    private readonly IValidator<TenantPlanRequest> _tenantPlanValidator;
    private readonly IValidator<AssignSubscriptionRequest> _assignSubscriptionValidator;
    private readonly IValidator<ChangePlanRequest> _changePlanValidator;
    private readonly IValidator<CancelSubscriptionRequest> _cancelSubscriptionValidator;
    private readonly IValidator<ChangeSubscriptionRequest> _changeSubscriptionValidator;
    private readonly IValidator<SubmitManualPaymentRequest> _submitManualPaymentValidator;
    private readonly IValidator<VerifyManualPaymentRequest> _verifyManualPaymentValidator;
    private readonly IValidator<RecordCashPaymentRequest> _recordCashPaymentValidator;
    private readonly IValidator<ExtendGracePeriodRequest> _extendGracePeriodValidator;
    private readonly IValidator<UpsertPaymentInstructionRequest> _upsertPaymentInstructionValidator;

    public SubscriptionService(SubscriptionDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        ITenantIdLookup? tenantLookup = null, ISubscriptionPermissionChecker? permissions = null,
        SubscriptionOptions? options = null, ISubscriptionAlertSender? alerts = null,
        ILogger<SubscriptionService>? logger = null, IEntitlementChangeNotifier? entitlementChanges = null,
        IValidator<CreatePlanRequest>? createPlanValidator = null,
        IValidator<UpdateDraftPlanRequest>? updateDraftPlanValidator = null,
        IValidator<CreateFeatureRequest>? createFeatureValidator = null,
        IValidator<PublishPlanRequest>? publishPlanValidator = null,
        IValidator<TenantPlanRequest>? tenantPlanValidator = null,
        IValidator<AssignSubscriptionRequest>? assignSubscriptionValidator = null,
        IValidator<ChangePlanRequest>? changePlanValidator = null,
        IValidator<CancelSubscriptionRequest>? cancelSubscriptionValidator = null,
        IValidator<ChangeSubscriptionRequest>? changeSubscriptionValidator = null,
        IValidator<SubmitManualPaymentRequest>? submitManualPaymentValidator = null,
        IValidator<VerifyManualPaymentRequest>? verifyManualPaymentValidator = null,
        IValidator<RecordCashPaymentRequest>? recordCashPaymentValidator = null,
        IValidator<ExtendGracePeriodRequest>? extendGracePeriodValidator = null,
        IValidator<UpsertPaymentInstructionRequest>? upsertPaymentInstructionValidator = null,
        ISubscriptionUsagePort? usage = null, IRlsSystemScope? rls = null,
        CommissionReconciliationSnapshot? reconciliation = null,
        IPaymentProofVerifier? proofVerifier = null,
        IPlatformPaymentSubmittedNotifier? paymentSubmittedNotifier = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time; _tenantLookup = tenantLookup; _permissions = permissions;
        _options = options ?? new SubscriptionOptions();
        _alerts = alerts; _logger = logger; _entitlementChanges = entitlementChanges; _usage = usage; _rls = rls;
        _reconciliation = reconciliation;
        _proofVerifier = proofVerifier; _paymentSubmittedNotifier = paymentSubmittedNotifier;
        // Request-shape validators (FluentValidation Stage 4): optional so hand-built
        // instances (tools, tests) keep working with the module's own validators;
        // production composition supplies the registered instances (AddSubscription).
        // The plan/assignment validators receive this service's options so their
        // D-100 money bound is the same configured MaxSubscriptionPrice bound.
        _createPlanValidator = createPlanValidator ?? new CreatePlanRequestValidator(_options);
        _updateDraftPlanValidator = updateDraftPlanValidator ?? new UpdateDraftPlanRequestValidator(_options);
        _createFeatureValidator = createFeatureValidator ?? new CreateFeatureRequestValidator();
        _publishPlanValidator = publishPlanValidator ?? new PublishPlanRequestValidator();
        _tenantPlanValidator = tenantPlanValidator ?? new TenantPlanRequestValidator();
        _assignSubscriptionValidator = assignSubscriptionValidator ?? new AssignSubscriptionRequestValidator(_options);
        _changePlanValidator = changePlanValidator ?? new ChangePlanRequestValidator();
        _cancelSubscriptionValidator = cancelSubscriptionValidator ?? new CancelSubscriptionRequestValidator();
        _changeSubscriptionValidator = changeSubscriptionValidator ?? new ChangeSubscriptionRequestValidator();
        _submitManualPaymentValidator = submitManualPaymentValidator ?? new SubmitManualPaymentRequestValidator(_options);
        _verifyManualPaymentValidator = verifyManualPaymentValidator ?? new VerifyManualPaymentRequestValidator();
        _recordCashPaymentValidator = recordCashPaymentValidator ?? new RecordCashPaymentRequestValidator(_options);
        _extendGracePeriodValidator = extendGracePeriodValidator ?? new ExtendGracePeriodRequestValidator();
        _upsertPaymentInstructionValidator = upsertPaymentInstructionValidator ?? new UpsertPaymentInstructionRequestValidator();
    }

    /// <summary>
    /// The one service-boundary validation execution point (FluentValidation Stage 4,
    /// plan §C.1): runs the request's validator and returns the FIRST failure message,
    /// or null when the request's shape is valid — preserving the module's existing
    /// single-message failure behaviour (D-059 canonical envelope). Callers map a
    /// non-null message to the module's existing validation failure result
    /// (subscription.validation, or the operation's dedicated code where one exists,
    /// e.g. the grace-extension codes). Business, database and authorization checks
    /// are never in validators and stay in the operations themselves.
    /// </summary>
    private async Task<ValidationFailure?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (validation.IsValid) return null;
        // OB-09: detail stays the FIRST message (existing clients and
        // tests unchanged); every failure also rides along as a field
        // error so a form can mark all bad fields in one round-trip.
        // Identical field+message pairs are de-duplicated and the list
        // is capped — a pathological payload cannot bloat the envelope.
        var fieldErrors = validation.Errors
            .Select(e => new SubscriptionFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct()
            .Take(50)
            .ToArray();
        return new ValidationFailure(validation.Errors[0].ErrorMessage, fieldErrors);
    }

    /// <summary>OB-09: FluentValidation property path ("Address.City",
    /// "Items[0].Price") to the JSON field path the client sent
    /// ("address.city", "items[0].price"). Only the caller's own input
    /// field names are ever named — no internal/existence leakage.</summary>
    /// <summary>OB-09: build the field-error failure from a validator
    /// result validated outside FirstValidationErrorAsync (dedicated
    /// error codes stay with the caller).</summary>
    private static ValidationFailure ToValidationFailure(
        FluentValidation.Results.ValidationResult validation)
        => new(validation.Errors[0].ErrorMessage, validation.Errors
            .Select(e => new SubscriptionFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct().Take(50).ToArray());

    private static string JsonFieldPath(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return "";
        var parts = propertyName.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[');
            var head = bracket >= 0 ? part[..bracket] : part;
            var tail = bracket >= 0 ? part[bracket..] : "";
            if (head.Length > 0)
                head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }

    // ---------------------------------------------------------------------------
    // Entitlement-change signalling (D-101). Every operation that changes a
    // tenant's effective entitlement calls NotifyEntitlementChanged AFTER its
    // save/transaction has committed — never before, never on a failure path:
    // a signal raised for a change that rolled back would let a concurrent
    // reader re-resolve against the old state and cache that stale answer
    // under the new generation, recreating DATA-03 in miniature. Absent
    // notifier (Subscription-only compositions, direct test construction) is a
    // no-op: the consumer's cache TTL remains its freshness floor. The port
    // contract is non-throwing; the guard below keeps even a misbehaving
    // composition from failing a billing mutation that has already committed —
    // the same best-effort discipline DispatchAlertsAsync follows (D-043).
    // ---------------------------------------------------------------------------

    private void NotifyEntitlementChanged(Guid tenantId)
    {
        if (_entitlementChanges is null) return;
        try { _entitlementChanges.NotifyTenantEntitlementChanged(tenantId); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex,
                "Entitlement-change notification for tenant {TenantId} failed; cached entitlement answers fall back to their TTL until the next change.",
                tenantId);
        }
    }

    private void NotifyFeatureEntitlementChanged(string featureKey)
    {
        if (_entitlementChanges is null) return;
        try { _entitlementChanges.NotifyFeatureEntitlementChanged(featureKey); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex,
                "Entitlement-change notification for feature {FeatureKey} failed; cached entitlement answers fall back to their TTL until the next change.",
                featureKey);
        }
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

    private SubscriptionResult<T> Fail<T>(string code, string message, int status = 400)
        => SubscriptionResult<T>.Fail(code, message, status);

    /// <summary>OB-09: validation failure with every field error; the
    /// detail message remains the first error, exactly as before.</summary>
    private SubscriptionResult<T> Fail<T>(string code, ValidationFailure failure, int status = 400)
        => SubscriptionResult<T>.Fail(code, failure.Message, status, failure.FieldErrors);

    private readonly record struct ValidationFailure(
        string Message, IReadOnlyList<SubscriptionFieldError> FieldErrors);

    // ---------------------------------------------------------------------------
    // Service-layer authorization (D-030 + fail-closed hardening). The endpoints
    // already require these exact permissions; the service re-checks them so the
    // operations stay safe when reached through any other composition path.
    //
    // The rule:
    //  - Explicit SubscriptionSystemCall.Begin() scope (onboarding's trial
    //    auto-start, seeder, background jobs inside the trust boundary): proceed.
    //  - Outside a system-call scope, an authenticated actor (ActorId != null) AND
    //    a wired ISubscriptionPermissionChecker are BOTH required; missing either
    //    fails CLOSED with 403 (or empty paged result) so an unauthenticated or
    //    actor-less call can never silently bypass authorization.
    //  - Platform operations answer against the platform scope; tenant writes use the
    //    fresh (cache-bypassing) check; tenant reads use the standard check — matching
    //    StoreService and CatalogService.
    // ---------------------------------------------------------------------------

    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this subscription operation.";

    private static bool IsSystemCall => SubscriptionSystemCall.IsActive;

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<SubscriptionResult<T>?> GuardPlatformAsync<T>(string permission, CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return await _permissions.HasPlatformPermissionAsync(permission, ct)
            ? null : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>Any-of platform guard for reads two platform
    /// surfaces share (known-entitlement-keys; commission
    /// queue-counts under either money key, BILL-11 P1-1). Same fail-closed
    /// shape as <see cref="GuardPlatformAsync{T}"/>: no actor, no
    /// checker, or none of the named permissions all refuse.</summary>
    private async Task<SubscriptionResult<T>?> GuardPlatformAnyAsync<T>(
        CancellationToken ct, params string[] permissions)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        foreach (var permission in permissions)
            if (await _permissions.HasPlatformPermissionAsync(permission, ct))
                return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<SubscriptionResult<T>?> GuardTenantAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        return allowed ? null : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>
    /// The same guard for operations whose return type has no failure channel (paged
    /// lists): a denied caller sees an empty result — fail closed, nothing leaks.
    /// </summary>
    private async Task<bool> GuardPlatformListAsync(string permission, CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (ActorId is null || _permissions is null) return false;
        return await _permissions.HasPlatformPermissionAsync(permission, ct);
    }

    /// <summary>Tenant-scope counterpart of <see cref="GuardPlatformListAsync"/> for paged lists.</summary>
    private async Task<bool> GuardTenantListAsync(string permission, CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (ActorId is null || _permissions is null) return false;
        return await _permissions.HasPermissionAsync(permission, ct);
    }

    // Only a PostgreSQL unique violation (SQLSTATE 23505) proves the caller lost an insert
    // race against one of the module's unique indexes; any other database failure must
    // surface instead of being misreported as a conflict (F-07). Mirrors the unit-of-work
    // constraint checks in Tenant and Access. The whole inner-exception chain is walked
    // because EF Core may wrap the provider exception (D-036).
    // Deliberately PostgreSQL-only: production runs on PostgreSQL, and this project must
    // not take a Microsoft.Data.Sqlite reference just to recognise the test provider's
    // exception type. The SQLite test harness never reaches the save-time race handling
    // this guards — sequential duplicates are all rejected by the pre-insert checks — so
    // under SQLite a constraint failure at save time is treated as an ordinary failure
    // and surfaces rather than being mapped to a conflict (D-036).
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>BILL-07 (§8.5.3): transaction that exists to hold
    /// the per-tenant money advisory lock during invoice creation.
    /// PostgreSQL only — off PostgreSQL the lock is a no-op
    /// (sequential harness) and no explicit transaction is opened,
    /// preserving the save/unique-race shape those paths had.</summary>
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?>
        BeginMoneyTransactionAsync(CancellationToken ct)
        => _db.Database.ProviderName == NpgsqlProviderName
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;

    private async Task<SubscriptionResult<T>> ExecuteWithAdvisoryLockAsync<T>(
        string lockKey, Func<CancellationToken, Task<SubscriptionResult<T>>> work, CancellationToken ct)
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
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }

                var result = await work(ct);
                if (!result.IsSuccess)
                {
                    await tx.RollbackAsync(ct);
                    // A refused operation writes nothing — including
                    // staged entities a later save on this scoped
                    // context could otherwise commit by accident.
                    _db.ChangeTracker.Clear();
                    return result;
                }

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (DbUpdateConcurrencyException)
            {
                await tx.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return Fail<T>("subscription.concurrency_conflict",
                    "The subscription changed concurrently; reload before saving again.", 409);
            }
        });
    }

    internal static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: "23505" })
                return true;
        return false;
    }

    private Guid? CurrentTenantId => _tenant.IsResolved ? _tenant.Id : null;

    private async Task AddAuditAsync(Guid? tenantId, string operation, string entityType, Guid entityId,
        string? reason = null, CancellationToken ct = default)
    {
        StageAudit(tenantId, operation, entityType, entityId.ToString("N"), reason);
        await Task.CompletedTask;
    }

    private void StageAudit(Guid? tenantId, string operation, string entityType, string entityId, string? reason)
    {
        _db.AuditLogs.Add(new SubscriptionAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Operation = operation, EntityType = entityType,
            EntityId = entityId, ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    // Owner payment alerts (D-043): the audit operations double as the dedupe namespace —
    // an alert is sent only when no alert-sent entry exists for its key (the invoice id
    // for a payment-due alert; the subscription id + grace-end ticks for a grace-ending
    // alert), and the entry is written only after a successful send.
    private const string PaymentDueAlertOperation = "subscription.alert.payment_due";
    private const string GraceEndingAlertOperation = "subscription.alert.grace_ending";

    /// <summary>
    /// Delivers the alerts a lifecycle sweep collected, after its transaction committed
    /// (D-043). Best-effort by design: when no sender is registered the composition has
    /// not wired delivery yet and dispatch is a no-op; a failing send is logged (alert
    /// kind and tenant id only — never a recipient address or message content) and
    /// swallowed, so an alert can never fail billing. Because the alert-sent audit entry
    /// is written only after a successful send, a failed grace-ending alert is retried
    /// by a later sweep while a delivered one is never repeated; a payment-due alert is
    /// collected only at the renewal transition, so a failed send there is not retried —
    /// the log line is its trace, which is what best-effort means for that alert.
    /// </summary>
    private async Task DispatchAlertsAsync(List<PendingAlert> alerts, CancellationToken ct)
    {
        if (_alerts is null || alerts.Count == 0) return;
        foreach (var pending in alerts)
        {
            try
            {
                // Platform/system operation: cross-tenant by design (the lifecycle sweep
                // runs with no tenant context; the dedupe record belongs to whichever
                // tenant the alert concerns).
                var alreadySent = await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
                    x.Operation == pending.Operation && x.EntityType == pending.EntityType
                    && x.EntityId == pending.EntityId, ct);
                if (alreadySent) continue;
                await _alerts.SendAsync(pending.Alert, ct);
                StageAudit(pending.Alert.TenantId, pending.Operation, pending.EntityType, pending.EntityId,
                    pending.Alert.Kind == SubscriptionAlertKind.PaymentDue
                        ? $"Payment-due alert sent for invoice {pending.Alert.InvoiceNumber}."
                        : $"Grace-ending alert sent with {pending.Alert.DaysRemaining} day(s) remaining.");
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex,
                    "Subscription {AlertKind} alert for tenant {TenantId} could not be sent.",
                    pending.Alert.Kind, pending.Alert.TenantId);
            }
        }
    }

    private static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var clean = reason.Trim();
        return clean.Length <= 500 ? clean : clean[..500];
    }

    // Fixed-day cycles (D-043, Project Owner's direction): a monthly cycle is exactly
    // 30 days and an annual cycle exactly 365, never calendar months/years. Businesses
    // start on any day of the month, and calendar arithmetic both varies the period
    // length (28–31 days) and drifts the anchor day (Jan 31 → Feb 28 → Mar 28). Every
    // period-length computation in the module funnels through this one helper, and the
    // change is prospective only: each new period still starts at the previous period's
    // end, so periods stay contiguous and no existing period is rewritten.
    /// <summary>CT fix cycle 1 P1-3: the frozen trial-end instant
    /// at conversion/rollover — earlier of the scheduled end and
    /// the converting instant, never before the trial start, and
    /// never moved afterwards (callers only set it while clearing
    /// TrialEndsAtUtc; a second renewal recomputes from the frozen
    /// value and a later converting instant, so it stays put).</summary>
    private static DateTime FreezeTrialEnd(DateTime? scheduledEnd,
        DateTime convertingInstant, DateTime trialStart)
    {
        var end = scheduledEnd is { } scheduled && scheduled < convertingInstant
            ? scheduled : convertingInstant;
        return end > trialStart ? end : trialStart;
    }

    private static DateTime AddCycle(DateTime start, BillingCycle cycle)
        => cycle == BillingCycle.Annual ? start.AddDays(365) : start.AddDays(30);

    private static decimal PriceFor(SubscriptionPlanVersion version, BillingCycle cycle)
        => cycle == BillingCycle.Annual ? version.AnnualPrice : version.MonthlyPrice;

    // THE MONEY STANDARD (D-100): a subscription money value is valid iff it
    // lies in [0, MaxSubscriptionPrice] AND carries at most two decimal
    // places. The module's money columns are numeric(18,2): storage enforces
    // the range loudly but the SCALE silently — a value like 10.999 would be
    // stored as 11.00 with no error, a price different from the one entered.
    // Violations are rejected, never rounded. Since FluentValidation Stage 4
    // the standard is enforced by the request validators (CreatePlan /
    // UpdateDraftPlan / AssignSubscription), which receive this service's
    // configured MaxSubscriptionPrice bound; the former ValidateMoney helper
    // that enforced it inline was removed with the move.

    // ---------------------------------------------------------------------------
    // Mandatory features (B2, 2026-12-11; numeric-0 rule tightened in the
    // feature/plan gap program, same day). One satisfaction rule: a Boolean
    // mandatory feature must be switched on; a Numeric mandatory feature
    // must carry a limit ABOVE 0 or unlimited — a limit of 0 grants
    // nothing, so it is the feature being absent wearing a number. Publish
    // and every assignment path
    // (platform assign, tenant plan request, scheduled plan change) refuse a
    // version missing one; drafts may be incomplete while edited, and an
    // override may never switch a mandatory feature off for one tenant.
    // ---------------------------------------------------------------------------

    private static bool SatisfiesMandatory(EntitlementType type, bool? booleanValue, decimal? numericValue, bool unlimited)
        => type == EntitlementType.Boolean ? booleanValue == true : unlimited || numericValue is > 0;

    private async Task<List<string>> MissingMandatoryKeysAsync(
        IEnumerable<PlanEntitlement> entitlements, CancellationToken ct)
    {
        var mandatory = await _db.Features.AsNoTracking()
            .Where(x => x.Active && x.Mandatory).ToListAsync(ct);
        var byKey = entitlements.ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        return mandatory
            .Where(f => !byKey.TryGetValue(f.Key, out var e)
                || !SatisfiesMandatory(f.Type, e.BooleanValue, e.NumericValue, e.Unlimited))
            .Select(f => f.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static string MandatoryMissingMessage(IReadOnlyList<string> keys)
        => $"This plan is missing mandatory feature(s): {string.Join(", ", keys)}. Add them to the plan before publishing or assigning it (a Boolean switched on; a Numeric limit above 0 or unlimited — 0 does not count).";

    // Plans that would become unassignable if this feature turned mandatory
    // now: for each published plan, its newest published version and its
    // newest already-effective version (the assignable one, IND-03) must
    // already include the feature. Turning mandatory on must never silently
    // brick a live plan — the owner adds the feature to those plans and
    // publishes first, then flags it (the edit/create guard).
    private async Task<List<string>> PlansBlockingMandatoryAsync(string featureKey, EntitlementType type, CancellationToken ct)
    {
        var versions = await _db.PlanVersions.AsNoTracking().Include(x => x.Plan).Include(x => x.Entitlements)
            .Where(x => x.Status == PlanStatus.Published && x.Plan.Status == PlanStatus.Published)
            .ToListAsync(ct);
        var blocking = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var planVersions in versions.GroupBy(x => x.PlanId))
        {
            var candidates = new List<SubscriptionPlanVersion>
            {
                planVersions.OrderByDescending(x => x.VersionNumber).First()
            };
            var effective = planVersions.Where(x => x.EffectiveAtUtc <= UtcNow)
                .OrderByDescending(x => x.VersionNumber).FirstOrDefault();
            if (effective is not null && effective.Id != candidates[0].Id) candidates.Add(effective);
            foreach (var candidate in candidates)
            {
                var entitlement = candidate.Entitlements.FirstOrDefault(x => x.FeatureKey == featureKey);
                if (entitlement is null || !SatisfiesMandatory(type, entitlement.BooleanValue,
                        entitlement.NumericValue, entitlement.Unlimited))
                    blocking.Add(candidate.Plan.Code);
            }
        }
        return blocking.ToList();
    }

    private static string MandatoryBlockedMessage(string featureKey, IReadOnlyList<string> planCodes)
        => $"Feature '{featureKey}' cannot become mandatory yet: published plan(s) {string.Join(", ", planCodes)} do not include it. Add it to those plans and publish a new version first.";

    // ---------------------------------------------------------------------------
    // Invoice voiding + alert resolution (B5, 2026-12-11). A subscription that
    // ends before a period is consumed must not leave that period's invoice
    // standing as money due: cancelling a Pending (never-activated) episode
    // voids its open invoices outright; a scheduled cancellation voids open
    // invoices for periods starting at/after the cancellation date; an
    // immediate cancellation voids future-period invoices but leaves an
    // already-consumed period's unpaid invoice due. Voiding also expires any
    // pending-review payment against the invoice (it can never settle) and
    // resolves its portal alerts. Caller owns the save/transaction.
    // ---------------------------------------------------------------------------

    private async Task VoidOpenInvoicesAsync(TenantSubscription row, DateTime? periodStartAtOrAfter, CancellationToken ct,
        string? purpose = null, string? voidReason = null,
        IReadOnlyCollection<Guid>? invoiceIds = null)
    {
        // Platform/system operation: cross-tenant by design (the lifecycle
        // sweep and platform paths run without the owning tenant ambient).
        // The optional purpose narrows the void to one invoice kind (Plan &
        // Bills B1 voids only the PlanChange bill a cancelled scheduled
        // change priced, leaving a Renewal bill for the same period due);
        // the optional reason is what the invoice.voided audit records.
        // The optional id set narrows further to exactly the bills the
        // caller scoped (D-175 fix cycle 1, P1-1): cancelling a pending
        // upgrade passes only the PlanChange bills issued for THAT
        // request, so an unrelated pre-existing open PlanChange renewal
        // bill is never voided by the cancel.
        var open = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == row.Id
                && (invoiceIds == null || invoiceIds.Contains(x.Id))
                && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.Paid < x.Total
                // BILL-07 (§8.2): commission debt is never voided by a
                // subscription ending — cancellation/expiry/plan-change
                // voids subscription bills only, final commission debt
                // stays collectible without reactivation. BILL-08
                // P1-3: membership in the subscription-purpose set,
                // so an unknown purpose is never voided either.
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose)
                && (purpose == null || x.Purpose == purpose))
            .ToListAsync(ct);
        foreach (var invoice in open.Where(x => periodStartAtOrAfter is null
                     || x.PeriodStartUtc >= periodStartAtOrAfter.Value))
        {
            // Applied credit returns to the balance AND verified
            // part-payments convert to held credit (awaiting-
            // review payments expire): voiding a bill never
            // strands money already verified on it.
            var (credited, stranded) = await ConvertPlanChangeBillToCreditAsync(
                row, invoice, paymentId: null,
                voidReason ?? "Subscription ended before this invoice's period was consumed.", ct);
            if (stranded > 0m)
            {
                invoice.Status = InvoiceStatus.Void;
                invoice.ConcurrencyStamp = Guid.NewGuid();
                _logger?.LogWarning(
                    "Voided invoice {InvoiceId} for tenant {TenantId} carries {Stranded} {Currency} with no payment source to credit from; support refund needed.",
                    invoice.Id, row.TenantId, stranded, invoice.Currency);
                await AddAuditAsync(row.TenantId, "invoice.voided", "invoice", invoice.Id,
                    (voidReason ?? "Subscription ended before this invoice's period was consumed.")
                    + $" {CorrectionMoney(stranded, invoice.Currency)} on it has no payment source to credit from and needs support to refund.", ct);
            }
            _ = credited;
        }
    }

    // A settled (or voided) invoice's portal alerts are resolved: the tenant
    // no longer owes what the alert announced, so it stops counting as
    // unread instead of nagging forever (B5). ReadAtUtc is the resolution
    // stamp — the inbox has no separate resolved state.
    private async Task ResolveAlertsForInvoiceAsync(Guid invoiceId, CancellationToken ct)
    {
        // Platform/system operation: cross-tenant by design (settlement and
        // the lifecycle sweep act on another tenant's rows).
        var alerts = await _db.TenantAlerts.IgnoreQueryFilters()
            .Where(x => x.InvoiceId == invoiceId && x.ReadAtUtc == null).ToListAsync(ct);
        foreach (var alert in alerts) alert.ReadAtUtc = UtcNow;
    }

    /// <summary>OB-10: stamp plain display facts on a projected
    /// entitlement. Catalogue words win when they are real words; a
    /// blank name or the raw key typed as the name falls back to the
    /// registry's plain name/unit/kind, so a plan card never has to
    /// humanize a key client-side. Unknown keys keep whatever the
    /// catalogue said (public surfaces already exclude them).</summary>
    internal static EntitlementInput StampEntitlementDisplay(
        EntitlementInput value, string? catalogueName, string? catalogueUnit,
        EntitlementType? catalogueType)
    {
        KnownEntitlementKeys.TryGet(value.FeatureKey, out var known);
        var name = !string.IsNullOrWhiteSpace(catalogueName)
                && !string.Equals(catalogueName.Trim(), value.FeatureKey, StringComparison.OrdinalIgnoreCase)
            ? catalogueName.Trim()
            : known?.Name;
        var unit = !string.IsNullOrWhiteSpace(catalogueUnit)
            ? catalogueUnit.Trim()
            : known?.Unit;
        return value with
        {
            FeatureName = string.IsNullOrWhiteSpace(name) ? value.FeatureName : name,
            Unit = unit,
            Type = catalogueType ?? known?.Type,
        };
    }

    private async Task<List<EntitlementInput>> ReadEntitlementsAsync(Guid planVersionId, Guid? subscriptionId = null,
        CancellationToken ct = default)
    {
        // D-146C: every projected value is stamped with its source so
        // readers can tell plan values from tenant overrides.
        // B5: only ACTIVE features project — the entitlement reader denies an
        // inactive feature outright, so the summary must not claim it is
        // included while the reader says the tenant does not have it.
        var plan = (await _db.PlanEntitlements.AsNoTracking()
            .Where(x => x.PlanVersionId == planVersionId && x.Feature.Active)
            .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan,
                x.Feature.Name, x.Feature.Unit, x.Feature.Type)).ToListAsync(ct))
            .Select(v => StampEntitlementDisplay(v, v.FeatureName, v.Unit, v.Type)).ToList();
        if (subscriptionId is null) return plan;
        var overrides = await _db.Overrides.AsNoTracking().Where(x => x.SubscriptionId == subscriptionId)
            .ToDictionaryAsync(x => x.FeatureKey, x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Override), ct);
        // Lane D: stamp override feature names too (plan rows carry theirs).
        // B5: an override on an inactive (or missing) feature is dropped, for
        // the same reader-consistency reason as the plan leg above.
        if (overrides.Count > 0)
        {
            var display = await _db.Features.AsNoTracking()
                .Where(x => overrides.Keys.Contains(x.Key) && x.Active)
                .ToDictionaryAsync(x => x.Key, x => new { x.Name, x.Unit, x.Type },
                    StringComparer.Ordinal, ct);
            foreach (var key in overrides.Keys.ToList())
                if (display.TryGetValue(key, out var facts))
                    overrides[key] = StampEntitlementDisplay(
                        overrides[key], facts.Name, facts.Unit, facts.Type);
                else
                    overrides.Remove(key);
        }
        for (var i = 0; i < plan.Count; i++)
            if (overrides.TryGetValue(plan[i].FeatureKey, out var value)) plan[i] = value;
        foreach (var value in overrides.Values)
            if (plan.All(x => x.FeatureKey != value.FeatureKey)) plan.Add(value);
        return plan;
    }

    private async Task<SubscriptionSummaryDto> ToSummaryAsync(TenantSubscription row, CancellationToken ct)
    {
        string? pendingPlanName = null;
        Guid? pendingPlanId = null;
        Guid? pendingChangeInvoiceId = null;
        decimal? pendingChangePrice = null;
        PendingChangeFacts? pendingFacts = null;
        if (row.PendingPlanVersionId is { } pendingId)
        {
            var pending = await _db.PlanVersions.AsNoTracking().Where(x => x.Id == pendingId)
                .Select(x => new { x.Name, x.PlanId, x.MonthlyPrice, x.AnnualPrice })
                .FirstOrDefaultAsync(ct);
            pendingPlanName = pending?.Name;
            pendingPlanId = pending?.PlanId;
            pendingChangePrice = pending is null ? null
                : (row.PendingBillingCycle ?? row.BillingCycle) == BillingCycle.Annual
                    ? pending.AnnualPrice : pending.MonthlyPrice;
            // The pending change's calculation facts (policy
            // 2027-01-01), derived from the markers + the upgrade
            // bill — no extra storage. The bill is scoped to THIS
            // request (P1-1 family) and includes a zero-due bill
            // born Paid awaiting admin acceptance.
            SubscriptionInvoice? bill = null;
            if (row.PendingChangeKind == PendingChangeKinds.Upgrade)
            {
                bill = (await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.SubscriptionId == row.Id && x.Purpose == "PlanChange"
                        && x.Status != InvoiceStatus.Void
                        && (row.PendingChangeRequestedAtUtc == null
                            || x.IssuedAtUtc >= row.PendingChangeRequestedAtUtc.Value))
                    .OrderByDescending(x => x.IssuedAtUtc).ToListAsync(ct))
                    .FirstOrDefault(x => IsScopedUpgradeBill(row, x));
                pendingChangeInvoiceId = bill?.Id;
            }
            pendingFacts = await PendingChangeFactsAsync(row, pendingId, bill,
                pendingChangePrice, ct);
        }
        // B3: an earlier episode of this tenant already consumed the
        // plan-default trial (durable TrialStartedAtUtc marker, F-01).
        // Platform/system operation: cross-tenant by design — summaries are
        // projected for platform listings of other tenants too, and the
        // explicit TenantId predicate scopes the read.
        var trialAlreadyUsed = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == row.TenantId && x.Id != row.Id
                && x.TrialStartedAtUtc != null && x.TrialStartedAtUtc <= row.StartsAtUtc, ct);
        return Summary(row, await ReadEntitlementsAsync(row.PlanVersionId, row.Id, ct), pendingPlanName,
            trialAlreadyUsed, pendingPlanId, pendingChangeInvoiceId, pendingChangePrice, pendingFacts);
    }

    // D-146C: the one summary projection — pending plan-change markers ride
    // along so tenant and platform readers see a recorded change without a
    // second read. TenantName stays null here: names are Tenant's fact,
    // composed by the Integration endpoint layer.
    /// <summary>Derived pending-change calculation/impact facts
    /// for the summary DTO (see PendingChange* fields).</summary>
    private sealed record PendingChangeFacts(
        int DaysLeft, int DaysInPeriod, decimal AmountDue, decimal AmountPaid,
        bool AwaitingAdminAcceptance,
        IReadOnlyList<PlanChangeImpactDto>? Impact);

    private async Task<PendingChangeFacts> PendingChangeFactsAsync(
        TenantSubscription row, Guid pendingVersionId,
        SubscriptionInvoice? bill, decimal? pendingPrice, CancellationToken ct)
    {
        var requestedAt = row.PendingChangeRequestedAtUtc ?? bill?.IssuedAtUtc ?? UtcNow;
        var periodStart = bill?.PeriodStartUtc ?? row.CurrentPeriodStartsAtUtc;
        var periodEnd = bill?.PeriodEndUtc ?? row.PendingChangeAtUtc
            ?? row.CurrentPeriodEndsAtUtc ?? row.TrialEndsAtUtc ?? requestedAt;
        // One proration window with the request/settlement paths
        // (trial denominator = cycle, PastDue = started period),
        // and a legacy full-price bill's due is capped at the
        // prorated difference it will be repriced to — the
        // summary maths never disagree with what settlement
        // will actually charge.
        int daysLeft, daysInPeriod;
        var amountDue = bill?.Total ?? 0m;
        if (row.PendingChangeKind == PendingChangeKinds.Upgrade
            && bill is not null && pendingPrice is { } targetPrice)
        {
            var (dl, dp, prorated, _, _) = UpgradeProration(row,
                row.AgreedPrice, targetPrice, periodStart, periodEnd, requestedAt);
            daysLeft = dl; daysInPeriod = dp;
            amountDue = Math.Min(amountDue, prorated);
        }
        else
        {
            daysInPeriod = Math.Max(1,
                (int)Math.Ceiling((periodEnd - periodStart).TotalDays));
            daysLeft = Math.Clamp(
                (int)Math.Ceiling((periodEnd - requestedAt).TotalDays), 0, daysInPeriod);
        }
        var amountPaid = bill?.Paid ?? 0m;
        // Impact: current usage against the target's numeric
        // limits (overrides ride along, as they survive the
        // change). Usage unknown stays null, never a guessed 0.
        SubscriptionUsageDto? usage = null;
        if (_usage is not null)
        {
            try { usage = await _usage.GetUsageAsync(row.TenantId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { usage = null; }
        }
        var target = (await ReadEntitlementsAsync(pendingVersionId, row.Id, ct))
            .ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        PlanChangeImpactDto Impact(string key, string label, decimal? currentUsage)
        {
            target.TryGetValue(key, out var limit);
            var unlimited = limit?.Unlimited == true;
            var newLimit = unlimited ? null : limit?.NumericValue;
            return new PlanChangeImpactDto(key, label, currentUsage, newLimit,
                unlimited,
                currentUsage is { } used && !unlimited
                    && (newLimit is null || used > newLimit));
        }
        var impact = new[]
        {
            Impact(KnownEntitlementKeys.StoreMaxBranches, "Branches",
                usage?.ActiveBranches),
            Impact(KnownEntitlementKeys.StoreMaxEmployeesPerBranch,
                "Employees per branch",
                usage is { MaxEmployeesOnBranch: >= 0 } u
                    ? u.MaxEmployeesOnBranch : null),
            Impact(KnownEntitlementKeys.DeliveryMaxZonesPerBranch,
                "Delivery areas per branch", usage?.MaxZonesOnBranch),
        };
        return new PendingChangeFacts(daysLeft, daysInPeriod, amountDue, amountPaid,
            row.PendingChangeKind == PendingChangeKinds.Upgrade
                && bill is not null && amountDue - amountPaid <= 0m,
            impact);
    }

    private SubscriptionSummaryDto Summary(TenantSubscription row,
        IReadOnlyList<EntitlementInput> entitlements, string? pendingPlanName, bool trialAlreadyUsed = false,
        Guid? pendingPlanId = null, Guid? pendingChangeInvoiceId = null,
        decimal? pendingChangePrice = null, PendingChangeFacts? pendingFacts = null)
        => new(row.Id, row.TenantId, row.PlanId, row.PlanVersionId,
            row.PlanNameSnapshot, row.PlanVersionNumber, row.Status, row.BillingCycle, row.AgreedPrice,
            row.Currency, row.StartsAtUtc, row.CurrentPeriodEndsAtUtc, row.TrialEndsAtUtc, row.GraceEndsAtUtc,
            row.GraceExtensionDays, row.CancelAtUtc, entitlements,
            PendingPlanVersionId: row.PendingPlanVersionId, PendingPlanName: pendingPlanName,
            PendingBillingCycle: row.PendingBillingCycle, PendingChangeAtUtc: row.PendingChangeAtUtc,
            PendingChangeRequestedAtUtc: row.PendingChangeRequestedAtUtc,
            PendingPlanChangeStatus: row.PendingPlanVersionId is null ? null : "Pending",
            PendingChangeKind: row.PendingChangeKind,
            PendingChangeInvoiceId: pendingChangeInvoiceId,
            TrialAlreadyUsed: trialAlreadyUsed,
            EffectiveStatus: EffectiveStatusOf(row, UtcNow),
            // Null exactly when no change is pending (the version lookup
            // above only runs for a recorded pending version).
            PendingPlanId: pendingPlanId,
            CancellationReason: row.CancellationReason,
            // Direction/price/calculation derived from the same
            // pending markers the service enforces, so the surface
            // can never disagree with the gate. A pre-extension
            // scheduled row (kind null) behaves as a downgrade and
            // reads as one. OperationsRestricted is always false
            // since 2027-01-01 (wire compatibility only).
            PendingChangeDirection: row.PendingPlanVersionId is null ? null
                : row.PendingChangeKind ?? PendingChangeKinds.Downgrade,
            PendingChangePrice: row.PendingPlanVersionId is null ? null : pendingChangePrice,
            OperationsRestricted: false,
            RestrictionReason: null,
            PendingChangeCurrentPrice: row.PendingPlanVersionId is null ? null : row.AgreedPrice,
            PendingChangeNewPrice: row.PendingPlanVersionId is null ? null : pendingChangePrice,
            PendingChangeDaysLeft: pendingFacts?.DaysLeft,
            PendingChangeDaysInPeriod: pendingFacts?.DaysInPeriod,
            PendingChangeAmountDue: pendingFacts?.AmountDue,
            PendingChangeAmountPaid: pendingFacts?.AmountPaid,
            PendingChangeAmountOutstanding: pendingFacts is null ? null
                : Math.Max(0m, pendingFacts.AmountDue - pendingFacts.AmountPaid),
            PendingChangeAwaitingAdminAcceptance:
                pendingFacts?.AwaitingAdminAcceptance ?? false,
            PendingChangeImpact: pendingFacts?.Impact);

    // Audit B-07: the entitlement reader's effective-status computation
    // (SubscriptionEntitlementReader.GetStatusAsync), shared so the summary
    // never labels a tenant Active while entitlement operations refuse.
    internal static SubscriptionStatus EffectiveStatusOf(TenantSubscription row, DateTime now)
    {
        if (row.StartsAtUtc > now) return SubscriptionStatus.Pending;
        if (row.CancelAtUtc is { } cancelAt && cancelAt <= now) return SubscriptionStatus.Cancelled;
        if (row.Status == SubscriptionStatus.PastDue)
            return row.GraceEndsAtUtc > now ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        if (row.Status == SubscriptionStatus.Trialing && row.TrialEndsAtUtc is { } trialEnd && trialEnd <= now)
            return trialEnd.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        if (row.Status == SubscriptionStatus.Active && row.CurrentPeriodEndsAtUtc is { } periodEnd && periodEnd <= now)
            return periodEnd.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        return row.Status;
    }

    private async Task<IReadOnlyList<SubscriptionSummaryDto>> ToSummariesAsync(
        IReadOnlyList<TenantSubscription> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return Array.Empty<SubscriptionSummaryDto>();
        var versionIds = rows.Select(x => x.PlanVersionId).Distinct().ToArray();
        var subscriptionIds = rows.Select(x => x.Id).ToArray();
        // B5: active features only, as in ReadEntitlementsAsync.
        var planValues = (await _db.PlanEntitlements.AsNoTracking()
            .Where(x => versionIds.Contains(x.PlanVersionId) && x.Feature.Active)
            .Select(x => new { x.PlanVersionId, Value = new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Plan, x.Feature.Name, x.Feature.Unit, x.Feature.Type) })
            .ToListAsync(ct))
            .Select(x => new
            {
                x.PlanVersionId,
                Value = StampEntitlementDisplay(x.Value, x.Value.FeatureName, x.Value.Unit, x.Value.Type),
            }).ToList();
        var overrides = await _db.Overrides.AsNoTracking().Where(x => subscriptionIds.Contains(x.SubscriptionId))
            .Select(x => new { x.SubscriptionId, Value = new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited, EntitlementSources.Override) })
            .ToListAsync(ct);
        var pendingIds = rows.Where(x => x.PendingPlanVersionId is not null)
            .Select(x => x.PendingPlanVersionId!.Value).Distinct().ToArray();
        var pendingVersions = pendingIds.Length == 0
            ? new Dictionary<Guid, (string Name, Guid PlanId, decimal MonthlyPrice, decimal AnnualPrice)>()
            : (await _db.PlanVersions.AsNoTracking().Where(x => pendingIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Name, x.PlanId, x.MonthlyPrice, x.AnnualPrice }).ToListAsync(ct))
                .ToDictionary(x => x.Id, x => (x.Name, x.PlanId, x.MonthlyPrice, x.AnnualPrice));
        // Upgrade bills for the page, one query (calculation facts
        // included; impact stays single-summary only).
        var upgradeSubscriptionIds = rows
            .Where(x => x.PendingChangeKind == PendingChangeKinds.Upgrade)
            .Select(x => x.Id).ToArray();
        var upgradeInvoiceLists = upgradeSubscriptionIds.Length == 0
            ? new Dictionary<Guid, List<SubscriptionInvoice>>()
            : (await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
                .Where(x => upgradeSubscriptionIds.Contains(x.SubscriptionId)
                    && x.Purpose == "PlanChange"
                    && x.Status != InvoiceStatus.Void)
                .OrderByDescending(x => x.IssuedAtUtc).ToListAsync(ct))
                .GroupBy(x => x.SubscriptionId)
                .ToDictionary(g => g.Key, g => g.ToList());
        if (overrides.Count > 0)
        {
            // B5: overrides on inactive/missing features drop out, matching
            // the entitlement reader (see ReadEntitlementsAsync).
            var overrideDisplay = await _db.Features.AsNoTracking()
                .Where(x => overrides.Select(o => o.Value.FeatureKey).Distinct().Contains(x.Key) && x.Active)
                .ToDictionaryAsync(x => x.Key, x => new { x.Name, x.Unit, x.Type },
                    StringComparer.Ordinal, ct);
            overrides = overrides
                .Where(o => overrideDisplay.ContainsKey(o.Value.FeatureKey))
                .Select(o =>
                {
                    var facts = overrideDisplay[o.Value.FeatureKey];
                    return new
                    {
                        o.SubscriptionId,
                        Value = StampEntitlementDisplay(o.Value, facts.Name, facts.Unit, facts.Type),
                    };
                })
                .ToList();
        }
        // B3: trial markers for every tenant on the page, one query; a row's
        // TrialAlreadyUsed is an EARLIER episode's marker (see ToSummaryAsync).
        // Platform/system operation: cross-tenant by design (platform listing).
        var tenantIds = rows.Select(x => x.TenantId).Distinct().ToArray();
        var trialMarkers = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => tenantIds.Contains(x.TenantId) && x.TrialStartedAtUtc != null)
            .Select(x => new { x.TenantId, x.Id, x.TrialStartedAtUtc }).ToListAsync(ct);
        var planByVersion = planValues.GroupBy(x => x.PlanVersionId).ToDictionary(x => x.Key, x => x.Select(y => y.Value).ToList());
        var overridesBySubscription = overrides.GroupBy(x => x.SubscriptionId)
            .ToDictionary(x => x.Key, x => x.ToDictionary(y => y.Value.FeatureKey, y => y.Value, StringComparer.Ordinal));
        return rows.Select(row =>
        {
            var values = planByVersion.TryGetValue(row.PlanVersionId, out var plan) ? plan.ToList() : new List<EntitlementInput>();
            if (overridesBySubscription.TryGetValue(row.Id, out var tenantOverrides))
            {
                for (var i = 0; i < values.Count; i++)
                    if (tenantOverrides.TryGetValue(values[i].FeatureKey, out var value)) values[i] = value;
                foreach (var value in tenantOverrides.Values)
                    if (values.All(x => x.FeatureKey != value.FeatureKey)) values.Add(value);
            }
            (string Name, Guid PlanId, decimal MonthlyPrice, decimal AnnualPrice)? pending =
                row.PendingPlanVersionId is { } pid
                && pendingVersions.TryGetValue(pid, out var version) ? version : null;
            // Scoped to THIS request (P1-1): an unrelated earlier
            // PlanChange bill is never named as the upgrade bill.
            var upgradeBill = upgradeInvoiceLists.TryGetValue(row.Id, out var bills)
                ? bills.FirstOrDefault(x => IsScopedUpgradeBill(row, x))
                : null;
            PendingChangeFacts? facts = null;
            if (row.PendingPlanVersionId is not null)
            {
                var requestedAt = row.PendingChangeRequestedAtUtc
                    ?? upgradeBill?.IssuedAtUtc ?? UtcNow;
                var periodStart = upgradeBill?.PeriodStartUtc
                    ?? row.CurrentPeriodStartsAtUtc;
                var periodEnd = upgradeBill?.PeriodEndUtc
                    ?? row.PendingChangeAtUtc ?? row.CurrentPeriodEndsAtUtc
                    ?? row.TrialEndsAtUtc ?? requestedAt;
                var daysInPeriod = Math.Max(1,
                    (int)Math.Ceiling((periodEnd - periodStart).TotalDays));
                var daysLeft = Math.Clamp((int)Math.Ceiling(
                    (periodEnd - requestedAt).TotalDays), 0, daysInPeriod);
                var amountDue = upgradeBill?.Total ?? 0m;
                if (row.PendingChangeKind == PendingChangeKinds.Upgrade
                    && upgradeBill is not null && pending is not null)
                {
                    var targetPrice = (row.PendingBillingCycle ?? row.BillingCycle)
                        == BillingCycle.Annual
                        ? pending.Value.AnnualPrice : pending.Value.MonthlyPrice;
                    var (dl, dp, prorated, _, _) = UpgradeProration(row,
                        row.AgreedPrice, targetPrice, periodStart, periodEnd,
                        requestedAt);
                    daysLeft = dl; daysInPeriod = dp;
                    amountDue = Math.Min(amountDue, prorated);
                }
                facts = new PendingChangeFacts(
                    daysLeft, daysInPeriod, amountDue,
                    upgradeBill?.Paid ?? 0m,
                    row.PendingChangeKind == PendingChangeKinds.Upgrade
                        && upgradeBill is not null
                        && amountDue - upgradeBill.Paid <= 0m,
                    Impact: null);
            }
            return Summary(row, values, pending?.Name,
                trialMarkers.Any(m => m.TenantId == row.TenantId && m.Id != row.Id
                    && m.TrialStartedAtUtc <= row.StartsAtUtc),
                pending?.PlanId, upgradeBill?.Id,
                pending is null ? null
                    : (row.PendingBillingCycle ?? row.BillingCycle) == BillingCycle.Annual
                        ? pending.Value.AnnualPrice : pending.Value.MonthlyPrice,
                facts);
        }).ToArray();
    }

    // B-10 safer downgrade: BLOCK scheduling/applying entitlements below
    // current usage, with a clear message. Existing branches/channels are
    // never silently stranded; owner must reduce usage first. Usage port
    // absent/unanswerable fails closed only when target actually reduces a
    // usage-bearing key relative to current effective values.
    /// <summary>J-08 (H-18): losses the downgrade block does not block —
    /// deals, advanced reports and phone alerts grandfather existing
    /// data but stop new creation/reporting/alerting. Naming them at
    /// scheduling time (response + audit) replaces the silent surprise
    /// at renewal. Plain words, no feature keys.</summary>
    // P2 (fix cycle 1): an override edit is not a new plan, so its
    // loss wording must not say "the new plan" — overrideChange
    // switches the subject to the settings change itself.
    private static IReadOnlyList<string> EntitlementLossWarnings(
        IReadOnlyDictionary<string, EntitlementInput> current,
        IReadOnlyDictionary<string, EntitlementInput> target,
        bool overrideChange = false)
    {
        bool Lost(string key) => current.TryGetValue(key, out var cur) && cur.BooleanValue == true
            && (!target.TryGetValue(key, out var next) || next.BooleanValue != true);
        var subject = overrideChange ? "with these settings" : "in the new plan";
        var warnings = new List<string>();
        if (Lost(KnownEntitlementKeys.CatalogDeals))
            warnings.Add($"Deals are not included {subject}: deals you already made keep working, but you will not be able to create new deals.");
        if (Lost(KnownEntitlementKeys.ReportsAdvanced))
            warnings.Add($"Advanced reports are not included {subject}: the basic sales summary and exporting your orders stay available.");
        if (Lost(KnownEntitlementKeys.NotificationsPushAlerts))
            warnings.Add($"Phone alerts are not included {subject}: alerts inside the app keep working, but new-order alerts will not reach your phone.");
        // D-175: losing the kitchen board never strands orders
        // (Orders-page Preparing/Ready and ticket printing keep
        // working), so it warns like deals/reports/alerts instead
        // of blocking. A legacy shop (no explicit current value,
        // board grandfathered) moving to an explicit off is a real
        // loss too, so absent-current counts here.
        var kitchenLost = (!current.TryGetValue(KnownEntitlementKeys.KitchenDisplay, out var kitchenCur)
                || kitchenCur.BooleanValue == true)
            && target.TryGetValue(KnownEntitlementKeys.KitchenDisplay, out var kitchenNext)
            && kitchenNext.BooleanValue != true;
        if (kitchenLost)
            warnings.Add($"Kitchen board is not included {subject}: orders keep working in Orders, but the kitchen board screen will stop showing.");
        return warnings;
    }

    private async Task<string?> DowngradeBlockAsync(Guid tenantId,
        IReadOnlyDictionary<string, EntitlementInput> current,
        IReadOnlyDictionary<string, EntitlementInput> target, CancellationToken ct)
    {
        bool Reduced(string key)
        {
            if (!current.TryGetValue(key, out var cur)) return false;
            if (!target.TryGetValue(key, out var next)) return true;
            if (cur.BooleanValue == true && next.BooleanValue != true) return true;
            // Unlimited is the top of the scale: moving TO it is never a
            // reduction (its NumericValue is null, which the numeric
            // comparison below would otherwise misread as a cut to zero —
            // exposed when fixtures moved from a custom branch_limit key
            // to the real store.max_branches, T6-01).
            if (next.Unlimited) return false;
            if (cur.Unlimited) return true;
            return cur.NumericValue is { } c && (next.NumericValue is null || next.NumericValue < c);
        }
        // Q-02 (L1-11): digital_menu + customization join the guarded
        // set — losing the online menu / published theme at renewal
        // while they are live is the same stranded-usage shape as a
        // channel loss. Employees/zones keep grandfathering by design
        // (existing seats/areas keep working; only new ones block).
        var keys = new[] { KnownEntitlementKeys.StoreMaxBranches, KnownEntitlementKeys.OrderingDineIn,
            KnownEntitlementKeys.OrderingTakeaway, KnownEntitlementKeys.OrderingWhatsApp,
            KnownEntitlementKeys.OrderingDelivery, KnownEntitlementKeys.StoreCustomDomain,
            // MVP-19 + Q-02: employee/zone limits + digital-menu/storefront keys.
            KnownEntitlementKeys.StoreMaxEmployeesPerBranch,
            KnownEntitlementKeys.DeliveryMaxZonesPerBranch,
            KnownEntitlementKeys.StoreDigitalMenu,
            KnownEntitlementKeys.StorefrontCustomization };
        if (!keys.Any(Reduced)) return null;
        SubscriptionUsageDto? usage = null;
        if (_usage is not null)
        {
            try { usage = await _usage.GetUsageAsync(tenantId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { usage = null; }
        }
        if (usage is null)
            return "This change reduces plan features, but current usage could not be checked. Please try again or contact support.";
        var problems = new List<string>();
        // Only keys this change actually reduces can block it. A feature
        // already absent from the current effective set (for example a
        // published menu on a plan that never included digital_menu) is
        // pre-existing state, not a loss caused by this change; letting
        // it block an unrelated override edit strands platform support.
        if (Reduced(KnownEntitlementKeys.StoreMaxBranches)
            && target.TryGetValue(KnownEntitlementKeys.StoreMaxBranches, out var branches)
            && !branches.Unlimited && branches.NumericValue is { } limit && usage.ActiveBranches > limit)
            problems.Add($"you have {usage.ActiveBranches} active branch(es) but the new limit is {limit:0}");
        if (Reduced(KnownEntitlementKeys.StoreMaxBranches)
            && !target.TryGetValue(KnownEntitlementKeys.StoreMaxBranches, out _) && usage.ActiveBranches > 0)
            problems.Add("the new plan has no branch allowance");
        void Channel(string key, bool uses, string label)
        {
            if (Reduced(key) && uses
                && (!target.TryGetValue(key, out var v) || v.BooleanValue != true))
                problems.Add($"{label} is in use but is not included");
        }
        Channel(KnownEntitlementKeys.OrderingDineIn, usage.UsesDineIn, "dine-in ordering");
        Channel(KnownEntitlementKeys.OrderingTakeaway, usage.UsesTakeaway, "takeaway ordering");
        Channel(KnownEntitlementKeys.OrderingWhatsApp, usage.UsesWhatsApp, "WhatsApp ordering");
        Channel(KnownEntitlementKeys.OrderingDelivery, usage.UsesDelivery, "delivery ordering");
        Channel(KnownEntitlementKeys.StoreCustomDomain, usage.UsesCustomDomain, "your custom domain");
        // Q-02 published truth OR MVP-19 coarse usage — either signal
        // blocks the reduction (fail-closed superset).
        Channel(KnownEntitlementKeys.StoreDigitalMenu,
            usage.HasPublishedMenu || usage.UsesDigitalMenu,
            "your online menu (it is published and customers can see it)");
        Channel(KnownEntitlementKeys.StorefrontCustomization,
            usage.HasPublishedTheme || usage.UsesStorefrontCustomization,
            "your shop page colours and style (a theme is published)");
        // MVP-19 numeric legs: zones known from Store; employees unknown
        // (-1) fails closed on a reduction — force path remains explicit.
        if (Reduced(KnownEntitlementKeys.DeliveryMaxZonesPerBranch))
        {
            var zoneLimit = target.TryGetValue(KnownEntitlementKeys.DeliveryMaxZonesPerBranch, out var zv)
                && !zv.Unlimited ? zv.NumericValue : null;
            if (usage.MaxZonesOnBranch > 0 && (zoneLimit is null || usage.MaxZonesOnBranch > zoneLimit))
                problems.Add($"a branch has {usage.MaxZonesOnBranch} delivery area(s) but the new limit is {(zoneLimit is null ? "none" : $"{zoneLimit:0}")}");
        }
        if (Reduced(KnownEntitlementKeys.StoreMaxEmployeesPerBranch))
        {
            var employeeLimit = target.TryGetValue(KnownEntitlementKeys.StoreMaxEmployeesPerBranch, out var ev)
                && !ev.Unlimited ? ev.NumericValue : null;
            if (usage.MaxEmployeesOnBranch < 0)
                problems.Add("staff per branch could not be checked against the new limit");
            else if (usage.MaxEmployeesOnBranch > 0 && (employeeLimit is null || usage.MaxEmployeesOnBranch > employeeLimit))
                problems.Add($"a branch has {usage.MaxEmployeesOnBranch} staff but the new limit is {(employeeLimit is null ? "none" : $"{employeeLimit:0}")}");
        }
        return problems.Count == 0 ? null
            : "This downgrade cannot be scheduled yet: " + string.Join("; ", problems)
              + ". Reduce usage first, then try again. Nothing was changed.";
    }

    /// <summary>Review R3 (M-4): re-check a scheduled plan change against
    /// CURRENT usage at the moment it would take effect (settlement /
    /// lifecycle renewal). Usage can grow between scheduling and renewal;
    /// without this the tenant is stranded at renewal anyway. Returns the
    /// block message, or null when the change may apply.</summary>
    private async Task<string?> PendingDowngradeBlockAsync(
        TenantSubscription row, Guid pendingVersionId, CancellationToken ct)
    {
        var current = await EffectiveEntitlementMapAsync(row, ct);
        var target = (await ReadEntitlementsAsync(pendingVersionId, row.Id, ct))
            .ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
        return await DowngradeBlockAsync(row.TenantId, current, target, ct);
    }

    private async Task<Dictionary<string, EntitlementInput>> EffectiveEntitlementMapAsync(
        TenantSubscription row, CancellationToken ct)
    {
        var values = await ReadEntitlementsAsync(row.PlanVersionId, row.Id, ct);
        return values.ToDictionary(x => x.FeatureKey, StringComparer.Ordinal);
    }

    private async Task<SubscriptionInvoice> CreateInvoiceAsync(TenantSubscription subscription, string purpose,
        string operationKey, DateTime periodStart, DateTime periodEnd, decimal amount, CancellationToken ct,
        string? billedPlanName = null, BillingCycle? billedCycle = null)
    {
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The operation key is globally unique and embeds the owning subscription's id, so the
        // idempotency lookup must find the invoice whichever path (tenant request, platform
        // assignment, lifecycle worker) created it, independent of the ambient tenant.
        // Plan & Bills escapes (2026-12-11): a VOID invoice must not satisfy the
        // lookup. Voiding is how a scheduled cancellation (and now a cancelled
        // scheduled plan change) withdraws a pre-issued bill; returning that
        // void row here left the tenant with no payable invoice forever once
        // the cancellation was undone — RenewAsync and the lifecycle rollover
        // both handed back the void bill. So the lookup covers the key and
        // its ":reissue:" successors: any non-Void invoice is the idempotent
        // result exactly as before, and only when every match is Void is a
        // replacement issued under the next reissue key, at the terms the
        // caller passes in NOW (the current plan's price after a cancelled
        // change, not the voided bill's). Callers still gate resurrection —
        // RenewAsync refuses a Cancelled/Suspended latest episode and any
        // scheduled cancellation, and the lifecycle only rolls current rows —
        // so a reissue can only land on an episode that is legitimately
        // being billed again (including the sanctioned Expired-episode
        // renewal, whose void invoice this likewise stops returning).
        // BILL-07 (§8.5.3 point (b)): every invoice-creation path
        // holds the per-tenant money lock before the lookup and
        // the credit application, inside the caller's transaction
        // (lifecycle row tx / Renew / Assign / RequestPlan wraps).
        // Commission issuance takes the same lock, so one
        // overpayment-credit balance can never be spent twice
        // across the two purposes.
        await LockCreditBalanceAsync(subscription.TenantId, ct);
        var reissuePrefix = operationKey + ":reissue:";
        var existing = await _db.Invoices.IgnoreQueryFilters().Include(x => x.Lines)
            .Where(x => x.OperationKey == operationKey || x.OperationKey.StartsWith(reissuePrefix))
            .OrderBy(x => x.IssuedAtUtc).ToListAsync(ct);
        var live = existing.FirstOrDefault(x => x.Status != InvoiceStatus.Void);
        if (live is not null) return live;
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = subscription.TenantId, SubscriptionId = subscription.Id,
            Number = $"DK-{UtcNow:yyyyMMdd}-{Guid.NewGuid():N}",
            OperationKey = existing.Count == 0 ? operationKey : reissuePrefix + existing.Count,
            Purpose = purpose, IssuedAtUtc = UtcNow,
            // B-06: due at period start + grace (incl. banked extension), the
            // same instant entitlement grace ends; never an arbitrary +14d.
            DueAtUtc = periodStart.AddDays(subscription.GracePeriodDays + subscription.GraceExtensionDays),
            PeriodStartUtc = periodStart, PeriodEndUtc = periodEnd, Currency = subscription.Currency,
            Subtotal = amount, Total = amount, Paid = amount == 0m ? amount : 0m,
            Status = amount == 0m ? InvoiceStatus.Paid : InvoiceStatus.Issued
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            // Audit B-14: the line describes what was billed — callers
            // pricing from a pending/newest version pass its name/cycle;
            // the subscription snapshot still names the outgoing plan.
            Description = $"{billedPlanName ?? subscription.PlanNameSnapshot} subscription ({billedCycle ?? subscription.BillingCycle})",
            Quantity = 1, UnitPrice = amount, Amount = amount
        });
        _db.Invoices.Add(invoice);
        // Must-fix 2: unspent overpayment credit applies to this next
        // invoice automatically (same currency, FIFO by source payment,
        // ledger rows staged for the caller's save). A fully covered
        // invoice is born Paid; activation is the caller's leg
        // (CreateInitialInvoiceAsync / RenewAsync / lifecycle), exactly
        // as the zero-price invoice's activation already is.
        await ApplyCreditBalanceAsync(invoice, ct);
        if (existing.Count > 0)
            await AddAuditAsync(subscription.TenantId, "invoice.reissued", "invoice", invoice.Id,
                $"Replaces voided invoice {existing[^1].Number} for the same billing period.", ct);
        return invoice;
    }

    private static string NormalizeCurrency(string? currency)
        => (currency ?? "").Trim().ToUpperInvariant();

    // Parses a submitted payment method into the controlled vocabulary (D-037).
    // Case-insensitive, but the input must BE the enum name in some casing — the
    // round-trip comparison rejects the numeric spellings Enum.TryParse would
    // otherwise accept ("1" parsing to JazzCash). Callers store the canonical
    // parsed.ToString() so every row carries exactly one spelling per method.
    private static bool TryParsePaymentMethod(string? method, out PaymentMethod parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(method)) return false;
        if (!Enum.TryParse<PaymentMethod>(method.Trim(), ignoreCase: true, out parsed)) return false;
        return string.Equals(method.Trim(), parsed.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static SubscriptionPage<T> Page<T>(IReadOnlyList<T> items, int page, int size, int total)
        => new(items, page, size, total);

    private static (int Page, int Size) NormalizePage(int page, int size)
        => (Math.Max(1, page), Math.Clamp(size, 1, 100));
}
