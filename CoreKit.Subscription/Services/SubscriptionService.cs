using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public interface ISubscriptionLifecycleProcessor
{
    Task<int> ProcessDueAsync(int batchSize, CancellationToken ct = default);
}

public sealed partial class SubscriptionService : ISubscriptionService, ISubscriptionLifecycleProcessor
{
    private const decimal MaxSubscriptionPrice = 9999999999999999.99m;
    private const decimal MaxEntitlementValue = 99999999999999.9999m;
    private const int MaxEntitlementsPerPlanVersion = 100;
    private readonly SubscriptionDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ITenantIdLookup? _tenantLookup;
    private readonly ISubscriptionPermissionChecker? _permissions;
    private readonly SubscriptionOptions _options;

    public SubscriptionService(SubscriptionDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        ITenantIdLookup? tenantLookup = null, ISubscriptionPermissionChecker? permissions = null,
        SubscriptionOptions? options = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time; _tenantLookup = tenantLookup; _permissions = permissions;
        _options = options ?? new SubscriptionOptions();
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

    // ---------------------------------------------------------------------------
    // Service-layer authorization (D-030). The endpoints already require these exact
    // permissions; the service re-checks them so the operations stay safe when reached
    // through any other composition path (a future module, a background job, a test
    // harness) instead of only through the HTTP endpoints.
    //
    // The rule:
    //  - No authenticated actor (background lifecycle worker, seeder, direct system
    //    composition), or an explicit SubscriptionSystemCall scope (onboarding's trial
    //    auto-start, which runs inside the signup request but is the platform's own
    //    provisioning): the caller is server code inside the trust boundary — proceed.
    //  - An authenticated actor outside a system scope: the operation's permission MUST
    //    be confirmed through ISubscriptionPermissionChecker. A missing checker fails
    //    closed — an actor-driven call in a composition that never wired the checker
    //    gets nothing.
    //  - Platform operations answer against the platform scope; tenant writes use the
    //    fresh (cache-bypassing) check; tenant reads use the standard check — the same
    //    choices the Tenant module's services make.
    // ---------------------------------------------------------------------------

    private const string ForbiddenCode = "subscription.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this subscription operation.";

    private bool GuardApplies => ActorId is not null && !SubscriptionSystemCall.IsActive;

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<SubscriptionResult<T>?> GuardPlatformAsync<T>(string permission, CancellationToken ct)
    {
        if (!GuardApplies) return null;
        if (_permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        return await _permissions.HasPlatformPermissionAsync(permission, ct)
            ? null : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<SubscriptionResult<T>?> GuardTenantAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (!GuardApplies) return null;
        if (_permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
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
        if (!GuardApplies) return true;
        if (_permissions is null) return false;
        return await _permissions.HasPlatformPermissionAsync(permission, ct);
    }

    /// <summary>Tenant-scope counterpart of <see cref="GuardPlatformListAsync"/> for paged lists.</summary>
    private async Task<bool> GuardTenantListAsync(string permission, CancellationToken ct)
    {
        if (!GuardApplies) return true;
        if (_permissions is null) return false;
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
    private static bool IsUniqueViolation(DbUpdateException exception)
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
        _db.AuditLogs.Add(new SubscriptionAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Operation = operation, EntityType = entityType,
            EntityId = entityId.ToString("N"), ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
        await Task.CompletedTask;
    }

    private static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var clean = reason.Trim();
        return clean.Length <= 500 ? clean : clean[..500];
    }

    private static DateTime AddCycle(DateTime start, BillingCycle cycle)
        => cycle == BillingCycle.Annual ? start.AddYears(1) : start.AddMonths(1);

    private static decimal PriceFor(SubscriptionPlanVersion version, BillingCycle cycle)
        => cycle == BillingCycle.Annual ? version.AnnualPrice : version.MonthlyPrice;

    private async Task<List<EntitlementInput>> ReadEntitlementsAsync(Guid planVersionId, Guid? subscriptionId = null,
        CancellationToken ct = default)
    {
        var plan = await _db.PlanEntitlements.AsNoTracking().Where(x => x.PlanVersionId == planVersionId)
            .Select(x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited)).ToListAsync(ct);
        if (subscriptionId is null) return plan;
        var overrides = await _db.Overrides.AsNoTracking().Where(x => x.SubscriptionId == subscriptionId)
            .ToDictionaryAsync(x => x.FeatureKey, x => new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited), ct);
        for (var i = 0; i < plan.Count; i++)
            if (overrides.TryGetValue(plan[i].FeatureKey, out var value)) plan[i] = value;
        foreach (var value in overrides.Values)
            if (plan.All(x => x.FeatureKey != value.FeatureKey)) plan.Add(value);
        return plan;
    }

    private async Task<SubscriptionSummaryDto> ToSummaryAsync(TenantSubscription row, CancellationToken ct)
    {
        return new SubscriptionSummaryDto(row.Id, row.TenantId, row.PlanId, row.PlanVersionId,
            row.PlanNameSnapshot, row.PlanVersionNumber, row.Status, row.BillingCycle, row.AgreedPrice,
            row.Currency, row.StartsAtUtc, row.CurrentPeriodEndsAtUtc, row.TrialEndsAtUtc, row.GraceEndsAtUtc,
            row.GraceExtensionDays, row.CancelAtUtc, await ReadEntitlementsAsync(row.PlanVersionId, row.Id, ct));
    }

    private async Task<IReadOnlyList<SubscriptionSummaryDto>> ToSummariesAsync(
        IReadOnlyList<TenantSubscription> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return Array.Empty<SubscriptionSummaryDto>();
        var versionIds = rows.Select(x => x.PlanVersionId).Distinct().ToArray();
        var subscriptionIds = rows.Select(x => x.Id).ToArray();
        var planValues = await _db.PlanEntitlements.AsNoTracking().Where(x => versionIds.Contains(x.PlanVersionId))
            .Select(x => new { x.PlanVersionId, Value = new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited) })
            .ToListAsync(ct);
        var overrides = await _db.Overrides.AsNoTracking().Where(x => subscriptionIds.Contains(x.SubscriptionId))
            .Select(x => new { x.SubscriptionId, Value = new EntitlementInput(x.FeatureKey, x.BooleanValue, x.NumericValue, x.Unlimited) })
            .ToListAsync(ct);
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
            return new SubscriptionSummaryDto(row.Id, row.TenantId, row.PlanId, row.PlanVersionId,
                row.PlanNameSnapshot, row.PlanVersionNumber, row.Status, row.BillingCycle, row.AgreedPrice,
                row.Currency, row.StartsAtUtc, row.CurrentPeriodEndsAtUtc, row.TrialEndsAtUtc, row.GraceEndsAtUtc,
                row.GraceExtensionDays, row.CancelAtUtc, values);
        }).ToArray();
    }

    private async Task<SubscriptionInvoice> CreateInvoiceAsync(TenantSubscription subscription, string purpose,
        string operationKey, DateTime periodStart, DateTime periodEnd, decimal amount, CancellationToken ct)
    {
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The operation key is globally unique and embeds the owning subscription's id, so the
        // idempotency lookup must find the invoice whichever path (tenant request, platform
        // assignment, lifecycle worker) created it, independent of the ambient tenant.
        var existing = await _db.Invoices.IgnoreQueryFilters().Include(x => x.Lines).FirstOrDefaultAsync(x => x.OperationKey == operationKey, ct);
        if (existing is not null) return existing;
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = subscription.TenantId, SubscriptionId = subscription.Id,
            Number = $"DK-{UtcNow:yyyyMMdd}-{Guid.NewGuid():N}", OperationKey = operationKey,
            Purpose = purpose, IssuedAtUtc = UtcNow, DueAtUtc = UtcNow.AddDays(14),
            PeriodStartUtc = periodStart, PeriodEndUtc = periodEnd, Currency = subscription.Currency,
            Subtotal = amount, Total = amount, Paid = amount == 0m ? amount : 0m,
            Status = amount == 0m ? InvoiceStatus.Paid : InvoiceStatus.Issued
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id,
            Description = $"{subscription.PlanNameSnapshot} subscription ({subscription.BillingCycle})",
            Quantity = 1, UnitPrice = amount, Amount = amount
        });
        _db.Invoices.Add(invoice);
        await Task.CompletedTask;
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
