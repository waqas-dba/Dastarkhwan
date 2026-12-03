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
    private readonly SubscriptionDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ITenantIdLookup? _tenantLookup;

    public SubscriptionService(SubscriptionDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        ITenantIdLookup? tenantLookup = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time; _tenantLookup = tenantLookup;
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

    // Only a PostgreSQL unique violation (SQLSTATE 23505) proves the caller lost an insert
    // race against one of the module's unique indexes; any other database failure must
    // surface instead of being misreported as a conflict (F-07). Mirrors the unit-of-work
    // constraint checks in Tenant and Access.
    private static bool IsUniqueViolation(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: "23505" };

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
            row.CancelAtUtc, await ReadEntitlementsAsync(row.PlanVersionId, row.Id, ct));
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
                row.CancelAtUtc, values);
        }).ToArray();
    }

    private async Task<SubscriptionInvoice> CreateInvoiceAsync(TenantSubscription subscription, string purpose,
        string operationKey, DateTime periodStart, DateTime periodEnd, decimal amount, CancellationToken ct)
    {
        var existing = await _db.Invoices.Include(x => x.Lines).FirstOrDefaultAsync(x => x.OperationKey == operationKey, ct);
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

    private static SubscriptionPage<T> Page<T>(IReadOnlyList<T> items, int page, int size, int total)
        => new(items, page, size, total);

    private static (int Page, int Size) NormalizePage(int page, int size)
        => (Math.Max(1, page), Math.Clamp(size, 1, 100));
}
