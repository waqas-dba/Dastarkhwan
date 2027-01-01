using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Validation;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Catalog.Services;

public sealed partial class CatalogService : ICatalogService, ICatalogExcelService, ICatalogMenuSummaryReader, ICatalogFirstFoodService, ICatalogMediaReferences
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly CatalogDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IStoreResolver? _stores;
    private readonly ICatalogPermissionChecker? _permissions;
    private readonly ICatalogTenantStatusChecker? _tenantStatus;
    private readonly ILogger<CatalogService>? _logger;
    private readonly IBranchResolver? _branches;
    private readonly ISubscriptionEntitlementReader? _entitlements;
    private readonly IRlsSystemScope? _rls;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly IMediaReferenceVerifier? _mediaVerifier;
    private readonly IValidator<CreateCatalogProductRequest> _createProductValidator;
    private readonly IValidator<UpdateCatalogProductRequest> _updateProductValidator;
    private readonly IValidator<CreateCatalogMenuRequest> _createMenuValidator;
    private readonly IValidator<UpdateCatalogMenuRequest> _updateMenuValidator;
    private readonly IValidator<CreateCatalogMenuSectionRequest> _createSectionValidator;
    private readonly IValidator<UpdateCatalogMenuSectionRequest> _updateSectionValidator;
    private readonly IValidator<CreateCatalogMenuItemRequest> _createItemValidator;
    private readonly IValidator<UpdateCatalogMenuItemRequest> _updateItemValidator;
    private readonly IValidator<CreateCatalogVariantRequest> _createVariantValidator;
    private readonly IValidator<UpdateCatalogVariantRequest> _updateVariantValidator;
    private readonly IValidator<CreateCatalogModifierGroupRequest> _createGroupValidator;
    private readonly IValidator<UpdateCatalogModifierGroupRequest> _updateGroupValidator;
    private readonly IValidator<CreateCatalogModifierRequest> _createModifierValidator;
    private readonly IValidator<UpdateCatalogModifierRequest> _updateModifierValidator;
    private readonly IValidator<SetCatalogBranchOverrideRequest> _setOverrideValidator;
    private readonly IValidator<SetCatalogMenuBranchesRequest> _setMenuBranchesValidator;
    private readonly IValidator<BulkAvailabilityRequest> _bulkAvailabilityValidator;
    private readonly IValidator<BulkPriceRequest> _bulkPriceValidator;
    private readonly IValidator<StageCatalogImportRowsRequest> _stageImportRowsValidator;
    private readonly IValidator<ReorderCatalogMenuRequest> _reorderMenuValidator;

    public CatalogService(CatalogDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        IStoreResolver? stores = null, ICatalogPermissionChecker? permissions = null,
        ICatalogTenantStatusChecker? tenantStatus = null, ILogger<CatalogService>? logger = null,
        IBranchResolver? branches = null, ISubscriptionEntitlementReader? entitlements = null,
        IValidator<CreateCatalogProductRequest>? createProductValidator = null,
        IValidator<UpdateCatalogProductRequest>? updateProductValidator = null,
        IValidator<CreateCatalogMenuRequest>? createMenuValidator = null,
        IValidator<UpdateCatalogMenuRequest>? updateMenuValidator = null,
        IValidator<CreateCatalogMenuSectionRequest>? createSectionValidator = null,
        IValidator<UpdateCatalogMenuSectionRequest>? updateSectionValidator = null,
        IValidator<CreateCatalogMenuItemRequest>? createItemValidator = null,
        IValidator<UpdateCatalogMenuItemRequest>? updateItemValidator = null,
        IValidator<CreateCatalogVariantRequest>? createVariantValidator = null,
        IValidator<UpdateCatalogVariantRequest>? updateVariantValidator = null,
        IValidator<CreateCatalogModifierGroupRequest>? createGroupValidator = null,
        IValidator<UpdateCatalogModifierGroupRequest>? updateGroupValidator = null,
        IValidator<CreateCatalogModifierRequest>? createModifierValidator = null,
        IValidator<UpdateCatalogModifierRequest>? updateModifierValidator = null,
        IValidator<SetCatalogBranchOverrideRequest>? setOverrideValidator = null,
        IValidator<SetCatalogMenuBranchesRequest>? setMenuBranchesValidator = null,
        IValidator<BulkAvailabilityRequest>? bulkAvailabilityValidator = null,
        IValidator<BulkPriceRequest>? bulkPriceValidator = null,
        IValidator<StageCatalogImportRowsRequest>? stageImportRowsValidator = null,
        IValidator<ReorderCatalogMenuRequest>? reorderMenuValidator = null,
        IRlsSystemScope? rls = null,
        IBranchAccessGuard? branchGuard = null,
        IMediaReferenceVerifier? mediaVerifier = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time; _stores = stores;
        _permissions = permissions; _tenantStatus = tenantStatus; _branches = branches;
        _entitlements = entitlements; _rls = rls; _branchGuard = branchGuard;
        _mediaVerifier = mediaVerifier;
        // Request-shape validators (FluentValidation Stage 4): optional so
        // hand-built instances (tools, tests) keep working with the module's
        // own validators; production composition supplies the registered
        // instances (AddCatalog).
        _createProductValidator = createProductValidator ?? new CreateCatalogProductRequestValidator();
        _updateProductValidator = updateProductValidator ?? new UpdateCatalogProductRequestValidator();
        _createMenuValidator = createMenuValidator ?? new CreateCatalogMenuRequestValidator();
        _updateMenuValidator = updateMenuValidator ?? new UpdateCatalogMenuRequestValidator();
        _createSectionValidator = createSectionValidator ?? new CreateCatalogMenuSectionRequestValidator();
        _updateSectionValidator = updateSectionValidator ?? new UpdateCatalogMenuSectionRequestValidator();
        _createItemValidator = createItemValidator ?? new CreateCatalogMenuItemRequestValidator();
        _updateItemValidator = updateItemValidator ?? new UpdateCatalogMenuItemRequestValidator();
        _createVariantValidator = createVariantValidator ?? new CreateCatalogVariantRequestValidator();
        _updateVariantValidator = updateVariantValidator ?? new UpdateCatalogVariantRequestValidator();
        _createGroupValidator = createGroupValidator ?? new CreateCatalogModifierGroupRequestValidator();
        _updateGroupValidator = updateGroupValidator ?? new UpdateCatalogModifierGroupRequestValidator();
        _createModifierValidator = createModifierValidator ?? new CreateCatalogModifierRequestValidator();
        _updateModifierValidator = updateModifierValidator ?? new UpdateCatalogModifierRequestValidator();
        _setOverrideValidator = setOverrideValidator ?? new SetCatalogBranchOverrideRequestValidator();
        _setMenuBranchesValidator = setMenuBranchesValidator ?? new SetCatalogMenuBranchesRequestValidator();
        _bulkAvailabilityValidator = bulkAvailabilityValidator ?? new BulkAvailabilityRequestValidator();
        _bulkPriceValidator = bulkPriceValidator ?? new BulkPriceRequestValidator();
        _stageImportRowsValidator = stageImportRowsValidator ?? new StageCatalogImportRowsRequestValidator();
        _reorderMenuValidator = reorderMenuValidator ?? new ReorderCatalogMenuRequestValidator();
        // Optional logger (the Store/Subscription precedent): null in direct test
        // construction, supplied by DI in the host. Logging sits at lifecycle and
        // mutation decision points only and never carries sensitive values.
        _logger = logger;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Largest value the module's numeric(18,2) money columns can hold. Validation must
    /// reject anything above it: PostgreSQL would otherwise raise 22003 at save time and
    /// the caller would see a 500 instead of a validation failure.
    /// </summary>
    internal const decimal MaxMoney = 9_999_999_999_999_999.99m;

    /// <summary>
    /// THE MONEY STANDARD (D-100): a money value is valid iff it lies in
    /// [0, <see cref="MaxMoney"/>] AND carries at most two decimal places.
    /// numeric(18,2) storage enforces the range loudly (22003) but the SCALE
    /// silently — a value like 10.999 would be stored as 11.00 with no error,
    /// so the stored price would differ from the one the merchant entered.
    /// Every money entry point in the module routes through this one
    /// validator; violations are rejected, never rounded or truncated.
    /// Returns the error message, or null when the value is valid (or absent —
    /// absence is the caller's own rule, not the money standard's).
    /// </summary>
    // Internal since FluentValidation Stage 4: the Catalog validators delegate
    // to this lifted helper verbatim (the D-100 money standard can never
    // diverge between the validators and the service's remaining call sites).
    internal static string? ValidateMoney(decimal? value, string fieldLabel)
    {
        if (value is null) return null;
        if (value.Value < 0 || value.Value > MaxMoney)
            return $"The {fieldLabel} must be between zero and the supported maximum.";
        if (decimal.Round(value.Value, 2) != value.Value)
            return $"The {fieldLabel} must have at most two decimal places.";
        return null;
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

    private Guid? CurrentTenantId => _tenant.IsResolved ? _tenant.Id : null;

    private static CatalogResult<T> Fail<T>(string code, string message, int status = 400)
        => CatalogResult<T>.Fail(code, message, status);

    /// <summary>OB-09: validation failure with every field error; the
    /// detail message remains the first error, exactly as before.</summary>
    private static CatalogResult<T> Fail<T>(string code, ValidationFailure failure, int status = 400)
        => CatalogResult<T>.Fail(code, failure.Message, status, failure.FieldErrors);

    private readonly record struct ValidationFailure(
        string Message, IReadOnlyList<CatalogFieldError> FieldErrors);

    /// <summary>
    /// The one service-boundary validation execution point (FluentValidation
    /// Stage 4, plan §C.1): runs the request's validator and returns the FIRST
    /// failure message, or null when the request's shape is valid — preserving
    /// the module's existing single-message failure behaviour (D-059 canonical
    /// envelope). Each operation calls it at exactly the position its former
    /// inline shape checks ran (after the same scope/resolution gates those
    /// checks followed) and maps a non-null message to the module's existing
    /// catalog.validation failure (or the operation's dedicated code where one
    /// exists, e.g. the import envelope's). Business, database and
    /// authorization checks are never in validators and stay in the operations
    /// themselves. Import ROW content is deliberately NOT validated here: it
    /// stays staged per-row by ValidateImportRow, by design.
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
            .Select(e => new CatalogFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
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
            .Select(e => new CatalogFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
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
    // Service-layer authorization (D-030 + B-02 fail-closed hardening). The
    // endpoints already require these exact permissions; the service re-checks
    // them so operations stay safe when reached through any other composition path.
    //  - Explicit CatalogSystemCall.Begin() scope: trusted server composition
    //    (background job, seeder) inside the trust boundary — proceed.
    //  - No authenticated actor outside a system-call scope, or missing
    //    ICatalogPermissionChecker: fail CLOSED.
    //  - Tenant writes use the fresh (cache-bypassing) check; reads the standard one.
    // ---------------------------------------------------------------------------

    private const string ForbiddenCode = "catalog.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this catalog operation.";

    private static bool IsSystemCall => CatalogSystemCall.IsActive;

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<CatalogResult<T>?> GuardTenantAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        if (!allowed && _branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
        {
            var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
            allowed = branches is null || branches.Count > 0;
        }
        return allowed ? null : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>D-153 R-05: tenant-wide catalog surfaces (audit list) stay
    /// tenant-only — a branch catalog.view grant must not unlock them.</summary>
    private async Task<CatalogResult<T>?> GuardTenantOnlyAsync<T>(string permission, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
           || await _branchGuard.HasTenantPermissionAsync(permission, fresh: false, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);

    /// <summary>Any-of variant (B7, staff menu read; the Store D-146A
    /// precedent): allowed when the caller holds ANY of the named
    /// permissions, standard (non-fresh) checks — this guards reads only.</summary>
    private async Task<CatalogResult<T>?> GuardTenantAnyAsync<T>(
        IReadOnlyList<string> permissions, CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        foreach (var permission in permissions)
        {
            if (await _permissions.HasPermissionAsync(permission, ct)) return null;
            if (_branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
            {
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                if (branches is null || branches.Count > 0) return null;
            }
        }
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    // Only a PostgreSQL unique violation (SQLSTATE 23505) proves the caller lost an insert
    // race against one of the module's unique indexes; any other database failure must
    // surface instead of being misreported as a conflict (the D-036 discipline). The whole
    // inner-exception chain is walked because EF Core may wrap the provider exception.
    // Deliberately PostgreSQL-only, mirroring Store: the SQLite test harness never
    // reaches the save-time race handling this guards — sequential duplicates are all
    // rejected by the pre-insert checks inside the operation.
    internal static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: "23505" })
                return true;
        return false;
    }

    // Optimistic-concurrency mapping (the Store precedent): every mutable Catalog row
    // carries a live ConcurrencyStamp token, so a save that loses a race against a
    // concurrent edit throws DbUpdateConcurrencyException. That is a caller conflict,
    // not a server fault — it maps to 409 instead of surfacing as an unhandled 500.
    // The tracker is cleared so the failed unit of work cannot leak stale state into
    // a later operation on this context.
    private const string ConcurrencyConflictCode = "catalog.concurrency_conflict";
    private const string ConcurrencyConflictMessage = "The catalog changed concurrently; reload before saving again.";

    private static CatalogResult<T> ConcurrencyConflict<T>()
        => Fail<T>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);

    /// <summary>The full-replace stamp guard (D-146B): when the caller
    /// supplies the stamp it loaded and the row has moved since, the update
    /// is a 409 — a stale editor must reload, never silently revert the
    /// intervening change. A null stamp is a legacy caller and skips the
    /// check (the EF concurrency token still arbitrates simultaneous
    /// saves); an empty stamp can never match a real row, so it conflicts
    /// rather than passing as "no stamp".</summary>
    private static CatalogResult<T>? CheckStamp<T>(Guid? supplied, Guid current)
        => supplied is { } stamp && stamp != current ? ConcurrencyConflict<T>() : null;

    /// <summary>Saves the pending changes, returning the 409 concurrency failure to
    /// return to the caller, or null when the save succeeded. Callers whose save can
    /// also lose a unique-index race keep their own catch for that case.</summary>
    private async Task<CatalogResult<T>?> TrySaveAsync<T>(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<T>();
        }
    }

    // ---------------------------------------------------------------------------
    // Suspended-tenant fail-closed (T-3, STR-SEC-009, applied to Catalog exactly as
    // to Store): a non-Active tenant's catalog operations fail with
    // catalog.tenant_suspended at THIS layer, with the tenant's status read through
    // the ICatalogTenantStatusChecker port (Tenant is the authority; Catalog never
    // touches Tenant's implementation). The failure posture mirrors the permission
    // guard exactly: system composition without an authenticated actor proceeds; an
    // authenticated actor with no checker wired, an unknown tenant, or a checker
    // that throws all fail CLOSED.
    // ---------------------------------------------------------------------------

    private const string TenantSuspendedCode = "catalog.tenant_suspended";
    private const string TenantSuspendedMessage = "The tenant is not active; catalog operations are unavailable.";

    private async Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct)
    {
        if (_tenantStatus is null) return IsSystemCall;
        try
        {
            return await _tenantStatus.IsActiveAsync(tenantId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Returns the failure to return to the caller when the tenant is not
    /// Active, or null when the operation may proceed.</summary>
    private async Task<CatalogResult<T>?> GuardTenantActiveAsync<T>(Guid tenantId, CancellationToken ct)
        => await IsTenantActiveAsync(tenantId, ct)
            ? null
            : Fail<T>(TenantSuspendedCode, TenantSuspendedMessage, 403);

    /// <summary>Returns the failure to return to the caller when the tenant lacks the
    /// requested Subscription entitlement, or null when the operation may proceed.
    /// System calls bypass this check (trusted composition only). Enforcement keys
    /// are defined by the Project Owner via StoreFeatureKeys; this helper is the
    /// single point through which Catalog write operations validate Subscription
    /// entitlements before mutating data (D-146F: no plan, no menu operations).
    /// Fail closed on every non-granting shape — reader absent, key unconfigured,
    /// Boolean false, numeric zero — exactly like StoreEntitlementGate.HasFeatureAsync.
    /// Before D-146F this helper had no call sites and checked Configured only, so
    /// a tenant with no subscription at all could build and publish a menu.</summary>
    private async Task<bool> HasEntitlementAsync(string featureKey, CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (_entitlements is null) return false;
        try
        {
            var entitlement = await _entitlements.GetEntitlementAsync(CurrentTenantId ?? Guid.Empty, featureKey, ct);
            return entitlement.Configured && entitlement.Type == EntitlementType.Boolean
                && entitlement.BooleanValue == true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<CatalogResult<T>?> EnsureEntitlementAsync<T>(string featureKey, CancellationToken ct)
        => await HasEntitlementAsync(featureKey, ct)
            ? null
            : Fail<T>("catalog.entitlement_not_configured",
                "Your plan does not include the online menu. Choose a plan under Plan & bills to build and publish your menu.", 403);

    /// <summary>catalog.deals gate (owner 2026-12-20): creating a NEW
    /// deal — create, convert a food into a deal, copy a deal, or
    /// publish a deal that is not already live — requires the plan's
    /// deals entitlement, fail closed like every key. Existing deals
    /// are grandfathered: view, edit, deactivate, delete and
    /// republishing an already-live deal never pass through here, so
    /// a downgrade never strands or deletes a merchant's deals.</summary>
    private async Task<CatalogResult<T>?> EnsureDealsEntitlementAsync<T>(CancellationToken ct)
        => await HasEntitlementAsync(StoreFeatureKeys.CatalogDeals, ct)
            ? null
            : Fail<T>("catalog.deals_not_entitled",
                "Your plan does not include deals. Your existing deals keep working; choose a plan under Plan & bills to add new deals.", 403);

    // ---------------------------------------------------------------------------
    // Scope resolution: every tenant-plane operation runs the same preamble —
    // permission guard, tenant resolved, tenant Active (T-3), and the caller's own
    // store resolved through Store's resolver contract (Catalog never reads Store's
    // tables). A tenant with no store has no catalog: catalog.store_not_found.
    // ---------------------------------------------------------------------------

    /// <summary>Resolved operation scope. <see cref="BranchPublishBranchIds"/>
    /// is non-null ONLY for a branch-scoped catalog.manage caller admitted
    /// through the branchPublish leg below (PublishMenuAsync): it carries the
    /// branches that caller manages, and PublishMenuAsync must still prove
    /// the republish changes nothing but those branches' exception legs
    /// before it may proceed. Null is the ordinary tenant/system path.</summary>
    private sealed record Scope(Guid TenantId, StoreSummary Store,
        IReadOnlyList<Guid>? BranchPublishBranchIds = null);

    private async Task<(CatalogResult<T>? Failure, Scope? Scope)> ResolveScopeAsync<T>(
        string permission, bool fresh, CancellationToken ct, bool requireMenuEntitlement = true,
        IReadOnlyCollection<Guid>? branchIds = null, bool branchPublish = false)
    {
        if (await GuardTenantAsync<T>(permission, fresh, ct) is { } denied) return (denied, null);
        // D-153: catalog.manage is branch-allowable for branch availability /
        // overrides only. Global menu writes (branchIds null) stay tenant-only;
        // branch-targeted writes need manage on every named branch.
        // branchPublish (owner 2027-01-01, branch-manager auto-live) is the ONE
        // exception, for PublishMenuAsync only: a caller without tenant
        // catalog.manage but with it on at least one branch is admitted to
        // the publish operation carrying those branches in the scope, and
        // the operation itself refuses (403) unless the menu is already
        // live, serves a managed branch, and the composed draft differs
        // from the live snapshot only in managed branches' exception legs.
        // No other Manage surface passes this flag, so nothing else widens.
        IReadOnlyList<Guid>? branchPublishBranchIds = null;
        if (permission == CatalogPermissionNames.Manage && _branchGuard is not null && !IsSystemCall)
        {
            if (branchPublish)
            {
                if (!await _branchGuard.HasTenantPermissionAsync(permission, fresh, ct))
                {
                    var authorized = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                    // Null here means the guard's non-fresh tenant read still
                    // sees a tenant grant the fresh check just denied (a
                    // just-revoked grant in cache): the managed-branch set
                    // cannot be enumerated, so fail closed rather than
                    // treating the caller as tenant-wide.
                    if (authorized is null || authorized.Count == 0)
                        return (Fail<T>(ForbiddenCode, ForbiddenMessage, 403), null);
                    branchPublishBranchIds = authorized.Distinct().ToArray();
                }
            }
            else if (branchIds is null)
            {
                if (!await _branchGuard.HasTenantPermissionAsync(permission, fresh, ct))
                    return (Fail<T>(ForbiddenCode, ForbiddenMessage, 403), null);
            }
            else
            {
                foreach (var branchId in branchIds.Distinct())
                {
                    if (!await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct))
                        return (Fail<T>(ForbiddenCode, ForbiddenMessage, 403), null);
                }
                if (branchIds.Count == 0
                    && !await _branchGuard.HasTenantPermissionAsync(permission, fresh, ct))
                    return (Fail<T>(ForbiddenCode, ForbiddenMessage, 403), null);
            }
        }
        if (CurrentTenantId is not { } tenantId)
            return (Fail<T>("tenant.required", "A resolved tenant is required.", 400), null);
        if (await GuardTenantActiveAsync<T>(tenantId, ct) is { } suspended) return (suspended, null);
        var store = _stores is null ? null : await _stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null)
            return (Fail<T>("catalog.store_not_found", "This tenant has no store; a catalog belongs to a store.", 404), null);
        // D-146F (owner directive 2026-12-10): menu WRITE operations (every
        // catalog.manage surface — products, menus, items, variants, publish,
        // import, branch overrides) require the plan's digital-menu
        // entitlement, fail closed. A tenant with no plan, an unpaid Pending
        // plan, or an expired/cancelled/suspended one gets no entitlement
        // from the reader, so building or publishing a menu is refused
        // server-side. Reads (catalog.view) stay open: looking at an existing
        // menu is not a subscription operation.
        // requireMenuEntitlement:false is reserved for the two Manage-permission
        // surfaces that are not menu building: menu CSV export (the owner's own
        // data stays portable without a plan) and discarding a staged import
        // (cleanup). Everything else that mutates the menu is gated.
        if (requireMenuEntitlement && permission == CatalogPermissionNames.Manage
            && await EnsureEntitlementAsync<T>(StoreFeatureKeys.DigitalMenu, ct) is { } notEntitled)
            return (notEntitled, null);
        return (null, new Scope(tenantId, store, branchPublishBranchIds));
    }

    /// <summary>Any-of scope preamble (B7): ResolveScopeAsync's discipline
    /// for a read authorized by any one of several permissions. No
    /// entitlement leg — this preamble serves reads, and reads stay open
    /// without a plan (the D-146F rule).</summary>
    private async Task<(CatalogResult<T>? Failure, Scope? Scope)> ResolveScopeAnyAsync<T>(
        IReadOnlyList<string> permissions, CancellationToken ct)
    {
        if (await GuardTenantAnyAsync<T>(permissions, ct) is { } denied) return (denied, null);
        if (CurrentTenantId is not { } tenantId)
            return (Fail<T>("tenant.required", "A resolved tenant is required.", 400), null);
        if (await GuardTenantActiveAsync<T>(tenantId, ct) is { } suspended) return (suspended, null);
        var store = _stores is null ? null : await _stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null)
            return (Fail<T>("catalog.store_not_found", "This tenant has no store; a catalog belongs to a store.", 404), null);
        return (null, new Scope(tenantId, store));
    }

    // ---------------------------------------------------------------------------
    // Lazy default-menu initialization (D-076 decision 6): the first Catalog call
    // for a store ensures exactly one default draft menu exists. DELIBERATE
    // EXCEPTION to the fresh-check-on-writes discipline (recorded in D-076's
    // Phase 2 addendum): initialization is infrastructure, not a user write —
    // it runs on whichever menu surface call comes first (reads included, under
    // their standard checks), because the merchant's first screen IS a read and
    // the default menu must exist by the time it answers. The permission and
    // tenant-active guards still run first; only the freshness rule is relaxed,
    // and only for this one-time creation. Race-safe the
    // Store way: a tenant-scoped PostgreSQL advisory transaction lock serializes
    // concurrent first calls, the existence check and the insert are atomic, and
    // the partial unique index (StoreId) WHERE IsDefault is the backstop whose
    // violation resolves to the now-existing default. On non-PostgreSQL providers
    // (the SQLite test harness) the lock call is skipped and the unique index
    // alone arbitrates.
    // ---------------------------------------------------------------------------

    private async Task<CatalogMenu> EnsureDefaultMenuAsync(Scope scope, CancellationToken ct)
    {
        var existing = await _db.Menus.FirstOrDefaultAsync(
            x => x.StoreId == scope.Store.StoreId && x.IsDefault, ct);
        if (existing is not null) return existing;

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                if (_db.Database.ProviderName == NpgsqlProviderName)
                {
                    var lockKey = $"catalog:default-menu:{scope.TenantId:N}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }

                var row = await _db.Menus.FirstOrDefaultAsync(
                    x => x.StoreId == scope.Store.StoreId && x.IsDefault, ct);
                if (row is null)
                {
                    row = new CatalogMenu
                    {
                        Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
                        Name = "Menu", IsDefault = true, Status = CatalogMenuStatus.Draft,
                        CreatedAtUtc = UtcNow, CreatedBy = ActorId
                    };
                    _db.Menus.Add(row);
                    StageAudit(scope.Store.StoreId, "catalog.default_menu_created", "menu", row.Id, null);
                    await _db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
                return row;
            });
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A first call that raced past the lock lost to the partial unique
            // index; the winner's default menu is the answer (D-036 discipline).
            _db.ChangeTracker.Clear();
            return await _db.Menus.FirstAsync(
                x => x.StoreId == scope.Store.StoreId && x.IsDefault, ct);
        }
    }

    // ---------------------------------------------------------------------------
    // Products
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogProductDto>> CreateProductAsync(CreateCatalogProductRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await CreateProductCoreAsync(scope!, request, ct);
    }

    private async Task<CatalogResult<CatalogProductDto>> CreateProductCoreAsync(
        Scope scope, CreateCatalogProductRequest request, CancellationToken ct)
    {
        if (request is null) return Fail<CatalogProductDto>("catalog.validation", "Product details are required.");
        await using var mediaLock = await AcquireMediaLockAsync(request.ImageUrl, scope.TenantId, ct);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateProduct call ran: CreateCatalogProductRequestValidator
        // delegates to that same lifted helper, so checks and messages are unchanged.
        if (await FirstValidationErrorAsync(_createProductValidator, request, ct) is { } error)
            return Fail<CatalogProductDto>("catalog.validation", error);
        if (!IsAcceptableImageUrl(request.ImageUrl, scope.TenantId))
            return Fail<CatalogProductDto>("catalog.validation", "The product image must be this tenant's uploaded media URL or an absolute https URL.");
        if (!await IsStoredPublicPictureAsync(request.ImageUrl, scope.TenantId, ct))
            return Fail<CatalogProductDto>("catalog.validation", "That picture is not in your saved photos. Please upload it or choose it from your saved photos.");
        // catalog.deals: a NEW deal needs the plan's deals entitlement.
        if (request.IsDeal
            && await EnsureDealsEntitlementAsync<CatalogProductDto>(ct) is { } dealsDenied)
            return dealsDenied;
        // Owner rule 2026-12-16 (F-01): without a category/group, a food
        // is not created. The group is a menu section; the product and
        // its placement in that section land in ONE save below, so an
        // uncategorised product can never persist — the same message the
        // add-to-menu path already answers. Existing unsectioned foods
        // are untouched: editing them never passes through here.
        if (request.SectionId is null || request.SectionId == Guid.Empty)
            return Fail<CatalogProductDto>("catalog.validation",
                "Pick a group for this food, or make a new group.");
        // The section must belong to a menu of the caller's own store; a
        // foreign section answers exactly like a missing one
        // (catalog.not_found), and an archived menu accepts no placement.
        var sectionMenuId = await _db.MenuSections.AsNoTracking()
            .Where(x => x.Id == request.SectionId.Value)
            .Join(_db.Menus.AsNoTracking().Where(m => m.StoreId == scope.Store.StoreId),
                x => x.MenuId, m => m.Id, (x, m) => m.Id)
            .FirstOrDefaultAsync(ct);
        if (sectionMenuId == Guid.Empty)
            return Fail<CatalogProductDto>("catalog.not_found", "Section was not found.", 404);
        var (menuFailure, menu) = await LoadEditableMenuAsync<CatalogProductDto>(
            scope, sectionMenuId, ct);
        if (menuFailure is not null) return menuFailure;
        // Deal (2026-12-15): components resolve against this store before
        // anything is written — same-store standard products only.
        var (dealFailure, dealComponents) = await ResolveDealComponentsAsync<CatalogProductDto>(
            scope, dealProductId: null, request.IsDeal ? request.DealComponents : null, ct);
        if (dealFailure is not null) return dealFailure;

        var row = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = scope.TenantId, StoreId = scope.Store.StoreId,
            Name = CleanText(request.Name)!, Description = CleanText(request.Description), ImageUrl = CleanText(request.ImageUrl), PrepNotes = CleanText(request.PrepNotes),
            BasePrice = request.BasePrice,
            DiscountEnabled = request.DiscountEnabled, DiscountType = request.DiscountType,
            DiscountValue = request.DiscountValue,
            IsDeal = request.IsDeal,
            Currency = NormalizeCurrency(request.Currency), IsActive = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.Products.Add(row);
        StageDealComponents(row.Id, dealComponents);
        // The categorising placement, appended after the section's
        // current items (the AddMenuItemCoreAsync QA-02 append order),
        // with default availability/channels and no placement price —
        // the product base price is the price leg, as on the former
        // create-then-add flow's default placement.
        var groupOrders = await _db.MenuItems.AsNoTracking()
            .Where(x => x.MenuId == menu!.Id && x.SectionId == request.SectionId)
            .Select(x => x.DisplayOrder).ToListAsync(ct);
        var placement = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menu!.Id, SectionId = request.SectionId,
            ProductId = row.Id,
            DisplayOrder = groupOrders.Count == 0 ? 0 : groupOrders.Max() + 1,
            Price = null, Description = null, IsAvailable = true,
            DineIn = true, Takeaway = true, WhatsAppOrdering = true, Delivery = true,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.MenuItems.Add(placement);
        TouchMenu(menu!);
        StageAudit(scope.Store.StoreId, "catalog.product_created", "product", row.Id,
            row.IsDeal ? $"deal with {dealComponents.Sum(c => c.Quantity)} items" : null);
        StageAudit(scope.Store.StoreId, "catalog.menu_item_added", "menu_item", placement.Id, null);
        if (await TrySaveAsync<CatalogProductDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog product {ProductId} created in store {StoreId}.", row.Id, scope.Store.StoreId);
        return CatalogResult<CatalogProductDto>.Success(ToDto(row) with
        {
            DealComponents = dealComponents
                .Select(c => new CatalogDealComponentDto(c.Product.Id, c.Product.Name, c.Quantity))
                .ToArray()
        });
    }

    // Audit C-A04: paged lists carry a failure channel — denied/suspended/
    // no-store answers the same honest 403/404 as single reads, never an
    // empty 200 indistinguishable from "no data".
    public async Task<CatalogResult<CatalogPage<CatalogProductDto>>> ListProductsAsync(int page, int pageSize, string? search, bool? isActive = null, string? sort = null, bool? isDeal = null, CancellationToken ct = default)
    {
        var (normalizedPage, normalizedSize) = NormalizePage(page, pageSize);
        var (failure, scope) = await ResolveScopeAsync<CatalogPage<CatalogProductDto>>(CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var query = _db.Products.AsNoTracking().Where(x => x.StoreId == scope!.Store.StoreId);
        var term = CleanText(search);
        if (term is not null)
        {
            // BE-13: case-insensitive on every provider — PostgreSQL Contains
            // is case-sensitive (unlike the contract's claim); lower() both
            // sides translates on PostgreSQL and SQLite alike.
            var lowered = term.ToLowerInvariant();
            query = query.Where(x => x.Name.ToLower().Contains(lowered));
        }
        if (isActive is { } active) query = query.Where(x => x.IsActive == active);
        if (isDeal is { } deal) query = query.Where(x => x.IsDeal == deal);
        var total = await query.CountAsync(ct);
        var ordered = sort switch
        {
            "priceAsc" => query.OrderBy(x => x.BasePrice == null).ThenBy(x => x.BasePrice).ThenBy(x => x.Name),
            "priceDesc" => query.OrderBy(x => x.BasePrice == null).ThenByDescending(x => x.BasePrice).ThenBy(x => x.Name),
            _ => query.OrderBy(x => x.Name),
        };
        var rows = await ordered.ThenBy(x => x.Id)
            .Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        // Owner list summary: active size/add-on counts + cheapest size,
        // two grouped queries for the page (never a fetch per food).
        var pageIds = rows.Select(x => x.Id).ToArray();
        var variantSummary = await _db.ProductVariants.AsNoTracking()
            .Where(x => pageIds.Contains(x.ProductId) && x.IsActive)
            .GroupBy(x => x.ProductId)
            .Select(g => new { ProductId = g.Key, Count = g.Count(), From = g.Min(x => x.Price) })
            .ToListAsync(ct);
        // Active add-on groups per food, through assignments (+ legacy
        // origin fallback) — a shared group counts on every assigned food.
        var activeGroups = await GroupsByProductAsync(pageIds, activeOnly: true, ct);
        var variantByProduct = variantSummary.ToDictionary(x => x.ProductId);
        var groupsByProduct = activeGroups.ToDictionary(x => x.Key, x => x.Value.Count);
        // Deal compositions for the page's deals, one batched query.
        var dealComponentsByProduct = await DealComponentDtosAsync(
            rows.Where(x => x.IsDeal).Select(x => x.Id).ToArray(), ct);
        var dtos = rows.Select(row => ToDto(row) with
        {
            VariantCount = variantByProduct.TryGetValue(row.Id, out var v) ? v.Count : 0,
            VariantFromPrice = variantByProduct.TryGetValue(row.Id, out var v2) ? v2.From : null,
            ModifierGroupCount = groupsByProduct.GetValueOrDefault(row.Id),
            DealComponents = dealComponentsByProduct.GetValueOrDefault(row.Id)
                ?? Array.Empty<CatalogDealComponentDto>(),
        }).ToArray();
        return CatalogResult<CatalogPage<CatalogProductDto>>.Success(
            new CatalogPage<CatalogProductDto>(dtos, normalizedPage, normalizedSize, total));
    }

    public async Task<CatalogResult<CatalogProductDto>> GetProductAsync(Guid productId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDto>(CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var row = await ProductRowAsync(scope!, productId, ct);
        return row is null
            ? Fail<CatalogProductDto>("catalog.not_found", "Product was not found.", 404)
            : CatalogResult<CatalogProductDto>.Success(await ToDtoWithDealAsync(row, ct));
    }

    public async Task<CatalogResult<CatalogProductDto>> UpdateProductAsync(Guid productId, UpdateCatalogProductRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        return await UpdateProductCoreAsync(scope!, productId, request, ct);
    }

    private async Task<CatalogResult<CatalogProductDto>> UpdateProductCoreAsync(
        Scope scope, Guid productId, UpdateCatalogProductRequest request, CancellationToken ct)
    {
        if (request is null) return Fail<CatalogProductDto>("catalog.validation", "Product details are required.");
        await using var mediaLock = await AcquireMediaLockAsync(request.ImageUrl, scope.TenantId, ct);
        var row = await ProductRowAsync(scope, productId, ct);
        if (row is null) return Fail<CatalogProductDto>("catalog.not_found", "Product was not found.", 404);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateProduct call ran: UpdateCatalogProductRequestValidator
        // delegates to that same lifted helper.
        if (await FirstValidationErrorAsync(_updateProductValidator, request, ct) is { } error)
            return Fail<CatalogProductDto>("catalog.validation", error);
        if (!IsAcceptableImageUrl(request.ImageUrl, scope.TenantId))
            return Fail<CatalogProductDto>("catalog.validation", "The product image must be this tenant's uploaded media URL or an absolute https URL.");
        // Unchanged picture is grandfathered (legacy file whose sidecar
        // predates purposes); a NEW own-media picture must exist as a
        // stored public picture.
        if (CleanText(request.ImageUrl) != row.ImageUrl
            && !await IsStoredPublicPictureAsync(request.ImageUrl, scope.TenantId, ct))
            return Fail<CatalogProductDto>("catalog.validation", "That picture is not in your saved photos. Please upload it or choose it from your saved photos.");
        if (CheckStamp<CatalogProductDto>(request.ConcurrencyStamp, row.ConcurrencyStamp) is { } stale)
            return stale;
        // Deal (2026-12-15): resolve the requested composition and the
        // conversion guards BEFORE the identical-replace check, so a
        // refused conversion never reads as a no-op success. Converting a
        // sized/grouped product into a deal is refused (nothing silently
        // destroyed); deal -> standard clears the composition below.
        // catalog.deals: turning a regular food INTO a deal creates a
        // new deal and needs the entitlement; editing an existing
        // deal (row.IsDeal) is grandfathered and never gated here.
        if (request.IsDeal && !row.IsDeal
            && await EnsureDealsEntitlementAsync<CatalogProductDto>(ct) is { } dealsDenied)
            return dealsDenied;
        var (dealFailure, dealComponents) = await ResolveDealComponentsAsync<CatalogProductDto>(
            scope, row.Id, request.IsDeal ? request.DealComponents : null, ct);
        if (dealFailure is not null) return dealFailure;
        if (request.IsDeal && !row.IsDeal && await HasVariantsOrGroupsAsync(row.Id, ct))
            return DealHasSizesOrExtras<CatalogProductDto>();
        var existingComponents = row.IsDeal
            ? await _db.DealComponents.Where(x => x.DealProductId == row.Id)
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct)
            : new List<CatalogDealComponent>();
        var dealUnchanged = row.IsDeal == request.IsDeal
            && existingComponents.Select(c => (c.ComponentProductId, c.Quantity))
                .SequenceEqual(dealComponents.Select(c => (c.Product.Id, c.Quantity)));

        // BE-15: an identical full replace is a no-op — no touch, no menu
        // revision bump, no audit row (a false HasUnpublishedChanges is a lie
        // the merchant then chases). Compared in cleaned/normalized shape.
        if (row.Name == CleanText(request.Name)
            && row.Description == CleanText(request.Description)
            && row.ImageUrl == CleanText(request.ImageUrl)
            && row.PrepNotes == CleanText(request.PrepNotes)
            && row.BasePrice == request.BasePrice
            && row.Currency == NormalizeCurrency(request.Currency)
            && row.DiscountEnabled == request.DiscountEnabled
            && row.DiscountType == request.DiscountType
            && row.DiscountValue == request.DiscountValue
            && dealUnchanged)
            return CatalogResult<CatalogProductDto>.Success(await ToDtoWithDealAsync(row, ct));

        // A price-bearing change is audited distinctly (spec §16): the audit trail
        // must show WHEN a product's base price moved, not merely that it was edited.
        // A discount change is price-bearing for the same reason.
        var discountChanged = row.DiscountEnabled != request.DiscountEnabled
            || row.DiscountType != request.DiscountType
            || row.DiscountValue != request.DiscountValue;
        var priceChanged = row.BasePrice != request.BasePrice || row.Currency != NormalizeCurrency(request.Currency)
            || discountChanged;
        var oldBasePrice = row.BasePrice;
        var oldDiscount = FormatDiscount(row.DiscountEnabled, row.DiscountType, row.DiscountValue);
        row.Name = CleanText(request.Name)!;
        row.Description = CleanText(request.Description);
        row.ImageUrl = CleanText(request.ImageUrl);
        row.PrepNotes = CleanText(request.PrepNotes);
        row.BasePrice = request.BasePrice;
        row.Currency = NormalizeCurrency(request.Currency);
        row.DiscountEnabled = request.DiscountEnabled;
        row.DiscountType = request.DiscountType;
        row.DiscountValue = request.DiscountValue;
        // Deal full replace: composition rows are replaced whole (removed
        // when the product stops being a deal).
        var dealChanged = !dealUnchanged;
        row.IsDeal = request.IsDeal;
        if (dealChanged)
        {
            _db.DealComponents.RemoveRange(existingComponents);
            StageDealComponents(row.Id, dealComponents);
        }
        Touch(row);
        await BumpMenusContainingProductAsync(row.Id, ct);
        StageAudit(scope.Store.StoreId, priceChanged ? "catalog.product_price_changed" : "catalog.product_updated",
            "product", row.Id,
            priceChanged
                ? $"base price {FormatNullableMoney(oldBasePrice)} -> {FormatNullableMoney(request.BasePrice)}"
                    + (discountChanged
                        ? $"; discount {oldDiscount} -> {FormatDiscount(request.DiscountEnabled, request.DiscountType, request.DiscountValue)}"
                        : string.Empty)
                : dealChanged
                    ? request.IsDeal
                        ? $"deal with {dealComponents.Sum(c => c.Quantity)} items"
                        : "deal removed; now a regular food"
                    : null);
        if (await TrySaveAsync<CatalogProductDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogProductDto>.Success(ToDto(row) with
        {
            DealComponents = dealComponents
                .Select(c => new CatalogDealComponentDto(c.Product.Id, c.Product.Name, c.Quantity))
                .ToArray()
        });
    }

    public Task<CatalogResult<CatalogProductDto>> DeactivateProductAsync(Guid productId, CancellationToken ct = default)
        => SetProductActiveAsync(productId, active: false, "catalog.product_deactivated", ct);

    public Task<CatalogResult<CatalogProductDto>> ActivateProductAsync(Guid productId, CancellationToken ct = default)
        => SetProductActiveAsync(productId, active: true, "catalog.product_activated", ct);

    private async Task<CatalogResult<CatalogProductDto>> SetProductActiveAsync(
        Guid productId, bool active, string operation, CancellationToken ct)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogProductDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var row = await ProductRowAsync(scope!, productId, ct);
        if (row is null) return Fail<CatalogProductDto>("catalog.not_found", "Product was not found.", 404);
        // The active flag is idempotent (a boolean, not a lifecycle): setting the
        // state the product already holds is a no-op success, not a conflict.
        if (row.IsActive == active)
            return CatalogResult<CatalogProductDto>.Success(await ToDtoWithDealAsync(row, ct));
        row.IsActive = active;
        Touch(row);
        await BumpMenusContainingProductAsync(row.Id, ct);
        StageAudit(scope!.Store.StoreId, operation, "product", row.Id, null);
        if (await TrySaveAsync<CatalogProductDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogProductDto>.Success(await ToDtoWithDealAsync(row, ct));
    }

    // ---------------------------------------------------------------------------
    // Menus
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogMenuDto>> GetDefaultMenuAsync(CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var menu = await EnsureDefaultMenuAsync(scope!, ct);
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
    }

    public async Task<CatalogResult<CatalogPage<CatalogMenuDto>>> ListMenusAsync(int page, int pageSize, string? search = null, CancellationToken ct = default)
    {
        var (normalizedPage, normalizedSize) = NormalizePage(page, pageSize);
        var (failure, scope) = await ResolveScopeAsync<CatalogPage<CatalogMenuDto>>(CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        // Listing menus is a first-call surface: the default draft menu exists by
        // the time the list answers (D-076 decision 6).
        await EnsureDefaultMenuAsync(scope!, ct);
        var query = _db.Menus.AsNoTracking().Where(x => x.StoreId == scope!.Store.StoreId);
        // B-25(b): the search leg, the products-list pattern verbatim — a
        // contains over the name.
        var term = CleanText(search);
        if (term is not null)
        {
            var lowered = term.ToLowerInvariant();
            query = query.Where(x => x.Name.ToLower().Contains(lowered));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.IsDefault).ThenBy(x => x.DisplayOrder)
            .ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        // The page's snapshot source versions load in ONE batched query
        // (design §8's batched-loads promise, D-078/F-5): projecting each row
        // through the single-menu path instead would issue one snapshot query
        // per published menu on the page — an N+1 on the admin list.
        var sourceVersions = await PublishedSourceVersionsAsync(
            rows.Where(x => x.PublishedSnapshotId is not null)
                .Select(x => x.PublishedSnapshotId!.Value), ct);
        // M-4: serving honesty on the list read too, not only on publish —
        // one batched candidate/snapshot/branch load for the whole page,
        // attached only to menus that actually read as published.
        var servingWarnings = rows.Any(x => x.PublishedSnapshotId is not null
                && x.Status == CatalogMenuStatus.Draft)
            ? await ServingWarningsAsync(scope!, ct)
            : EmptyServingWarnings;
        var result = rows.Select(row =>
        {
            var dto = ToDto(row, sourceVersions);
            return dto.IsPublished && row.Status == CatalogMenuStatus.Draft
                && servingWarnings.TryGetValue(row.Id, out var warning)
                ? dto with { ServingWarning = warning }
                : dto;
        }).ToArray();
        return CatalogResult<CatalogPage<CatalogMenuDto>>.Success(
            new CatalogPage<CatalogMenuDto>(result, normalizedPage, normalizedSize, total));
    }

    public async Task<CatalogResult<CatalogMenuDto>> CreateMenuAsync(CreateCatalogMenuRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null) return Fail<CatalogMenuDto>("catalog.validation", "Menu details are required.");
        // Shape validation (FluentValidation Stage 4): CreateCatalogMenuRequestValidator
        // delegates to the lifted ValidateMenu helper.
        if (await FirstValidationErrorAsync(_createMenuValidator, request, ct) is { } error)
            return Fail<CatalogMenuDto>("catalog.validation", error);
        await EnsureDefaultMenuAsync(scope!, ct);

        var row = new CatalogMenu
        {
            Id = Guid.NewGuid(), TenantId = scope!.TenantId, StoreId = scope.Store.StoreId,
            Name = CleanText(request.Name)!, Description = CleanText(request.Description), DisplayOrder = request.DisplayOrder,
            IsDefault = false, Status = CatalogMenuStatus.Draft,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        _db.Menus.Add(row);
        StageAudit(scope.Store.StoreId, "catalog.menu_created", "menu", row.Id, null);
        if (await TrySaveAsync<CatalogMenuDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(row, ct));
    }

    public async Task<CatalogResult<CatalogMenuDetailDto>> GetMenuAsync(Guid menuId, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDetailDto>(CatalogPermissionNames.View, fresh: false, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null) return Fail<CatalogMenuDetailDto>("catalog.not_found", "Menu was not found.", 404);
        return CatalogResult<CatalogMenuDetailDto>.Success(await BuildDetailAsync(menu, ct, scope));
    }

    public async Task<CatalogResult<CatalogMenuDto>> UpdateMenuAsync(Guid menuId, UpdateCatalogMenuRequest request, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null) return Fail<CatalogMenuDto>("catalog.validation", "Menu details are required.");
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null) return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogMenuDto>("catalog.menu_archived", "An archived menu cannot be edited.", 409);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateMenu call ran (after the archived freeze, as before):
        // UpdateCatalogMenuRequestValidator delegates to that same lifted helper.
        if (await FirstValidationErrorAsync(_updateMenuValidator, request, ct) is { } error)
            return Fail<CatalogMenuDto>("catalog.validation", error);
        if (CheckStamp<CatalogMenuDto>(request.ConcurrencyStamp, menu.ConcurrencyStamp) is { } stale)
            return stale;
        // BE-15: identical replace — no revision bump, no audit.
        if (menu.Name == CleanText(request.Name)
            && menu.Description == CleanText(request.Description)
            && menu.DisplayOrder == request.DisplayOrder)
            return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));

        menu.Name = CleanText(request.Name)!;
        menu.Description = CleanText(request.Description);
        menu.DisplayOrder = request.DisplayOrder;
        // Renaming/reordering an EMPTY never-published menu starts
        // no draft age: nothing is waiting to go live yet, so the
        // stamp would invent a waiting draft. The revision still
        // bumps; the first real content stamps truly. An existing
        // stamp (content came and went) is preserved, never cleared.
        var emptyUnpublished = menu.PublishedSnapshotId is null
            && !await _db.MenuItems.AnyAsync(x => x.MenuId == menu.Id, ct);
        TouchMenu(menu, stampDraft: !emptyUnpublished);
        StageAudit(scope!.Store.StoreId, "catalog.menu_updated", "menu", menu.Id, null);
        if (await TrySaveAsync<CatalogMenuDto>(ct) is { } conflict) return conflict;
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
    }

    public async Task<CatalogResult<CatalogMenuDto>> ArchiveMenuAsync(Guid menuId, Guid? concurrencyStamp = null, CancellationToken ct = default)
    {
        var (failure, scope) = await ResolveScopeAsync<CatalogMenuDto>(CatalogPermissionNames.Manage, fresh: true, ct);
        if (failure is not null) return failure;
        var menu = await MenuRowAsync(scope!, menuId, ct);
        if (menu is null) return Fail<CatalogMenuDto>("catalog.not_found", "Menu was not found.", 404);
        if (CheckStamp<CatalogMenuDto>(concurrencyStamp, menu.ConcurrencyStamp) is { } stale)
            return stale;
        if (menu.Status == CatalogMenuStatus.Archived)
            return Fail<CatalogMenuDto>("catalog.invalid_transition", "The menu is already archived.", 409);
        // The default menu is never archivable (D-076 decision 6): lazy init
        // guarantees exactly one default DRAFT menu per store, and an archived
        // default would deadlock the catalog — lazy init counts it as existing
        // (it is the default), while every content operation refuses an archived
        // menu. There is deliberately no unarchive operation to escape through.
        if (menu.IsDefault)
            return Fail<CatalogMenuDto>("catalog.invalid_transition",
                "The default menu cannot be archived; it is the store's always-available working menu.", 409);
        menu.Status = CatalogMenuStatus.Archived;
        TouchMenu(menu);
        StageAudit(scope!.Store.StoreId, "catalog.menu_archived", "menu", menu.Id, null);
        if (await TrySaveAsync<CatalogMenuDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Catalog menu {MenuId} archived in store {StoreId}.", menu.Id, scope!.Store.StoreId);
        return CatalogResult<CatalogMenuDto>.Success(await ToDtoAsync(menu, ct));
    }

    // ---------------------------------------------------------------------------
    // Audit
    // ---------------------------------------------------------------------------

    public async Task<CatalogResult<CatalogPage<CatalogAuditDto>>> ListAuditAsync(int page, int pageSize, CancellationToken ct = default)
    {
        var (normalizedPage, normalizedSize) = NormalizePage(page, pageSize);
        if (await GuardTenantAsync<CatalogPage<CatalogAuditDto>>(CatalogPermissionNames.View, fresh: false, ct) is { } denied)
            return denied;
        if (await GuardTenantOnlyAsync<CatalogPage<CatalogAuditDto>>(CatalogPermissionNames.View, ct) is { } tenantOnly)
            return tenantOnly;
        if (CurrentTenantId is not { } tenantId)
            return Fail<CatalogPage<CatalogAuditDto>>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<CatalogPage<CatalogAuditDto>>(tenantId, ct) is { } suspended)
            return suspended;
        var query = _db.AuditLogs.AsNoTracking().OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id);
        var total = await query.CountAsync(ct);
        var rows = await query.Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        return CatalogResult<CatalogPage<CatalogAuditDto>>.Success(new CatalogPage<CatalogAuditDto>(
            rows.Select(x => new CatalogAuditDto(x.Id, x.TenantId, x.Operation, x.EntityType, x.EntityId, x.ActorId, x.Reason, x.OccurredAtUtc)).ToArray(),
            normalizedPage, normalizedSize, total));
    }

    // ---------------------------------------------------------------------------
    // Row resolution — every read is scoped to the caller's own store on top of the
    // tenant query filter: a product or menu of another store of the same tenant
    // (impossible today — one store per tenant — but the predicate is the rule) or
    // of another tenant is indistinguishable from a missing one (catalog.not_found).
    // ---------------------------------------------------------------------------

    private Task<CatalogProduct?> ProductRowAsync(Scope scope, Guid productId, CancellationToken ct)
        => _db.Products.FirstOrDefaultAsync(x => x.Id == productId && x.StoreId == scope.Store.StoreId, ct);

    private Task<CatalogMenu?> MenuRowAsync(Scope scope, Guid menuId, CancellationToken ct)
        => _db.Menus.FirstOrDefaultAsync(x => x.Id == menuId && x.StoreId == scope.Store.StoreId, ct);

    /// <summary>Loads a menu inside the caller's scope or returns the failure to
    /// return to the caller — the shared gate for every menu-content operation,
    /// including the archived freeze (an archived menu accepts no edits).</summary>
    private async Task<(CatalogResult<T>? Failure, CatalogMenu? Menu)> LoadEditableMenuAsync<T>(
        Scope scope, Guid menuId, CancellationToken ct)
    {
        var menu = await MenuRowAsync(scope, menuId, ct);
        if (menu is null) return (Fail<T>("catalog.not_found", "Menu was not found.", 404), null);
        if (menu.Status == CatalogMenuStatus.Archived)
            return (Fail<T>("catalog.menu_archived", "An archived menu cannot be edited.", 409), null);
        return (null, menu);
    }

    /// <summary>The builder detail projection. When <paramref name="scope"/>
    /// is supplied (the menu-detail read, reorder) and the menu is published,
    /// the DTO also carries the M-4 serving warning computed from the LIVE
    /// snapshot's branch assignment; internal callers without a scope
    /// (export, copy of an unpublished menu) skip it.</summary>
    private async Task<CatalogMenuDetailDto> BuildDetailAsync(
        CatalogMenu menu, CancellationToken ct, Scope? scope = null)
    {
        var sections = await _db.MenuSections.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var items = await _db.MenuItems.AsNoTracking().Where(x => x.MenuId == menu.Id)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Id).ToListAsync(ct);
        var productIds = items.Select(x => x.ProductId).Distinct().ToArray();
        var products = await _db.Products.AsNoTracking()
            .Where(x => productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        // PRICE-LEG SEPARATION: ResolvedPrice stays the base leg; the
        // variant prices + mandatory minimum feed DisplayPrice /
        // HasVariants / VariantFromPrice beside it (see ToDto).
        var variantPrices = await _db.ProductVariants.AsNoTracking()
            .Where(x => productIds.Contains(x.ProductId) && x.IsActive)
            .Select(x => new { x.ProductId, x.Price }).ToListAsync(ct);
        var variantsByProduct = variantPrices.GroupBy(x => x.ProductId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Price).ToArray());
        var mandatoryByProduct = await MandatoryModifierMinimumsAsync(productIds, ct);
        var itemDtos = items
            .Select(x => ToDto(x, products.TryGetValue(x.ProductId, out var p) ? p : null,
                variantsByProduct.GetValueOrDefault(x.ProductId) ?? Array.Empty<decimal>(),
                mandatoryByProduct.GetValueOrDefault(x.ProductId)))
            .ToArray();
        var menuDto = await ToDtoAsync(menu, ct);
        if (scope is not null && menuDto.IsPublished
            && menu.Status == CatalogMenuStatus.Draft)
            menuDto = menuDto with
            {
                ServingWarning = await ServingWarningForReadAsync(scope, menu, ct)
            };
        return new CatalogMenuDetailDto(menuDto,
            sections.Select(ToDto).ToArray(), itemDtos, await MenuBranchIdsAsync(menu.Id, ct));
    }

    /// <summary>The menu's branch assignment (CAT-10): the stored set, or empty —
    /// and an empty set means the menu applies to ALL branches (decision 4).</summary>
    private async Task<IReadOnlyList<Guid>> MenuBranchIdsAsync(Guid menuId, CancellationToken ct)
        => await _db.MenuBranches.AsNoTracking().Where(x => x.MenuId == menuId)
            .OrderBy(x => x.BranchId).Select(x => x.BranchId).ToListAsync(ct);

    // ---------------------------------------------------------------------------
    // Mapping + validation helpers
    // ---------------------------------------------------------------------------

    private async Task<CatalogMenuDto> ToDtoAsync(CatalogMenu row, CancellationToken ct)
    {
        // HasUnpublishedChanges derives from the draft revision vs the revision
        // the current snapshot captured (D-076 decision 5) — one indexed read,
        // only for menus that have ever published. Single-menu callers load
        // just their own snapshot's version; the list path batches the whole
        // page through the same lookup (PublishedSourceVersionsAsync).
        IReadOnlyDictionary<Guid, SnapshotHealth> sourceVersions = row.PublishedSnapshotId is { } snapshotId
            ? await PublishedSourceVersionsAsync(new[] { snapshotId }, ct)
            : EmptySnapshotHealth;
        return ToDto(row, sourceVersions);
    }

    private static readonly IReadOnlyDictionary<Guid, SnapshotHealth> EmptySnapshotHealth
        = new Dictionary<Guid, SnapshotHealth>();

    /// <summary>One snapshot row's health for the admin projection (BE-07):
    /// the draft revision it captured, and whether the row is actually usable
    /// (present, owned by this menu/store/tenant, content deserializes and
    /// agrees with the row's revision).</summary>
    private sealed record SnapshotHealth(int SourceDraftVersion, bool IsHealthy,
        Guid MenuId, Guid StoreId, Guid TenantId);

    /// <summary>The pure projection shared by the single-menu and list paths, so
    /// both derive every field — HasUnpublishedChanges included — identically.
    /// BE-07: a missing/corrupt/foreign snapshot reads HONESTLY — not
    /// published, with unpublished changes (republish is the repair) — never
    /// the old healthy-looking IsPublished=true the resolver contradicted by
    /// serving nothing.</summary>
    private static CatalogMenuDto ToDto(
        CatalogMenu row, IReadOnlyDictionary<Guid, SnapshotHealth> snapshots)
    {
        var isPublished = false;
        var hasUnpublished = false;
        var draftMatchesLive = false;
        if (row.PublishedSnapshotId is { } snapshotId)
        {
            if (snapshots.TryGetValue(snapshotId, out var health) && health.IsHealthy
                && health.MenuId == row.Id && health.StoreId == row.StoreId
                && health.TenantId == row.TenantId)
            {
                isPublished = row.Status != CatalogMenuStatus.Archived;
                hasUnpublished = isPublished && health.SourceDraftVersion != row.Version;
                draftMatchesLive = health.SourceDraftVersion == row.Version;
            }
            else
            {
                hasUnpublished = true;
            }
        }
        // Phase 4 (D5d): the draft-age stamp, projected honestly — the
        // legacy unknown-age sentinel reads null (unknown, never a year-1
        // date), a draft that matches the live snapshot reads null even if
        // a stale stamp somehow survived, and an archived menu (serves
        // nothing, accepts no edits) carries no waiting-draft age.
        var draftChangedAtUtc = row.Status == CatalogMenuStatus.Archived || draftMatchesLive
            || row.DraftChangedAtUtc == CatalogMenu.DraftChangedAtUnknown
            ? null
            : row.DraftChangedAtUtc;
        return new CatalogMenuDto(row.Id, row.TenantId, row.StoreId, row.Name, row.Description,
            row.DisplayOrder, row.IsDefault, row.Status,
            isPublished, row.PublishedVersion, row.PublishedAtUtc, hasUnpublished,
            row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp,
            DraftChangedAtUtc: draftChangedAtUtc);
    }

    /// <summary>Snapshot health for the given ids, in ONE query for the whole
    /// set (tenant-filtered: an admin read names its own tenant). Content is
    /// loaded so corruption is detected, not assumed away (BE-07); missing
    /// ids are simply absent from the result.</summary>
    private async Task<IReadOnlyDictionary<Guid, SnapshotHealth>> PublishedSourceVersionsAsync(
        IEnumerable<Guid> snapshotIds, CancellationToken ct)
    {
        var ids = snapshotIds.Distinct().ToArray();
        if (ids.Length == 0) return EmptySnapshotHealth;
        var rows = await _db.PublishedMenus.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToListAsync(ct);
        return rows.ToDictionary(x => x.Id, x =>
        {
            var content = CatalogPublishedContentSerializer.Deserialize(x.Content);
            var healthy = content is not null
                && content.SourceDraftVersion == x.SourceDraftVersion;
            return new SnapshotHealth(x.SourceDraftVersion, healthy, x.MenuId, x.StoreId, x.TenantId);
        });
    }

    /// <summary>Per-product mandatory-modifier minimums (BE-03) for a set of
    /// products, from their ACTIVE groups/modifiers — the draft twin of the
    /// snapshot computation the public/staff projections run.</summary>
    private async Task<IReadOnlyDictionary<Guid, decimal>> MandatoryModifierMinimumsAsync(
        IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        if (productIds.Count == 0) return new Dictionary<Guid, decimal>();
        var groupsByProduct = await GroupsByProductAsync(productIds, activeOnly: true, ct);
        return groupsByProduct.ToDictionary(
            x => x.Key,
            x => CatalogPricing.MandatoryModifierMinimum(x.Value
                .Where(group => group.MinSelections > 0)
                .Select(group => (
                    group.MinSelections,
                    group.Modifiers.Where(m => m.IsActive).Select(m => m.PriceDelta)))));
    }

    /// <summary>One item DTO with its price legs composed — the
    /// single-item twin of BuildDetailAsync's batched projection.</summary>
    private async Task<CatalogMenuItemDto> ToItemDtoAsync(
        CatalogMenuItem row, CatalogProduct? product, CancellationToken ct)
    {
        var variantPrices = await _db.ProductVariants.AsNoTracking()
            .Where(x => x.ProductId == row.ProductId && x.IsActive)
            .Select(x => x.Price).ToListAsync(ct);
        var mandatory = await MandatoryModifierMinimumsAsync(new[] { row.ProductId }, ct);
        return ToDto(row, product, variantPrices, mandatory.GetValueOrDefault(row.ProductId));
    }

    private static string FormatNullableMoney(decimal? value)
        => value is { } amount ? FormatMoney(amount) : "none";

    /// <summary>The discount triple as one audit-reason token: "off", or the
    /// type and value ("Percentage 20.00" / "FixedAmount 150.00"); a
    /// remembered-but-disabled discount reads "off (Percentage 20.00)".</summary>
    private static string FormatDiscount(bool enabled, CatalogDiscountType? type, decimal? value)
    {
        if (type is null || value is null) return enabled ? "on" : "off";
        var described = $"{type.Value} {FormatMoney(value.Value)}";
        return enabled ? described : $"off ({described})";
    }

    private static CatalogProductDto ToDto(CatalogProduct row) => new(row.Id, row.TenantId, row.StoreId,
        row.Name, row.Description, row.ImageUrl, row.BasePrice, row.Currency,
        row.IsActive, row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp, row.PrepNotes,
        DiscountEnabled: row.DiscountEnabled, DiscountType: row.DiscountType,
        DiscountValue: row.DiscountValue, IsDeal: row.IsDeal);

    private static CatalogMenuSectionDto ToDto(CatalogMenuSection row) => new(row.Id, row.MenuId, row.Name,
        row.DisplayOrder, row.IsActive, row.CreatedAtUtc, row.UpdatedAtUtc,
        row.ConcurrencyStamp);

    private static CatalogMenuItemDto ToDto(CatalogMenuItem row, CatalogProduct? product,
        IReadOnlyCollection<decimal>? variantPrices = null, decimal mandatoryModifierMinimum = 0m)
    {
        var variants = variantPrices ?? Array.Empty<decimal>();
        return new(row.Id, row.MenuId,
        row.SectionId, row.ProductId,
        product?.Name ?? string.Empty, product?.IsActive ?? false,
        row.DisplayOrder, row.Price,
        // PRICE-LEG SEPARATION (C-2/H-1/H-2): ResolvedPrice = base leg
        // (item ?? product base, nullable, nothing folded in);
        // DisplayPrice = (variant min when sized, else leg) + mandatory
        // minimum; VariantFromPrice = the variant minimum alone.
        CatalogPricing.ResolveBasePrice(null, row.Price, product?.BasePrice),
        CatalogPricing.ResolveDisplayPrice(null, row.Price, product?.BasePrice,
            variants, mandatoryModifierMinimum),
        variants.Count > 0,
        variants.Count > 0 ? variants.Min() : null,
        product?.Currency ?? "PKR",
        row.Description, row.IsAvailable,
        row.DineIn, row.Takeaway, row.WhatsAppOrdering, row.Delivery,
        row.CreatedAtUtc, row.UpdatedAtUtc, row.ConcurrencyStamp);
    }

    // Internal since FluentValidation Stage 4: the product request validators
    // delegate to this lifted helper verbatim.
    internal static string? ValidateProduct(string? name, string? description,
        string? imageUrl, decimal? basePrice, string? currency,
        string? prepNotes = null,
        bool discountEnabled = false, CatalogDiscountType? discountType = null,
        decimal? discountValue = null,
        bool isDeal = false,
        IReadOnlyList<CatalogDealComponentRequest>? dealComponents = null)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 160) return "A product name of at most 160 characters is required.";
        if (CleanText(description) is { Length: > 100 }) return "The description must be at most 100 characters.";
        if (CleanText(prepNotes) is { Length: > 1000 }) return "The prep notes must be at most 1000 characters.";
        if (!IsAcceptableImageUrl(imageUrl)) return "The product image must be this tenant's uploaded media URL or an absolute https URL.";
        if (ValidateMoney(basePrice, "base price") is { } moneyError) return moneyError;
        if (ValidateDiscount(discountEnabled, discountType, discountValue) is { } discountError)
            return discountError;
        if (ValidateDealShape(isDeal, dealComponents) is { } dealError)
            return dealError;
        var normalized = NormalizeCurrency(currency);
        if (normalized.Length != 3 || normalized.Any(c => c is < 'A' or > 'Z'))
            return "The currency must be a three-letter currency code.";
        // The platform's supported set (the Store STR-FR-032 discipline): a
        // plausible but unsupported currency must not reach a public price.
        if (!CoreKit.Shared.Currencies.IsSupported(normalized)) return "That currency is not supported by the platform yet.";
        return null;
    }

    /// <summary>
    /// The product-discount shape rules (2026-12-15), checked wherever a
    /// product profile is written (the validators delegate here through
    /// ValidateProduct): an ENABLED discount needs a type and a value
    /// above zero; a percentage is at most 100; a fixed amount may exceed
    /// any given price (pricing clamps at zero). A DISABLED discount may
    /// carry no type/value, or a remembered pair — but a supplied pair is
    /// still bound-checked, so re-enabling can never surface a stored
    /// value the enabled rules would refuse. The value also passes the
    /// D-100 money standard (range + at most two decimal places): it is
    /// stored numeric(18,2), where a third decimal would silently round.
    /// An undefined enum value (a numeric JSON payload) is refused, never
    /// stored.
    /// </summary>
    internal static string? ValidateDiscount(bool discountEnabled,
        CatalogDiscountType? discountType, decimal? discountValue)
    {
        if (discountType is { } type && type is not (CatalogDiscountType.Percentage or CatalogDiscountType.FixedAmount))
            return "The discount type must be Percentage or FixedAmount.";
        if (discountEnabled && discountType is null)
            return "Choose a discount type: Percentage or FixedAmount.";
        if (discountEnabled && discountValue is null)
            return "Enter a discount value above zero.";
        if (ValidateMoney(discountValue, "discount value") is { } moneyError) return moneyError;
        if (discountValue is { } value)
        {
            if (discountEnabled && value <= 0)
                return "Enter a discount value above zero.";
            if (discountType == CatalogDiscountType.Percentage && value > 100m)
                return "A percentage discount cannot be more than 100.";
        }
        return null;
    }

    // Internal since FluentValidation Stage 4: the menu request validators
    // delegate to this lifted helper verbatim.
    internal static string? ValidateMenu(string? name, string? description)
    {
        var cleanName = CleanText(name);
        if (cleanName is null || cleanName.Length > 160) return "A menu name of at most 160 characters is required.";
        if (CleanText(description) is { Length: > 100 }) return "The description must be at most 100 characters.";
        return null;
    }


    // Q-16 (L10-10): one supported-currency registry (CoreKit.Shared).
    private static string NormalizeCurrency(string? currency)
        => CoreKit.Shared.Currencies.Normalize(currency);

    /// <summary>Media lifecycle: an own-media picture being saved must
    /// be a real stored public picture of this tenant (existence +
    /// purpose), not merely well-shaped — a payment proof or a deleted
    /// file can never become a food photo. External https stays
    /// allowed (import/legacy); blank is fine. No verifier registered
    /// (hand-built tests) = shape check stands alone.</summary>
    /// <summary>Assign/delete race lock (media review): a catalog
    /// write that references a stored picture holds the per-tenant
    /// media lock from the existence/purpose check through its save;
    /// the host delete path holds the same lock from reference scan
    /// through removal. No verifier (hand-built tests) or no
    /// own-media picture = no-op. Callers must not nest it (import
    /// confirm relies on the create/update core re-checking under
    /// the lock per product instead of holding it across the whole
    /// confirm).</summary>
    internal async Task<IAsyncDisposable> AcquireMediaLockAsync(
        string? imageUrl, Guid tenantId, CancellationToken ct)
    {
        var clean = CleanText(imageUrl);
        if (_mediaVerifier is null || clean is null
            || !clean.StartsWith("/media/files/", StringComparison.Ordinal))
            return NoOpAsyncDisposable.Instance;
        return await _mediaVerifier.AcquireMediaAssignmentLockAsync(tenantId, ct);
    }

    /// <summary>Unconditional form for writes that freeze whatever
    /// pictures the draft currently references (menu publish).</summary>
    internal async Task<IAsyncDisposable> AcquireMediaLockAsync(
        Guid tenantId, CancellationToken ct)
        => _mediaVerifier is null
            ? NoOpAsyncDisposable.Instance
            : await _mediaVerifier.AcquireMediaAssignmentLockAsync(tenantId, ct);

    private sealed class NoOpAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoOpAsyncDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal async Task<bool> IsStoredPublicPictureAsync(
        string? imageUrl, Guid tenantId, CancellationToken ct)
    {
        var clean = CleanText(imageUrl);
        if (clean is null || !clean.StartsWith("/media/files/", StringComparison.Ordinal))
            return true;
        if (_mediaVerifier is null) return true;
        return await _mediaVerifier.IsStoredMediaAsync(tenantId, clean,
            new[] { "store-logo", "store-cover", "menu-item" }, ct);
    }

    /// <summary>ICatalogMediaReferences: every product/deal picture
    /// reference of this tenant, plain-labelled for the library —
    /// INCLUDING pictures referenced only inside the LIVE published
    /// menu snapshot (media review): the draft product may already
    /// point at a new picture (or be deleted) while customers still
    /// see the frozen snapshot, so deleting that file would break
    /// the live menu. Only the snapshot each menu currently points
    /// at counts; superseded snapshots serve nobody. Staged import
    /// rows count too — deleting their picture would strand the
    /// review the merchant is mid-way through (confirm re-checks
    /// under the media lock, so this is protection, not the only
    /// guard). An unreadable live snapshot fails the scan (the
    /// caller answers 503 and keeps the file) rather than guessing
    /// it references nothing.</summary>
    public async Task<IReadOnlyList<CatalogMediaReference>> ListCatalogMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var references = new List<CatalogMediaReference>();
        var rows = await _db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ImageUrl != null && x.ImageUrl != "")
            .Select(x => new { x.Name, x.ImageUrl, x.IsDeal })
            .ToListAsync(ct);
        references.AddRange(rows.Select(x => new CatalogMediaReference(x.ImageUrl!,
            x.IsDeal ? $"Deal: {x.Name}" : $"Food: {x.Name}")));

        var liveSnapshotIds = await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.PublishedSnapshotId != null)
            .Select(x => x.PublishedSnapshotId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (liveSnapshotIds.Count > 0)
        {
            var snapshots = await _db.PublishedMenus.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId && liveSnapshotIds.Contains(x.Id))
                .Select(x => x.Content)
                .ToListAsync(ct);
            // A menu pointing at a missing/foreign snapshot row is
            // unknown reference state, not "no references".
            if (snapshots.Count != liveSnapshotIds.Count)
                throw new InvalidOperationException(
                    "A live menu snapshot could not be read for the media reference scan.");
            foreach (var json in snapshots)
            {
                var content = CatalogPublishedContentSerializer.Deserialize(json)
                    ?? throw new InvalidOperationException(
                        "A live menu snapshot could not be read for the media reference scan.");
                var items = content.Sections.SelectMany(s => s.Items)
                    .Concat(content.UnsectionedItems);
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.ImageUrl))
                        references.Add(new CatalogMediaReference(item.ImageUrl,
                            item.IsDeal
                                ? $"Live menu deal: {item.Name}"
                                : $"Live menu food: {item.Name}"));
                }
            }
        }

        var staged = await _db.ImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.ImageUrl != null && x.ImageUrl != ""
                && x.Session.TenantId == tenantId
                && x.Session.Status == CatalogImportStatus.Staged)
            .Select(x => new { x.ProductName, x.ImageUrl })
            .ToListAsync(ct);
        references.AddRange(staged.Select(x => new CatalogMediaReference(x.ImageUrl!,
            $"Import being reviewed: {x.ProductName}")));
        return references;
    }

    /// <summary>Media lifecycle Phase A: saved product/deal name for
    /// the media display name. Tenant ownership AND kind are
    /// verified in the query — another tenant's entity, a missing
    /// entity, or a kind mismatch all answer null, so a client can
    /// never borrow another shop's food name for its file label.
    /// Same trusted-seam RLS discipline as the reference scan.</summary>
    public async Task<string?> ResolveMediaEntityNameAsync(
        Guid tenantId, string entityKind, Guid entityId,
        CancellationToken ct = default)
    {
        var isDeal = entityKind switch
        {
            "deal" => true,
            "product" => false,
            _ => (bool?)null,
        };
        if (isDeal is null || entityId == Guid.Empty) return null;
        using var _ = _rls?.EnterSystem();
        return await _db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == entityId
                && x.IsDeal == isDeal.Value)
            .Select(x => x.Name)
            .FirstOrDefaultAsync(ct);
    }

    // A product image is either an absolute http/https URL or one of this
    // API's own media URLs — the /media/upload result is a same-origin path
    // under /media/files/ (the SubmitManualPaymentRequestValidator precedent
    // for payment proof). Before this widening, an image uploaded through
    // POST /media/upload could never be attached to a product at all.
    internal static bool IsAcceptableImageUrl(string? value, Guid? tenantId = null)
    {
        var clean = CleanText(value);
        if (clean is null) return true;
        if (clean.Length > 500) return false;
        if (clean.StartsWith("/media/files/", StringComparison.Ordinal))
        {
            var parts = clean.Split('/');
            if (parts.Length != 5 || parts[0].Length != 0 || parts[1] != "media" || parts[2] != "files") return false;
            if (!Guid.TryParseExact(parts[3], "N", out var scope) || scope == Guid.Empty) return false;
            if (tenantId is { } own && scope != own) return false;
            var dot = parts[4].LastIndexOf('.');
            if (dot <= 0) return false;
            if (!Guid.TryParseExact(parts[4][..dot], "N", out var fileId) || fileId == Guid.Empty) return false;
            return parts[4][(dot + 1)..].ToLowerInvariant() is "jpg" or "png" or "webp";
        }
        return Uri.TryCreate(clean, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);
    }

    private void Touch(CatalogProduct row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    /// <summary>
    /// A product-level change (profile, price, active state, variants, modifiers)
    /// changes what the NEXT publish of every menu placing that product would
    /// produce — so each such menu's draft revision moves too, and its
    /// HasUnpublishedChanges verdict stays truthful even though the menu's own
    /// rows were not edited (D-076 decision 5). Menus are loaded through the
    /// tenant-filtered set; the caller's save persists the bumps with the change
    /// itself.
    /// </summary>
    private Task BumpMenusContainingProductAsync(Guid productId, CancellationToken ct)
        => BumpMenusContainingProductsAsync(new[] { productId }, ct);

    /// <summary>The plural form (shared add-on groups, 2026-12-16): every
    /// menu placing ANY of the named foods bumps exactly once, however
    /// many of the foods it places.</summary>
    private async Task BumpMenusContainingProductsAsync(
        IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        if (productIds.Count == 0) return;
        var ids = productIds.Distinct().ToArray();
        // Deal (2026-12-15): a component's change (rename, price,
        // deactivation) changes what the next publish of every menu
        // placing a DEAL containing it would produce — those menus bump
        // too, so HasUnpublishedChanges stays truthful.
        var dealIds = await _db.DealComponents.AsNoTracking()
            .Where(x => ids.Contains(x.ComponentProductId))
            .Select(x => x.DealProductId).Distinct().ToListAsync(ct);
        var menuIds = await _db.MenuItems
            .Where(x => ids.Contains(x.ProductId) || dealIds.Contains(x.ProductId))
            .Select(x => x.MenuId).Distinct().ToListAsync(ct);
        if (menuIds.Count == 0) return;
        var menus = await _db.Menus.Where(x => menuIds.Contains(x.Id)).ToListAsync(ct);
        foreach (var menu in menus) TouchMenu(menu);
    }

    /// <summary>Every menu-content mutation routes through here: the draft revision
    /// increments (that is what makes a later publish differ from the live
    /// snapshot) alongside the standard touch. Phase 4 (D5d): the FIRST such
    /// mutation after a publish (stamp cleared) records when the draft first
    /// diverged; later edits keep that stamp, so the age is the age of the
    /// oldest unpublished change, not the newest edit. A legacy
    /// unknown-age sentinel is non-null and therefore preserved — an edit
    /// today must not invent a young age for changes that predate the
    /// column. The stamp rides the same row update (and concurrency token)
    /// as the revision bump, so a concurrent editor loses with the usual
    /// 409 and the winner's stamp stands.</summary>
    private void TouchMenu(CatalogMenu row, bool stampDraft = true)
    {
        row.Version++;
        if (stampDraft) row.DraftChangedAtUtc ??= UtcNow;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void StageAudit(Guid storeId, string operation, string entityType, Guid entityId, string? reason)
    {
        _db.AuditLogs.Add(new CatalogAuditLog
        {
            Id = Guid.NewGuid(), TenantId = CurrentTenantId ?? Guid.Empty, StoreId = storeId,
            Operation = operation, EntityType = entityType, EntityId = entityId.ToString("N"),
            ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private static string? CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }

    private static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var clean = reason.Trim();
        return clean.Length <= 500 ? clean : clean[..500];
    }

    private static (int Page, int Size) NormalizePage(int page, int size)
        => (Math.Max(1, page), Math.Clamp(size, 1, 100));
}
