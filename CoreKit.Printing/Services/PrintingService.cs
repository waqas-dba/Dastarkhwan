using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Printing.Contracts;
using CoreKit.Printing.Domain;
using CoreKit.Printing.Persistence;
using CoreKit.Printing.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Printing.Services;

/// <summary>
/// The Printing module service (D-173): branch print policy and the
/// customer-receipt / kitchen-ticket print documents, extracted from
/// Store (policy columns + settings operation) and the Orders
/// receipt projection (document composition) with behaviour parity.
/// Cross-module facts arrive only through the Printing.Contracts
/// ports (implemented in Integration); this module references no
/// Store/Orders contracts. Printing performs zero mutations beyond
/// the settings write: a document read never changes order status,
/// and branch policy gates the print action in the UI, never the
/// document read.
///
/// Feature flag (first consumer, owner 2026-12-20): the
/// printing.enabled flag is evaluated server-side here, AFTER the
/// permission/tenant/branch legs, before generating a receipt or
/// kitchen print document and before changing printer settings —
/// flag AND permission are both required, and the tenant comes from
/// the resolved tenant context, never from client input. Viewing
/// printer settings is deliberately NOT gated (gating the read
/// would make clients fall back to printing-on defaults and show
/// print actions the server then refuses); test print is a local
/// browser action with no server leg and stays available. Orders,
/// payments and the kitchen board are untouched by the flag.
/// </summary>
public sealed partial class PrintingService : IPrintingService
{
    private readonly PrintingDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IPrintingPermissionChecker? _permissions;
    private readonly IPrintingTenantStatusChecker? _tenantStatus;
    private readonly IPrintingBranchPort? _branches;
    private readonly IPrintingOrderPort? _orders;
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<PrintingService>? _logger;
    private readonly IValidator<UpdateBranchPrintSettingsRequest> _settingsValidator;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly IFeatureFlagEvaluator? _featureFlags;

    public PrintingService(PrintingDbContext db, ICurrentTenant tenant, IHttpContextAccessor http,
        TimeProvider time,
        IPrintingPermissionChecker? permissions = null,
        IPrintingTenantStatusChecker? tenantStatus = null,
        IPrintingBranchPort? branches = null,
        IPrintingOrderPort? orders = null,
        IRlsSystemScope? rls = null,
        ILogger<PrintingService>? logger = null,
        IValidator<UpdateBranchPrintSettingsRequest>? settingsValidator = null,
        IBranchAccessGuard? branchGuard = null,
        IFeatureFlagEvaluator? featureFlags = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _permissions = permissions; _tenantStatus = tenantStatus;
        _branches = branches; _orders = orders;
        _rls = rls; _logger = logger;
        _settingsValidator = settingsValidator ?? new UpdateBranchPrintSettingsRequestValidator();
        _branchGuard = branchGuard;
        _featureFlags = featureFlags;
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

    private static PrintingResult<T> Fail<T>(string code, string message, int status = 400)
        => PrintingResult<T>.Fail(code, message, status);

    private static PrintingResult<T> Forbidden<T>()
        => Fail<T>("printing.forbidden",
            "The current user does not have permission to perform this printing operation.", 403);

    /// <summary>Any-of guard. A branch-only holder of a branch-allowable
    /// permission passes the preamble; the own-branch narrowing below
    /// is the authoritative check (the Delivery GuardAny precedent).</summary>
    private async Task<PrintingResult<T>?> GuardAnyAsync<T>(
        string[] permissions, CancellationToken ct, bool fresh = false)
    {
        if (ActorId is null || _permissions is null) return Forbidden<T>();
        foreach (var permission in permissions)
        {
            if (fresh ? await _permissions.HasFreshPermissionAsync(permission, ct)
                      : await _permissions.HasPermissionAsync(permission, ct)) return null;
            if (_branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
            {
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                if (branches is null || branches.Count > 0) return null;
            }
        }
        return Forbidden<T>();
    }

    private async Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct)
    {
        if (_tenantStatus is null) return false;
        try { return await _tenantStatus.IsActiveAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<(Guid TenantId, PrintingResult<T>? Failure)> PreambleAnyAsync<T>(
        string[] permissions, CancellationToken ct, bool fresh = false)
    {
        if (await GuardAnyAsync<T>(permissions, ct, fresh) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await IsTenantActiveAsync(tenantId, ct))
            return (Guid.Empty, Fail<T>("printing.tenant_suspended",
                "The tenant is not active; printing operations are unavailable.", 403));
        return (tenantId, null);
    }

    /// <summary>The printing.enabled feature-flag leg, evaluated
    /// only after permission, tenant and branch/order existence have
    /// passed, so a caller without permission still gets the
    /// permission refusal and an unknown branch/order still answers
    /// not-found. Fail closed on every non-granting shape: empty
    /// tenant, evaluator not wired, evaluator throwing, or the flag
    /// simply off (born dark, Nobody, Block, kill switch, or a flag
    /// store failure all evaluate off). Caller cancellation
    /// propagates. The refusal is the module's existing problem
    /// envelope with a stable code the client can match.</summary>
    private async Task<PrintingResult<T>?> FeatureGateAsync<T>(
        Guid tenantId, CancellationToken ct)
    {
        if (tenantId != Guid.Empty && _featureFlags is not null)
        {
            try
            {
                if (await _featureFlags.IsEnabledAsync(
                        KnownFeatureFlags.PrintingEnabled, tenantId, ct))
                    return null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning(ex,
                    "Printing refused for tenant {TenantId}: the printing feature flag could not be evaluated.",
                    tenantId);
            }
        }
        return Fail<T>("printing.feature_disabled",
            "Printing is turned off for this business right now.", 403);
    }

    /// <summary>Own-branch narrowing: any of the given permissions held
    /// tenant-wide or for THIS branch. Another branch's grant refuses.
    /// An unwired branch guard passes (partial composition; the
    /// preamble's permission check already ran — the Store precedent).</summary>
    private async Task<PrintingResult<T>?> GuardBranchAnyAsync<T>(
        Guid branchId, string[] permissions, CancellationToken ct, bool fresh = false)
    {
        if (_branchGuard is null) return null;
        foreach (var permission in permissions)
        {
            if (await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct))
                return null;
        }
        return Forbidden<T>();
    }

    /// <summary>Settings write narrowing: tenant store.manage, or
    /// branches.manage for THIS branch (the channels precedent, so a
    /// Branch Manager configures their own branch).</summary>
    private async Task<PrintingResult<T>?> GuardBranchWriteAsync<T>(Guid branchId, CancellationToken ct)
    {
        if (_branchGuard is null) return null;
        if (await _branchGuard.HasTenantPermissionAsync(
                PrintingPermissionNames.StoreManage, fresh: true, ct)) return null;
        return await GuardBranchAnyAsync<T>(
            branchId, new[] { PrintingPermissionNames.BranchManage }, ct, fresh: true);
    }

    private async Task<PrintingResult<T>?> FirstValidationErrorAsync<T>(
        UpdateBranchPrintSettingsRequest request, CancellationToken ct)
    {
        var validation = await _settingsValidator.ValidateAsync(request, ct);
        if (validation.IsValid) return null;
        var fieldErrors = validation.Errors
            .Select(e => new PrintingFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct()
            .Take(50)
            .ToArray();
        return PrintingResult<T>.Fail("printing.validation",
            validation.Errors[0].ErrorMessage, 400, fieldErrors);
    }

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

    private async Task<PrintingResult<T>?> TrySaveAsync<T>(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("printing.concurrency_conflict",
                "The print settings were changed by someone else; reload and retry.", 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Load-or-create first-write race: a concurrent writer
            // inserted the unique (tenant, branch) row first. Answer
            // the concurrency result — never a 500.
            _db.ChangeTracker.Clear();
            return Fail<T>("printing.concurrency_conflict",
                "The print settings were changed by someone else; reload and retry.", 409);
        }
    }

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

    private static string? CleanText(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private void StageAudit(Guid tenantId, Guid? branchId, string operation,
        string entityType, Guid entityId, string? reason)
    {
        _db.AuditLogs.Add(new PrintingAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
            Operation = operation, EntityType = entityType,
            EntityId = entityId.ToString("N"), ActorId = ActorId,
            Reason = string.IsNullOrWhiteSpace(reason) ? null
                : reason.Trim()[..Math.Min(500, reason.Trim().Length)],
            OccurredAtUtc = UtcNow
        });
    }

    // -- Settings -----------------------------------------------------------

    private Task<BranchPrintSettings?> SettingsRowAsync(
        Guid tenantId, Guid branchId, bool tracking, CancellationToken ct)
    {
        var q = _db.BranchSettings.IgnoreQueryFilters();
        if (!tracking) q = q.AsNoTracking();
        return q.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BranchId == branchId, ct);
    }

    /// <summary>No row = defaults (all on, no footer).</summary>
    private static BranchPrintSettingsDto ToSettingsDto(Guid branchId, BranchPrintSettings? row)
        => new(branchId,
            row?.ReceiptPrintingEnabled ?? true,
            row?.KitchenPrintingEnabled ?? true,
            row?.ShowLogoOnReceipt ?? true,
            row?.ReceiptFooterText);

    // Deliberately NOT feature-flag gated: settings read stays
    // available while printing is off, so clients and support see
    // the real saved policy instead of degrading to defaults.
    public async Task<PrintingResult<BranchPrintSettingsDto>> GetSettingsAsync(
        Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<BranchPrintSettingsDto>(
            new[]
            {
                PrintingPermissionNames.StoreView, PrintingPermissionNames.OrdersView,
                PrintingPermissionNames.KitchenView
            }, ct);
        if (failure is not null) return failure;
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null)
            return Fail<BranchPrintSettingsDto>("printing.not_found", "Branch was not found.", 404);
        if (await GuardBranchAnyAsync<BranchPrintSettingsDto>(branchId, new[]
            {
                PrintingPermissionNames.StoreView, PrintingPermissionNames.OrdersView,
                PrintingPermissionNames.KitchenView
            }, ct) is { } branchGuard)
            return branchGuard;
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        return PrintingResult<BranchPrintSettingsDto>.Success(ToSettingsDto(branchId, row));
    }

    public async Task<PrintingResult<BranchPrintSettingsDto>> UpdateSettingsAsync(
        Guid branchId, UpdateBranchPrintSettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<BranchPrintSettingsDto>(
            new[] { PrintingPermissionNames.StoreManage, PrintingPermissionNames.BranchManage },
            ct, fresh: true);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<BranchPrintSettingsDto>("printing.validation", "Print settings are required.");
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null)
            return Fail<BranchPrintSettingsDto>("printing.not_found", "Branch was not found.", 404);
        if (await GuardBranchWriteAsync<BranchPrintSettingsDto>(branchId, ct) is { } writeGuard)
            return writeGuard;
        if (await FirstValidationErrorAsync<BranchPrintSettingsDto>(request, ct) is { } validation)
            return validation;
        // Closed freeze (D-172 parity): a Closed store freezes branch
        // writes; a Closed branch's policy can no longer be changed.
        if (branch.IsStoreClosed)
            return Fail<BranchPrintSettingsDto>("printing.invalid_transition",
                "The store is Closed; its branches can no longer be changed.", 409);
        if (branch.IsBranchClosed)
            return Fail<BranchPrintSettingsDto>("printing.invalid_transition",
                "A Closed branch's print settings can no longer be changed.", 409);
        // Feature-flag leg: changing printer settings is gated;
        // viewing them (GetSettingsAsync) is not.
        if (await FeatureGateAsync<BranchPrintSettingsDto>(tenantId, ct) is { } flagGate)
            return flagGate;

        var row = await SettingsRowAsync(tenantId, branchId, tracking: true, ct);
        var current = ToSettingsDto(branchId, row);
        // A blank footer clears back to the built-in thank-you line.
        var footer = CleanText(request.ReceiptFooterText);
        // No change requested: success with no save and no audit row.
        if (request.ReceiptPrintingEnabled == current.ReceiptPrintingEnabled
            && request.KitchenPrintingEnabled == current.KitchenPrintingEnabled
            && request.ShowLogoOnReceipt == current.ShowLogoOnReceipt
            && footer == current.ReceiptFooterText)
            return PrintingResult<BranchPrintSettingsDto>.Success(current);

        if (row is null)
        {
            row = new BranchPrintSettings
            {
                Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.BranchSettings.Add(row);
        }
        row.ReceiptPrintingEnabled = request.ReceiptPrintingEnabled;
        row.KitchenPrintingEnabled = request.KitchenPrintingEnabled;
        row.ShowLogoOnReceipt = request.ShowLogoOnReceipt;
        row.ReceiptFooterText = footer;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(tenantId, branchId, "branch.print_settings_updated", "branch", branchId, null);
        if (await TrySaveAsync<BranchPrintSettingsDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Print settings updated for branch {BranchId} of tenant {TenantId}.",
            branchId, tenantId);
        return PrintingResult<BranchPrintSettingsDto>.Success(ToSettingsDto(branchId, row));
    }

    // -- Documents ----------------------------------------------------------

    /// <summary>Shared document preamble: any-of permission, tenant,
    /// snapshot resolution (foreign ≡ missing, 404), then the
    /// own-branch narrowing on the ORDER's branch. The snapshot port
    /// itself carries no permission leg — enforcement lives here,
    /// which is what lets kitchen.view-only staff read the kitchen
    /// document without orders.view.</summary>
    private async Task<(Guid TenantId, PrintingOrderSnapshotDto? Snapshot, PrintingResult<T>? Failure)>
        DocumentPreambleAsync<T>(Guid orderId, string[] permissions, CancellationToken ct)
    {
        var (tenantId, failure) = await PreambleAnyAsync<T>(permissions, ct);
        if (failure is not null) return (Guid.Empty, null, failure);
        var snapshot = _orders is null
            ? null
            : await _orders.GetOrderSnapshotAsync(tenantId, orderId, ct);
        if (snapshot is null)
            return (tenantId, null,
                Fail<T>("printing.not_found", "Order was not found.", 404));
        if (await GuardBranchAnyAsync<T>(snapshot.BranchId, permissions, ct) is { } branchGuard)
            return (tenantId, null, branchGuard);
        // Feature-flag leg: generating either print document is
        // gated. The order itself is untouched — staff fall back to
        // the order/kitchen screens while printing is off.
        if (await FeatureGateAsync<T>(tenantId, ct) is { } flagGate)
            return (tenantId, null, flagGate);
        return (tenantId, snapshot, null);
    }

    public async Task<PrintingResult<ReceiptPrintDocumentDto>> GetReceiptDocumentAsync(
        Guid orderId, CancellationToken ct = default)
    {
        var (tenantId, snapshot, failure) = await DocumentPreambleAsync<ReceiptPrintDocumentDto>(
            orderId, new[] { PrintingPermissionNames.OrdersView }, ct);
        if (failure is not null) return failure;
        var identity = _branches is null
            ? null
            : await _branches.GetBranchIdentityAsync(tenantId, snapshot!.BranchId, ct);
        var settings = ToSettingsDto(snapshot!.BranchId,
            await SettingsRowAsync(tenantId, snapshot.BranchId, tracking: false, ct));
        return PrintingResult<ReceiptPrintDocumentDto>.Success(new ReceiptPrintDocumentDto(
            snapshot.OrderId, snapshot.BranchId, snapshot.OrderNumber,
            snapshot.StoreName, snapshot.BranchName,
            identity?.StoreLogoUrl, identity?.StorePhone, identity?.BranchPhone,
            identity?.BranchAddress, identity?.BranchTimezone,
            snapshot.OrderType, snapshot.OrderStatus, snapshot.PaymentStatus,
            snapshot.PaymentIntent, snapshot.TableName, snapshot.SectionName,
            snapshot.CustomerName, snapshot.CustomerPhone, snapshot.DeliveryAddress,
            snapshot.DeliveryInstructions, snapshot.Notes,
            snapshot.Items.Select(i => new ReceiptPrintItemDto(
                i.ProductName, i.VariantName, i.Quantity, i.UnitPrice, i.LineTotal,
                i.Notes, i.Modifiers, i.IsDeal, i.DealComponents,
                i.OriginalUnitPrice, i.SavingsAmount)).ToArray(),
            snapshot.Subtotal, snapshot.DiscountAmount,
            snapshot.TaxRatePercent, snapshot.TaxAmount,
            snapshot.ServiceChargeRatePercent, snapshot.ServiceChargeAmount,
            snapshot.DeliveryCharge, snapshot.Total, snapshot.Currency,
            snapshot.AmountPaid, snapshot.AmountRefunded, snapshot.OutstandingAmount,
            snapshot.CreatedAtUtc, settings));
    }

    public async Task<PrintingResult<KitchenPrintDocumentDto>> GetKitchenDocumentAsync(
        Guid orderId, CancellationToken ct = default)
    {
        var (tenantId, snapshot, failure) = await DocumentPreambleAsync<KitchenPrintDocumentDto>(
            orderId,
            new[] { PrintingPermissionNames.KitchenView, PrintingPermissionNames.OrdersView }, ct);
        if (failure is not null) return failure;
        var identity = _branches is null
            ? null
            : await _branches.GetBranchIdentityAsync(tenantId, snapshot!.BranchId, ct);
        var settings = ToSettingsDto(snapshot!.BranchId,
            await SettingsRowAsync(tenantId, snapshot.BranchId, tracking: false, ct));
        return PrintingResult<KitchenPrintDocumentDto>.Success(new KitchenPrintDocumentDto(
            snapshot.OrderId, snapshot.BranchId, snapshot.OrderNumber,
            snapshot.BranchName, identity?.BranchTimezone,
            snapshot.OrderType, snapshot.TableName, snapshot.SectionName,
            snapshot.CustomerName, snapshot.Notes,
            snapshot.Items.Select(i => new KitchenPrintItemDto(
                i.ProductName, i.VariantName, i.Quantity, i.Notes, i.PrepNotes,
                i.Modifiers.Select(m => new KitchenPrintModifierDto(m.Name)).ToArray(),
                i.IsDeal, i.DealComponents)).ToArray(),
            snapshot.CreatedAtUtc, settings.KitchenPrintingEnabled));
    }
}
