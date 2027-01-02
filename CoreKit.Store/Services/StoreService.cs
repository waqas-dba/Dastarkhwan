using System.Security.Claims;
using CoreKit.Access.Contracts;
using System.Text;
using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Store.Services;

public sealed partial class StoreService : IStoreService, IStoreBrandingMediaReferences
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly StoreDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly ITenantIdLookup? _tenantLookup;
    private readonly IStorePermissionChecker? _permissions;
    private readonly StoreEntitlementGate _entitlements;
    private readonly IStoreTenantStatusChecker? _tenantStatus;
    private readonly ILogger<StoreService>? _logger;
    private readonly IValidator<CreateStoreRequest> _createStoreValidator;
    private readonly IValidator<UpdateStoreProfileRequest> _updateProfileValidator;
    private readonly IValidator<UpdateStoreBrandingRequest> _updateBrandingValidator;
    private readonly IValidator<ChangeStoreSlugRequest> _changeSlugValidator;
    private readonly IValidator<ChangeStoreStatusRequest> _changeStoreStatusValidator;
    private readonly IValidator<CreateBranchRequest> _createBranchValidator;
    private readonly IValidator<UpdateBranchRequest> _updateBranchValidator;
    private readonly IValidator<UpdateBranchAddressRequest> _updateBranchAddressValidator;
    private readonly IValidator<UpdateBranchLocationRequest> _updateBranchLocationValidator;
    private readonly IValidator<UpdateBranchChannelsRequest> _updateBranchChannelsValidator;
    private readonly IValidator<UpdateStoreTaxRequest> _updateTaxValidator;
    private readonly IValidator<UpdateStoreServiceChargeRequest> _updateServiceChargeValidator;
    private readonly IValidator<UpdateStoreDiscountThresholdRequest> _updateDiscountThresholdValidator;
    private readonly IDeliveryService? _delivery;
    private readonly IValidator<UpdateBranchPaymentMethodsRequest> _updatePaymentMethodsValidator;
    private readonly IValidator<UpdateBranchSessionSettingsRequest> _updateSessionSettingsValidator;
    private readonly IValidator<ChangeBranchStatusRequest> _changeBranchStatusValidator;
    private readonly IValidator<UpdateBranchHoursRequest> _updateHoursValidator;
    private readonly IValidator<UpdateBranchSpecialHoursRequest> _updateSpecialHoursValidator;
    private readonly IValidator<CreateBranchSectionRequest> _createSectionValidator;
    private readonly IValidator<UpdateBranchSectionRequest> _updateSectionValidator;
    private readonly IValidator<CreateBranchTableRequest> _createTableValidator;
    private readonly IValidator<UpdateBranchTableRequest> _updateTableValidator;
    private readonly IValidator<RevokeBranchTableQrRequest> _revokeTableQrValidator;
    private readonly IValidator<RevokeStoreQrRequest> _revokeStoreQrValidator;
    private readonly IValidator<SaveStorefrontConfigDraftRequest> _saveStorefrontDraftValidator;
    private readonly IValidator<CreateStoreDomainRequest> _createDomainValidator;
    private readonly IValidator<SaveStoreBoundaryRequest> _saveBoundaryValidator;
    private readonly IValidator<UpdateStoreLocationRequest> _updateStoreLocationValidator;
    private readonly IValidator<SaveBranchDineInVerificationRequest> _saveDineInVerificationValidator;
    private readonly IDomainTxtResolver? _txtResolver;
    private readonly IRlsSystemScope? _rls;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly IMediaReferenceVerifier? _mediaVerifier;
    private readonly IAccessService? _access;
    private readonly int _maxBoundaryPolygonPoints;
    private readonly TableQrOptions _tableQrOptions;

    public StoreService(StoreDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        ITenantIdLookup? tenantLookup = null, IStorePermissionChecker? permissions = null,
        StoreEntitlementGate? entitlements = null, IStoreTenantStatusChecker? tenantStatus = null,
        ILogger<StoreService>? logger = null,
        IValidator<CreateStoreRequest>? createStoreValidator = null,
        IValidator<UpdateStoreProfileRequest>? updateProfileValidator = null,
        IValidator<UpdateStoreBrandingRequest>? updateBrandingValidator = null,
        IValidator<ChangeStoreSlugRequest>? changeSlugValidator = null,
        IValidator<ChangeStoreStatusRequest>? changeStoreStatusValidator = null,
        IValidator<CreateBranchRequest>? createBranchValidator = null,
        IValidator<UpdateBranchRequest>? updateBranchValidator = null,
        IValidator<UpdateBranchAddressRequest>? updateBranchAddressValidator = null,
        IValidator<UpdateBranchLocationRequest>? updateBranchLocationValidator = null,
        IValidator<UpdateBranchChannelsRequest>? updateBranchChannelsValidator = null,
        IValidator<UpdateStoreTaxRequest>? updateTaxValidator = null,
        IValidator<UpdateStoreServiceChargeRequest>? updateServiceChargeValidator = null,
        IValidator<UpdateStoreDiscountThresholdRequest>? updateDiscountThresholdValidator = null,
        IValidator<UpdateBranchPaymentMethodsRequest>? updatePaymentMethodsValidator = null,
        IValidator<UpdateBranchSessionSettingsRequest>? updateSessionSettingsValidator = null,
        IValidator<ChangeBranchStatusRequest>? changeBranchStatusValidator = null,
        IValidator<UpdateBranchHoursRequest>? updateHoursValidator = null,
        IValidator<UpdateBranchSpecialHoursRequest>? updateSpecialHoursValidator = null,
        IValidator<CreateBranchSectionRequest>? createSectionValidator = null,
        IValidator<UpdateBranchSectionRequest>? updateSectionValidator = null,
        IValidator<CreateBranchTableRequest>? createTableValidator = null,
        IValidator<UpdateBranchTableRequest>? updateTableValidator = null,
        IValidator<RevokeBranchTableQrRequest>? revokeTableQrValidator = null,
        IValidator<RevokeStoreQrRequest>? revokeStoreQrValidator = null,
        IValidator<SaveStorefrontConfigDraftRequest>? saveStorefrontDraftValidator = null,
        IValidator<CreateStoreDomainRequest>? createDomainValidator = null,
        IDomainTxtResolver? txtResolver = null,
        IDeliveryService? delivery = null, IRlsSystemScope? rls = null,
        IBranchAccessGuard? branchGuard = null,
        IValidator<SaveStoreBoundaryRequest>? saveBoundaryValidator = null,
        IValidator<UpdateStoreLocationRequest>? updateStoreLocationValidator = null,
        IConfiguration? configuration = null,
        IValidator<SaveBranchDineInVerificationRequest>? saveDineInVerificationValidator = null,
        IMediaReferenceVerifier? mediaVerifier = null,
        IOptions<TableQrOptions>? tableQrOptions = null,
        // Owner-only domain writes (2027-01-02): optional trailing port,
        // the CatalogService precedent. Production composition supplies
        // it and the fresh owner check binds; a hand-built instance
        // without it keeps the store.manage guard alone (tests/tools).
        IAccessService? access = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time; _tenantLookup = tenantLookup; _permissions = permissions;
        _mediaVerifier = mediaVerifier; _access = access;
        // An unwired gate is not an error: the gate with no reader behind it resolves
        // every question fail-closed (limit 0), which is exactly the ST-02 contract.
        _entitlements = entitlements ?? new StoreEntitlementGate(null);
        _tenantStatus = tenantStatus;
        // Request-shape validators (FluentValidation Stage 4): optional so hand-built
        // instances (tools, tests) keep working with the module's own validators;
        // production composition supplies the registered instances (AddStore).
        _createStoreValidator = createStoreValidator ?? new CreateStoreRequestValidator();
        _updateProfileValidator = updateProfileValidator ?? new UpdateStoreProfileRequestValidator();
        _updateBrandingValidator = updateBrandingValidator ?? new UpdateStoreBrandingRequestValidator();
        _changeSlugValidator = changeSlugValidator ?? new ChangeStoreSlugRequestValidator();
        _changeStoreStatusValidator = changeStoreStatusValidator ?? new ChangeStoreStatusRequestValidator();
        _createBranchValidator = createBranchValidator ?? new CreateBranchRequestValidator();
        _updateBranchValidator = updateBranchValidator ?? new UpdateBranchRequestValidator();
        _updateBranchAddressValidator = updateBranchAddressValidator ?? new UpdateBranchAddressRequestValidator();
        _updateBranchLocationValidator = updateBranchLocationValidator ?? new UpdateBranchLocationRequestValidator();
        _updateBranchChannelsValidator = updateBranchChannelsValidator ?? new UpdateBranchChannelsRequestValidator();
        _updateTaxValidator = updateTaxValidator ?? new UpdateStoreTaxRequestValidator();
        _updateServiceChargeValidator = updateServiceChargeValidator ?? new UpdateStoreServiceChargeRequestValidator();
        _updateDiscountThresholdValidator = updateDiscountThresholdValidator ?? new UpdateStoreDiscountThresholdRequestValidator();
        _delivery = delivery;
        _updatePaymentMethodsValidator = updatePaymentMethodsValidator ?? new UpdateBranchPaymentMethodsRequestValidator();
        _updateSessionSettingsValidator = updateSessionSettingsValidator ?? new UpdateBranchSessionSettingsRequestValidator();
        _changeBranchStatusValidator = changeBranchStatusValidator ?? new ChangeBranchStatusRequestValidator();
        _updateHoursValidator = updateHoursValidator ?? new UpdateBranchHoursRequestValidator();
        _updateSpecialHoursValidator = updateSpecialHoursValidator ?? new UpdateBranchSpecialHoursRequestValidator();
        _createSectionValidator = createSectionValidator ?? new CreateBranchSectionRequestValidator();
        _updateSectionValidator = updateSectionValidator ?? new UpdateBranchSectionRequestValidator();
        _createTableValidator = createTableValidator ?? new CreateBranchTableRequestValidator();
        _updateTableValidator = updateTableValidator ?? new UpdateBranchTableRequestValidator();
        _revokeTableQrValidator = revokeTableQrValidator ?? new RevokeBranchTableQrRequestValidator();
        _revokeStoreQrValidator = revokeStoreQrValidator ?? new RevokeStoreQrRequestValidator();
        _saveStorefrontDraftValidator = saveStorefrontDraftValidator ?? new SaveStorefrontConfigDraftRequestValidator();
        _createDomainValidator = createDomainValidator ?? new CreateStoreDomainRequestValidator();
        _saveBoundaryValidator = saveBoundaryValidator ?? new SaveStoreBoundaryRequestValidator();
        _updateStoreLocationValidator = updateStoreLocationValidator ?? new UpdateStoreLocationRequestValidator();
        _saveDineInVerificationValidator = saveDineInVerificationValidator ?? new SaveBranchDineInVerificationRequestValidator();
        // A5b: the DNS TXT port — optional so hand-built instances keep
        // working; an unwired resolver makes Verify answer the retryable
        // dns_unreachable failure, never a false "not verified".
        _txtResolver = txtResolver; _rls = rls; _branchGuard = branchGuard;
        // The shop-boundary polygon obeys the SAME platform corner cap
        // as delivery areas (Delivery:MaxZonePolygonPoints, default
        // 100, clamped 3..500 exactly like DeliveryOptions). Read from
        // configuration directly: DeliveryOptions lives in the Delivery
        // implementation, which Store must not reference. DI supplies
        // IConfiguration in the host; hand-built instances get 100.
        _maxBoundaryPolygonPoints =
            int.TryParse(configuration?["Delivery:MaxZonePolygonPoints"], out var boundaryCap)
                ? Math.Clamp(boundaryCap, 3, 500)
                : 100;
        // Stable table-QR key (2027-01-02): DI supplies the bound options
        // (AddStore); hand-built instances may pass options directly or
        // carry the key in IConfiguration. Unwired = no key = the
        // fail-closed 503 at derive time, never a startup failure.
        _tableQrOptions = tableQrOptions?.Value
            ?? new TableQrOptions
            {
                DerivationKey = configuration?["Store:TableQr:DerivationKey"]
            };
        // Optional logger (D-060, Theme G / QA-8): the SubscriptionService precedent —
        // null in direct test construction, supplied by DI in the host. Logging sits at
        // lifecycle/mutation decision points only and complements the audit rows; it
        // never carries contact numbers, tokens or other sensitive values.
        _logger = logger;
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

    private static StoreResult<T> Fail<T>(string code, string message, int status = 400)
        => StoreResult<T>.Fail(code, message, status);

    /// <summary>OB-09: validation failure with every field error; the
    /// detail message remains the first error, exactly as before.</summary>
    private static StoreResult<T> Fail<T>(string code, ValidationFailure failure, int status = 400)
        => StoreResult<T>.Fail(code, failure.Message, status, failure.FieldErrors);

    private readonly record struct ValidationFailure(
        string Message, IReadOnlyList<StoreFieldError> FieldErrors);

    /// <summary>
    /// The one service-boundary validation execution point (FluentValidation Stage 4,
    /// plan §C.1): runs the request's validator and returns the FIRST failure message,
    /// or null when the request's shape is valid — preserving the module's existing
    /// single-message failure behaviour (D-059 canonical envelope). Each operation
    /// calls it at exactly the position its former inline shape checks ran (after the
    /// existing permission/tenant/store/branch gates those checks followed), and maps
    /// a non-null message to the module's existing validation failure result
    /// (store.validation, or the operation's dedicated code where one exists, e.g.
    /// store.slug_invalid). Business, database and authorization checks are never in
    /// validators and stay in the operations themselves.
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
            .Select(e => new StoreFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct()
            .Take(50)
            .ToArray();
        return new ValidationFailure(validation.Errors[0].ErrorMessage, fieldErrors);
    }

    /// <summary>OB-09: FluentValidation property path ("Address.City",
    /// "Items[0].Price") to the JSON field path the client sent
    /// ("address.city", "items[0].price"). Only the caller's own input
    /// field names are ever named — no internal/existence leakage.</summary>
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
    //  - Explicit StoreSystemCall.Begin() scope: trusted server composition
    //    (background worker, seeder) inside the trust boundary — proceed.
    //  - No authenticated actor outside a system-call scope, or missing
    //    IStorePermissionChecker: fail CLOSED.
    //  - Tenant writes use the fresh (cache-bypassing) check; reads the standard one.
    // ---------------------------------------------------------------------------

    private const string ForbiddenCode = "store.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this store operation.";

    private static bool IsSystemCall => StoreSystemCall.IsActive;

    /// <summary>Returns the failure to return to the caller, or null when the call may proceed.</summary>
    private async Task<StoreResult<T>?> GuardTenantAsync<T>(string permission, bool fresh, CancellationToken ct)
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

    /// <summary>D-153: tenant-wide store surfaces stay tenant-only.</summary>
    private async Task<StoreResult<T>?> GuardTenantOnlyAsync<T>(string permission, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
           || await _branchGuard.HasTenantPermissionAsync(permission, fresh: false, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);

    /// <summary>D-153: branch read needs store.view on that branch (or tenant).</summary>
    private async Task<StoreResult<T>?> GuardBranchViewAsync<T>(Guid branchId, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
           || await _branchGuard.HasPermissionForBranchAsync(
               branchId, StorePermissionNames.View, fresh: false, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);

    /// <summary>MVP-18: branch write reach — tenant store.manage, or
    /// branches.manage held for THIS branch. Other branches refuse.</summary>
    private async Task<StoreResult<T>?> GuardBranchWriteAsync<T>(Guid branchId, CancellationToken ct)
    {
        if (IsSystemCall || _branchGuard is null) return null;
        if (await _branchGuard.HasTenantPermissionAsync(StorePermissionNames.Manage, fresh: true, ct))
            return null;
        if (await _branchGuard.HasPermissionForBranchAsync(
                branchId, StorePermissionNames.BranchManage, fresh: true, ct))
            return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>D-153 tables surface: tenant store.* or branch tables.*.</summary>
    private async Task<StoreResult<T>?> GuardTablesBranchAsync<T>(
        Guid branchId, bool write, CancellationToken ct)
    {
        if (IsSystemCall || _branchGuard is null) return null;
        if (await _branchGuard.HasTenantPermissionAsync(
                write ? StorePermissionNames.Manage : StorePermissionNames.View, write, ct))
            return null;
        if (await _branchGuard.HasPermissionForBranchAsync(
                branchId, write ? StorePermissionNames.TablesManage : StorePermissionNames.TablesView,
                write, ct))
            return null;
        if (!write && await _branchGuard.HasPermissionForBranchAsync(
                branchId, StorePermissionNames.View, fresh: false, ct))
            return null;
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>Any-of variant (D-146A, table surface): allowed when the caller
    /// holds ANY of the named permissions, each checked with the same
    /// fresh-on-writes discipline as the single-permission guard.</summary>
    private async Task<StoreResult<T>?> GuardTenantAnyAsync<T>(bool fresh, CancellationToken ct, params string[] permissions)
    {
        if (IsSystemCall) return null;
        if (ActorId is null || _permissions is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        foreach (var permission in permissions)
        {
            var allowed = fresh
                ? await _permissions.HasFreshPermissionAsync(permission, ct)
                : await _permissions.HasPermissionAsync(permission, ct);
            if (!allowed && _branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
            {
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                allowed = branches is null || branches.Count > 0;
            }
            if (allowed) return null;
        }
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    // Only a PostgreSQL unique violation (SQLSTATE 23505) proves the caller lost an insert
    // race against one of the module's unique indexes; any other database failure must
    // surface instead of being misreported as a conflict (the D-036 discipline). The whole
    // inner-exception chain is walked because EF Core may wrap the provider exception.
    // Deliberately PostgreSQL-only, mirroring Subscription: the SQLite test harness never
    // reaches the save-time race handling this guards — sequential duplicates are all
    // rejected by the pre-insert checks inside the creation transaction.
    internal static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: "23505" })
                return true;
        return false;
    }

    // Optimistic-concurrency mapping (the Subscription payment-review precedent): the
    // Store row carries a live ConcurrencyStamp token, so a save that loses a race
    // against a concurrent edit throws DbUpdateConcurrencyException. That is a caller
    // conflict, not a server fault — it maps to the same 409 class as the module's
    // other state conflicts (store.already_exists, store.invalid_transition) instead
    // of surfacing as an unhandled 500. The tracker is cleared so the failed unit of
    // work cannot leak stale state into a later operation on this context.
    private const string ConcurrencyConflictCode = "store.concurrency_conflict";
    private const string ConcurrencyConflictMessage = "The store changed concurrently; reload before saving again.";

    private static StoreResult<T> ConcurrencyConflict<T>()
        => Fail<T>(ConcurrencyConflictCode, ConcurrencyConflictMessage, 409);

    /// <summary>Saves the pending changes, returning the 409 concurrency failure to
    /// return to the caller, or null when the save succeeded. Callers whose save can
    /// also lose a unique-index race keep their own catch for that case.</summary>
    private async Task<StoreResult<T>?> TrySaveAsync<T>(CancellationToken ct)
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
    // Suspended-tenant fail-closed (T-3, STR-SEC-009): a non-Active tenant's store
    // operations fail with store.tenant_suspended at THIS layer — not only where
    // tenant-resolution middleware happens to intercept the request — with the
    // tenant's status read through the IStoreTenantStatusChecker port (Tenant is
    // the authority; Store never touches Tenant's implementation). The failure
    // posture mirrors the permission guard exactly: system composition without an
    // authenticated actor proceeds; an authenticated actor with no checker wired,
    // an unknown tenant, or a checker that throws all fail CLOSED.
    // ---------------------------------------------------------------------------

    private const string TenantSuspendedCode = "store.tenant_suspended";
    private const string TenantSuspendedMessage = "The tenant is not active; store operations are unavailable.";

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
    private async Task<StoreResult<T>?> GuardTenantActiveAsync<T>(Guid tenantId, CancellationToken ct)
        => await IsTenantActiveAsync(tenantId, ct)
            ? null
            : Fail<T>(TenantSuspendedCode, TenantSuspendedMessage, 403);

    // ---------------------------------------------------------------------------
    // Creation — the one-store rule. Runs inside a transaction holding a tenant-scoped
    // PostgreSQL advisory transaction lock (the AccessUnitOfWork precedent): concurrent
    // creates for the same tenant serialize on the lock, the existence check and the
    // insert are atomic, and UNIQUE(TenantId) is the backstop whose violation maps to
    // the same store.already_exists outcome. On non-PostgreSQL providers (the SQLite
    // test harness) the lock call is skipped and the unique index alone arbitrates.
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<StoreDto>> CreateStoreAsync(CreateStoreRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "Store details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (_tenantLookup is not null && !await _tenantLookup.ExistsAsync(tenantId, ct))
            return Fail<StoreDto>("store.tenant_not_found", "Tenant was not found.", 404);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline name check ran: CreateStoreRequestValidator lifts it verbatim.
        // The slug checks below keep their dedicated codes and stay here.
        if (await FirstValidationErrorAsync(_createStoreValidator, request, ct) is { } validation)
            return Fail<StoreDto>("store.validation", validation);
        var name = CleanText(request.Name)!;
        // OB-11: an EXPLICIT slug stays strict (invalid/reserved refused with
        // their dedicated codes). A slug DERIVED from the name never blocks
        // creation: long names truncate at a hyphen boundary, short or
        // non-Latin names fall back to a plain base, and a reserved derived
        // word is suffixed instead of refused.
        string slug;
        if (CleanText(request.Slug) is { } explicitSlug)
        {
            var normalized = NormalizeSlug(explicitSlug);
            if (normalized is null)
                return Fail<StoreDto>("store.slug_invalid",
                    "The slug must be 3-80 characters of letters, digits and hyphens.");
            if (ReservedSlugs.Contains(normalized))
                return Fail<StoreDto>("store.slug_reserved", "That slug is reserved for the platform and cannot be used for a store.");
            slug = normalized;
        }
        else
        {
            slug = DeriveSlug(name, "shop");
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                if (_db.Database.ProviderName == NpgsqlProviderName)
                {
                    // hashtextextended returns bigint -> matches pg_advisory_xact_lock(bigint)
                    var lockKey = $"store:create:{tenantId:N}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }

                if (await _db.Stores.AsPlatformAdmin().AnyAsync(x => x.TenantId == tenantId, ct))
                    return Fail<StoreDto>("store.already_exists", "This tenant already has a store; a tenant owns exactly one store.", 409);
                if (await SlugTakenAsync(slug, excludingStoreId: null, ct))
                    return await SlugTakenFailureAsync(slug, excludingStoreId: null, ct);

                var row = new Domain.Store
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, Name = name, Slug = slug,
                    DefaultCurrency = "PKR", DefaultLocale = "en-PK", IsPublic = true,
                    Status = StoreStatus.Draft, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.Stores.Add(row);
                StageAudit(row, "store.created", null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Store {StoreId} created for tenant {TenantId}.", row.Id, tenantId);
                return StoreResult<StoreDto>.Success(ToDto(row));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            // Creation only inserts, so the concurrency token cannot normally be the
            // arbitrator here; mapped anyway so no StoreService save can ever leak the
            // raw exception as a 500 (the standing catch discipline for this module).
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A create that raced past the checks lost to one of the unique indexes;
            // re-reading distinguishes which rule arbitrated (D-036 catch discipline).
            _db.ChangeTracker.Clear();
            if (await _db.Stores.AsPlatformAdmin().AnyAsync(x => x.TenantId == tenantId, ct))
                return Fail<StoreDto>("store.already_exists", "This tenant already has a store; a tenant owns exactly one store.", 409);
            return await SlugTakenFailureAsync(slug, excludingStoreId: null, ct);
        }
    }

    public async Task<StoreResult<StoreDto>> GetCurrentStoreAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<StoreDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        return row is null
            ? Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404)
            : StoreResult<StoreDto>.Success(ToDto(row));
    }

    public async Task<StoreResult<StoreDto>> GetStoreAsync(Guid storeId, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.View, fresh: false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<StoreDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        // The tenant query filter scopes this read: another tenant's store is
        // indistinguishable from a missing one (store.not_found either way).
        var row = await _db.Stores.FirstOrDefaultAsync(x => x.Id == storeId, ct);
        return row is null
            ? Fail<StoreDto>("store.not_found", "Store was not found.", 404)
            : StoreResult<StoreDto>.Success(ToDto(row));
    }

    public async Task<StoreResult<StoreDto>> UpdateProfileAsync(UpdateStoreProfileRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "Store profile details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateProfile call ran: UpdateStoreProfileRequestValidator delegates
        // to that same lifted helper, so the checks and messages are unchanged.
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;
        if (request.ExpectedConcurrencyStamp is { } expectedStamp && expectedStamp != row.ConcurrencyStamp)
            return ConcurrencyConflict<StoreDto>();
        if (await FirstValidationErrorAsync(_updateProfileValidator, request, ct) is { } error)
            return Fail<StoreDto>("store.validation", error);
        if (row.Status == StoreStatus.Active
            && CleanText(request.Phone) is null
            && StoreWhatsAppNumber.Normalize(request.WhatsAppNumber) is null)
            return Fail<StoreDto>("store.incomplete", "An open shop must keep a phone or WhatsApp number customers can reach. Suspend the shop first if you need to remove it.", 409);
        // Business type is optional (owner ruling 2026-12-13, superseding
        // STR-FR-001's activation requirement): it may be set, changed or
        // cleared in any lifecycle state, and never gates activation or
        // reactivation. When supplied it must still be a defined enum value
        // (ValidateProfile). The column/enum/public-profile field stay.

        row.Name = CleanText(request.Name)!;
        row.DescriptionShort = CleanText(request.DescriptionShort);
        row.DescriptionFull = CleanText(request.DescriptionFull);
        row.Phone = CleanText(request.Phone);
        // Stored canonical (+92…), never as typed: the wa.me composer
        // accepts only '+' + digits, so a spaced/local spelling saved
        // verbatim silently broke the customer handoff (audit S7).
        // Blank normalizes to null — the number is cleared.
        row.WhatsAppNumber = StoreWhatsAppNumber.Normalize(request.WhatsAppNumber);
        row.Email = CleanText(request.Email);
        row.WebsiteUrl = CleanText(request.WebsiteUrl);
        // Phase 1 identity/announcement (ungated; validated in
        // ValidateProfile). A NEWLY-set auto-off instant already past
        // while the message is switched on would save a message
        // customers never see — refuse plainly instead of storing
        // that fiction. But an announcement that simply expired
        // (same stored instant, already switched on) must not trap
        // every unrelated profile edit behind that refusal: resending
        // it unchanged passes, and the public projection already
        // hides it. Switching a stopped message back on with its old
        // past date is still refused (that is a new fiction).
        if (request.AnnouncementEnabled && request.AnnouncementEndsAtUtc is { } endsAt
            && endsAt.ToUniversalTime() <= UtcNow
            && (row.AnnouncementEndsAtUtc != endsAt.ToUniversalTime()
                || !row.AnnouncementEnabled))
            return Fail<StoreDto>("store.validation",
                "The message stop date is already past. Choose a future date, or switch the message off.");
        row.FacebookUrl = CleanText(request.FacebookUrl);
        row.InstagramUrl = CleanText(request.InstagramUrl);
        row.TiktokUrl = CleanText(request.TiktokUrl);
        row.YoutubeUrl = CleanText(request.YoutubeUrl);
        row.AnnouncementText = CleanText(request.AnnouncementText);
        row.AnnouncementEnabled = request.AnnouncementEnabled;
        row.AnnouncementEndsAtUtc = request.AnnouncementEndsAtUtc?.ToUniversalTime();
        row.DefaultCurrency = NormalizeCurrency(request.DefaultCurrency);
        row.DefaultLocale = NormalizeLocale(request.DefaultLocale);
        row.BusinessType = request.BusinessType;
        row.IsPublic = request.IsPublic;
        Touch(row);
        StageAudit(row, "store.profile_updated", null);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreDto>.Success(ToDto(row));
    }

    public async Task<StoreResult<StoreDto>> UpdateBrandingAsync(UpdateStoreBrandingRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "Store branding details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        // Shape validation (FluentValidation Stage 4): UpdateStoreBrandingRequestValidator
        // lifts the former inline IsAbsoluteHttpUrl checks verbatim.
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;
        if (await FirstValidationErrorAsync(_updateBrandingValidator, request, ct) is { } brandingError)
            return Fail<StoreDto>("store.validation", brandingError);
        // Phase 0 media ownership: a NEW logo/cover must be this
        // tenant's own uploaded media. External https URLs and another
        // tenant's (or a menu/proof-shaped) media are refused; the
        // value already stored, resent unchanged, is grandfathered so
        // a legacy external logo never traps the owner out of saving
        // (it can be kept or replaced by an upload, never adopted anew).
        if (!IsOwnedBrandingValue(request.LogoUrl, row.LogoUrl, tenantId)
            || !IsOwnedBrandingValue(request.CoverUrl, row.CoverUrl, tenantId))
            return Fail<StoreDto>("store.validation",
                "Logo and cover must be pictures uploaded to your own shop. Please upload the picture instead of pasting a link.");
        // Assign/delete race lock: check + save below are one act
        // against the media delete scan (same per-tenant lock).
        await using var mediaLock = _mediaVerifier is null
            ? null
            : await _mediaVerifier.AcquireMediaAssignmentLockAsync(tenantId, ct);
        // Media lifecycle: a NEW logo/cover must be a real stored
        // public picture (existence + purpose), not merely a
        // well-shaped own-scope URL naming a deleted file or a
        // payment proof. Unchanged values stay grandfathered.
        if (_mediaVerifier is not null
            && ((CleanText(request.LogoUrl) is { } newLogo
                    && newLogo != CleanText(row.LogoUrl)
                    && newLogo.StartsWith("/media/files/", StringComparison.Ordinal)
                    && !await _mediaVerifier.IsStoredMediaAsync(tenantId, newLogo,
                        new[] { "store-logo", "store-cover", "menu-item" }, ct))
                || (CleanText(request.CoverUrl) is { } newCover
                    && newCover != CleanText(row.CoverUrl)
                    && newCover.StartsWith("/media/files/", StringComparison.Ordinal)
                    && !await _mediaVerifier.IsStoredMediaAsync(tenantId, newCover,
                        new[] { "store-logo", "store-cover", "menu-item" }, ct))))
            return Fail<StoreDto>("store.validation",
                "That picture is not in your saved photos. Please upload it or choose it from your saved photos.");

        row.LogoUrl = CleanText(request.LogoUrl);
        row.CoverUrl = CleanText(request.CoverUrl);
        // Cover visibility rides this same immediate, ungated replace
        // as the picture (Phase 0 split-brain fix); null keeps current.
        if (request.ShowCover is { } showCover) row.ShowCover = showCover;
        Touch(row);
        StageAudit(row, "store.branding_updated", null);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreDto>.Success(ToDto(row));
    }

    /// <summary>True when a branding value may be stored: blank
    /// (clearing), the tenant's own uploaded media, or the exact value
    /// already stored (legacy grandfathering — see UpdateBrandingAsync).</summary>
    private static bool IsOwnedBrandingValue(string? requested, string? current, Guid tenantId)
    {
        var clean = CleanText(requested);
        if (clean is null) return true;
        if (string.Equals(clean, CleanText(current), StringComparison.Ordinal)) return true;
        return IsOwnTenantMediaUrl(clean, tenantId);
    }

    /// <summary>The platform media shape AND this tenant's scope:
    /// "/media/files/{tenantId:N}/{guid}.{ext}".</summary>
    internal static bool IsOwnTenantMediaUrl(string value, Guid tenantId)
        => IsPlatformMediaUrl(value)
           && value.StartsWith($"/media/files/{tenantId:N}/", StringComparison.Ordinal);

    // IStoreBrandingMediaReferences (Phase 0): the host media delete
    // path clears a live logo/cover reference in the same act, so a
    // deleted picture never dangles on the storefront. Explicit
    // tenant, AsPlatformAdmin like the other trusted seams (the media
    // endpoint already proved own-tenant scope + permission).
    public async Task<bool> IsBrandingMediaReferencedAsync(Guid tenantId, string mediaUrl, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        return await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && (x.LogoUrl == mediaUrl || x.CoverUrl == mediaUrl), ct);
    }

    public async Task<IReadOnlyList<MediaReference>> ListBrandingMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null) return Array.Empty<MediaReference>();
        var references = new List<MediaReference>();
        if (!string.IsNullOrWhiteSpace(row.LogoUrl))
            references.Add(new MediaReference(row.LogoUrl, "Shop logo"));
        if (!string.IsNullOrWhiteSpace(row.CoverUrl))
            references.Add(new MediaReference(row.CoverUrl, "Cover picture"));
        return references;
    }

    // Media lifecycle Phase A: display-name prefix facts (slug/name)
    // for the host generator. Same trusted-seam discipline as the
    // reference reads above: explicit tenant, system RLS scope.
    public async Task<MediaNamingFacts?> GetMediaNamingFactsAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new { x.Slug, x.Name })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new MediaNamingFacts(row.Slug, row.Name);
    }

    // Media lifecycle Phase D: tenant/store names for the platform
    // media-health table. Names only; the caller is the platform
    // operations surface behind its platform permission.
    public async Task<IReadOnlyList<MediaTenantStore>> ListMediaTenantStoresAsync(
        CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var rows = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Select(x => new { x.TenantId, x.Name })
            .ToListAsync(ct);
        return rows.Select(x => new MediaTenantStore(x.TenantId, x.Name)).ToArray();
    }

    public async Task<bool> ClearBrandingMediaReferenceAsync(Guid tenantId, string mediaUrl, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var row = await _db.Stores.AsPlatformAdmin()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null || (row.LogoUrl != mediaUrl && row.CoverUrl != mediaUrl)) return false;
        if (row.LogoUrl == mediaUrl) row.LogoUrl = null;
        if (row.CoverUrl == mediaUrl) row.CoverUrl = null;
        Touch(row);
        StageAudit(row, "store.branding_updated", "Logo/cover picture was deleted; its shop reference was cleared.");
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<StoreResult<StoreDto>> ChangeSlugAsync(ChangeStoreSlugRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "A new slug is required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;

        // Shape validation (FluentValidation Stage 4): ChangeStoreSlugRequestValidator
        // lifts the former NormalizeSlug shape check; its failure keeps this
        // operation's dedicated store.slug_invalid code and message. The reserved
        // check keeps its own dedicated code and stays here.
        if (await FirstValidationErrorAsync(_changeSlugValidator, request, ct) is { } slugError)
            return Fail<StoreDto>("store.slug_invalid", slugError);
        var slug = NormalizeSlug(request.Slug)!;
        if (ReservedSlugs.Contains(slug)) return Fail<StoreDto>("store.slug_reserved", "That slug is reserved for the platform and cannot be used for a store.");
        if (slug == row.Slug) return StoreResult<StoreDto>.Success(ToDto(row)); // no change requested
        if (await SlugTakenAsync(slug, row.Id, ct))
            return await SlugTakenFailureAsync(slug, row.Id, ct);

        var oldSlug = row.Slug;
        // Changing back to one of the store's own previous slugs consumes that alias:
        // it is the live slug again, not a redirect.
        var ownAlias = await _db.SlugAliases.FirstOrDefaultAsync(x => x.StoreId == row.Id && x.OldSlug == slug, ct);
        if (ownAlias is not null) _db.SlugAliases.Remove(ownAlias);
        // The outgoing slug becomes a permanent alias so links and printed QR codes
        // issued under it keep resolving (resolution itself is the ST-09 surface).
        if (!await _db.SlugAliases.AnyAsync(x => x.OldSlug == oldSlug, ct))
            _db.SlugAliases.Add(new StoreSlugAlias { Id = Guid.NewGuid(), StoreId = row.Id, OldSlug = oldSlug, CreatedAtUtc = UtcNow });
        row.Slug = slug;
        Touch(row);
        StageAudit(row, "store.slug_changed", $"Slug changed from '{oldSlug}' to '{slug}'.");
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return await SlugTakenFailureAsync(slug, row.Id, ct);
        }
        return StoreResult<StoreDto>.Success(ToDto(row));
    }

    public Task<StoreResult<StoreDto>> ActivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(request, new[] { StoreStatus.Draft }, StoreStatus.Active, "store.activated", requireCompleteness: true, ct);

    public Task<StoreResult<StoreDto>> SuspendAsync(ChangeStoreStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(request, new[] { StoreStatus.Active }, StoreStatus.Suspended, "store.suspended", requireCompleteness: false, ct);

    public Task<StoreResult<StoreDto>> ReactivateAsync(ChangeStoreStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(request, new[] { StoreStatus.Suspended }, StoreStatus.Active, "store.reactivated", requireCompleteness: true, ct);

    public Task<StoreResult<StoreDto>> CloseAsync(ChangeStoreStatusRequest request, CancellationToken ct = default)
        => ChangeStatusAsync(request, new[] { StoreStatus.Draft, StoreStatus.Active, StoreStatus.Suspended }, StoreStatus.Closed, "store.closed", requireCompleteness: false, ct);

    private async Task<StoreResult<StoreDto>> ChangeStatusAsync(ChangeStoreStatusRequest? request,
        StoreStatus[] allowedFrom, StoreStatus target, string operation, bool requireCompleteness, CancellationToken ct)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        // Shape validation (FluentValidation Stage 4): ChangeStoreStatusRequestValidator
        // is deliberately rule-free (the reason is truncated by CleanReason, never
        // rejected), so this execution point can never fail today; it exists so the
        // funnel validates through the same service-boundary point as every operation.
        if (await FirstValidationErrorAsync(_changeStoreStatusValidator, request ?? new ChangeStoreStatusRequest(), ct) is { } statusValidation)
            return Fail<StoreDto>("store.validation", statusValidation);
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        if (!allowedFrom.Contains(row.Status))
            return Fail<StoreDto>("store.invalid_transition",
                $"A {row.Status} store cannot become {target}; the transition is not part of the store lifecycle.", 409);
        // Activation gate (completeness-before-public, owner directive
        // 2026-12-10): a store may sit in Draft incomplete, but it may not go
        // Active — activation IS publishing, the row is created IsPublic —
        // until it is complete: a public contact (StoreService.Completeness).
        // Business type is NOT part of completeness (owner ruling 2026-12-13).
        // The gate guards EVERY entry into Active, first activation and
        // reactivation alike: "it was Active before" is not proof it is still
        // complete.
        if (requireCompleteness && await StoreMissingAsync(row, ct) is { Count: > 0 } missing)
            return Fail<StoreDto>("store.incomplete", IncompleteMessage("Your shop", missing), 409);

        var fromStatus = row.Status;
        row.Status = target;
        Touch(row);
        // A-02 lifecycle hook (D-134): Close kills the store's printed
        // codes in the SAME save — the live store-scope QR and every live
        // branch-scope QR are revoked with reason "store_closed", one
        // staged audit row per QR under this single store.closed
        // operation. Suspend does NOT revoke (suspension is reversible;
        // the resolver gate darkens the codes while the store is not
        // Active, and reactivation must not force a reprint).
        if (target == StoreStatus.Closed)
            await RevokeLiveStoreQrsOnStoreCloseAsync(row, ct);
        StageAudit(row, operation, request?.Reason);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Store {StoreId} of tenant {TenantId} changed status from {FromStatus} to {ToStatus}.",
            row.Id, tenantId, fromStatus, target);
        return StoreResult<StoreDto>.Success(ToDto(row));
    }

    // Audit C-A04: denied/suspended answers an honest 403, never empty-200.
    public async Task<StoreResult<StorePage<StoreAuditDto>>> ListAuditAsync(int page, int pageSize, CancellationToken ct = default)
    {
        var (normalizedPage, normalizedSize) = NormalizePage(page, pageSize);
        if (await GuardTenantAsync<StorePage<StoreAuditDto>>(StorePermissionNames.View, fresh: false, ct) is { } denied)
            return denied;
        if (await GuardTenantOnlyAsync<StorePage<StoreAuditDto>>(StorePermissionNames.View, ct) is { } tenantOnly)
            return tenantOnly;
        if (CurrentTenantId is not { } tenantId)
            return Fail<StorePage<StoreAuditDto>>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StorePage<StoreAuditDto>>(tenantId, ct) is { } suspended)
            return suspended;
        var query = _db.AuditLogs.AsNoTracking().OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id);
        var total = await query.CountAsync(ct);
        var rows = await query.Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        return StoreResult<StorePage<StoreAuditDto>>.Success(new StorePage<StoreAuditDto>(
            rows.Select(x => new StoreAuditDto(x.Id, x.TenantId, x.Operation, x.EntityType, x.EntityId, x.ActorId, x.Reason, x.OccurredAtUtc)).ToArray(),
            normalizedPage, normalizedSize, total));
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private Task<Domain.Store?> CurrentStoreRowAsync(Guid tenantId, CancellationToken ct)
        => _db.Stores.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);

    private static StoreResult<T>? ClosedStoreFreeze<T>(Domain.Store row)
        => row.Status == StoreStatus.Closed
            ? Fail<T>("store.invalid_transition", "The store is Closed; it can no longer be changed.", 409)
            : null;

    /// <summary>
    /// Slug availability in the GLOBAL public namespace: another tenant's live slug and
    /// every retained alias block reuse, so both reads bypass the tenant query filter
    /// by design (the same shape as Subscription's global payment-reference check).
    /// The store's own current slug and own aliases never block the store itself.
    /// </summary>
    private async Task<bool> SlugTakenAsync(string slug, Guid? excludingStoreId, CancellationToken ct)
    {
        var excludeId = excludingStoreId ?? Guid.Empty;
        if (await _db.Stores.AsPlatformAdmin().AnyAsync(x => x.Slug == slug && x.Id != excludeId, ct)) return true;
        var alias = await _db.SlugAliases.AsNoTracking().FirstOrDefaultAsync(x => x.OldSlug == slug, ct);
        return alias is not null && alias.StoreId != excludeId;
    }

    private void Touch(Domain.Store row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void StageAudit(Domain.Store row, string operation, string? reason)
    {
        _db.AuditLogs.Add(new StoreAuditLog
        {
            Id = Guid.NewGuid(), TenantId = row.TenantId, StoreId = row.Id, BranchId = null,
            Operation = operation, EntityType = "store", EntityId = row.Id.ToString("N"),
            ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private static StoreDto ToDto(Domain.Store row) => new(row.Id, row.TenantId, row.Name, row.Slug,
        row.DescriptionShort, row.DescriptionFull, row.LogoUrl, row.CoverUrl, row.Phone, row.WhatsAppNumber,
        row.Email, row.WebsiteUrl, row.DefaultCurrency, row.DefaultLocale, row.IsPublic, row.Status,
        row.CreatedAtUtc, row.UpdatedAtUtc, row.BusinessType, row.TaxRatePercent,
        row.DiscountApprovalThresholdPercent, row.ServiceChargeRatePercent,
        row.Latitude, row.Longitude, row.ConcurrencyStamp,
        row.FacebookUrl, row.InstagramUrl, row.TiktokUrl, row.YoutubeUrl,
        row.AnnouncementText, row.AnnouncementEnabled, row.AnnouncementEndsAtUtc,
        row.ShowCover);

    /// <summary>
    /// The D-100 money rule (reject, never round) for Store's own money
    /// columns, mirroring OrdersMoney/Catalog's per-module copies: a value
    /// is valid iff it lies in [0, 9,999,999,999,999,999.99] and carries at
    /// most two decimal places. Store previously held no money column, so
    /// this copy arrives with the first one (the delivery fee, D-118).
    /// </summary>
    internal static string? ValidateStoreMoney(decimal value, string fieldLabel)
    {
        if (value < 0 || value > 9_999_999_999_999_999.99m)
            return $"The {fieldLabel} must be between zero and the supported maximum.";
        if (decimal.Round(value, 2) != value)
            return $"The {fieldLabel} must have at most two decimal places.";
        return null;
    }

    // Internal (not private) since FluentValidation Stage 4: UpdateStoreProfileRequestValidator
    // delegates to this lifted helper verbatim, so the validator and the former
    // inline check can never diverge.
    internal static string? ValidateProfile(UpdateStoreProfileRequest request)
    {
        var name = CleanText(request.Name);
        if (name is null || name.Length > 160) return "A store name of at most 160 characters is required.";
        if (CleanText(request.DescriptionShort) is { Length: > 300 }) return "The short description must be at most 300 characters.";
        if (CleanText(request.DescriptionFull) is { Length: > 2000 }) return "The full description must be at most 2000 characters.";
        if (!IsPlausibleContactNumber(request.Phone)) return "The contact phone number is not a plausible phone number.";
        // WhatsApp is stricter than the display phone (public-ordering
        // program, audit S7): it is the wa.me handoff recipient, so a
        // supplied number must be a Pakistani mobile the save path can
        // normalize to +92… (StoreWhatsAppNumber). Blank stays valid —
        // no WhatsApp number is a configuration choice, not an error.
        if (!string.IsNullOrWhiteSpace(request.WhatsAppNumber)
            && StoreWhatsAppNumber.Normalize(request.WhatsAppNumber) is null)
            return "The WhatsApp number must be a valid Pakistani mobile number (for example 0300 1234567).";
        if (!IsPlausibleEmail(request.Email)) return "The public email address is not a valid email address.";
        // Business type is optional, but a supplied value must be a defined
        // member of the controlled vocabulary (never an arbitrary cast).
        if (request.BusinessType is { } businessType && !Enum.IsDefined(businessType))
            return "The business type is not recognized.";
        if (!IsAbsoluteHttpUrl(request.WebsiteUrl)) return "The website must be an absolute https URL.";
        if (StoreSocialLinkRules.Validate(request.FacebookUrl, request.InstagramUrl,
                request.TiktokUrl, request.YoutubeUrl) is { } socialError)
            return socialError;
        if (StoreAnnouncementRules.Validate(request.AnnouncementText, request.AnnouncementEnabled) is { } announcementError)
            return announcementError;
        var currency = NormalizeCurrency(request.DefaultCurrency);
        if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z')) return "The default currency must be a three-letter currency code.";
        // STR-FR-032 (elevated to MVP-mandatory by the standards addendum A3): both
        // values render on public surfaces, so they are validated against the
        // platform's supported sets, not merely shaped — a value like a plausible
        // but unsupported currency must not reach a public page. The sets are the
        // extension point: a currency joins when a plan first sells in it, a locale
        // when its UI translation ships.
        if (!CoreKit.Shared.Currencies.IsSupported(currency)) return "The default currency is not supported by the platform yet.";
        if (CleanText(request.DefaultLocale) is { } locale && !SupportedLocales.Contains(locale))
            return "The default locale is not supported by the platform yet.";
        return null;
    }


    private static readonly HashSet<string> SupportedLocales = new(StringComparer.OrdinalIgnoreCase) { "en-PK" };

    /// <summary>Canonicalizes a requested locale to the supported set's casing;
    /// blank means the platform default. Callers validate first (ValidateProfile),
    /// so an unsupported value never reaches this assignment.</summary>
    private static string NormalizeLocale(string? locale)
    {
        var clean = CleanText(locale);
        if (clean is null) return "en-PK";
        return SupportedLocales.FirstOrDefault(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase)) ?? clean;
    }

    // Contact numbers are public display data, not identifiers: format is checked for
    // plausibility only, and NO uniqueness applies anywhere (owner's contact-number
    // model) — the same number may legitimately appear on many stores and branches.
    private static bool IsPlausibleContactNumber(string? value)
    {
        var clean = CleanText(value);
        if (clean is null) return true;
        if (clean.Length > 32) return false;
        var digits = 0;
        foreach (var ch in clean)
        {
            if (char.IsDigit(ch)) digits++;
            else if (ch is not ('+' or ' ' or '-' or '(' or ')')) return false;
        }
        return digits is >= 7 and <= 15;
    }

    private static bool IsPlausibleEmail(string? value)
    {
        var clean = CleanText(value);
        if (clean is null) return true;
        if (clean.Length > 256) return false;
        var at = clean.IndexOf('@');
        return at > 0 && at == clean.LastIndexOf('@') && at < clean.Length - 1 && !clean.Contains(' ');
    }

    // Internal since FluentValidation Stage 4: the profile validator calls it verbatim.
    // Website URLs stay absolute-https only (a public link the storefront
    // renders); the message now says so instead of promising http.
    internal static bool IsAbsoluteHttpUrl(string? value)
    {
        var clean = CleanText(value);
        if (clean is null) return true;
        return clean.Length <= 500
            && Uri.TryCreate(clean, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && !string.IsNullOrEmpty(uri.Host);
    }

    /// <summary>
    /// A branding image reference SHAPE (D-146B): either an absolute https URL
    /// (legacy externally hosted logo/cover — ownership/grandfathering is
    /// enforced in UpdateBrandingAsync, Phase 0) or one of THIS platform's own uploaded
    /// media URLs — the relative "/media/files/{tenantScope}/{guid}.{ext}"
    /// shape POST /media/upload returns (D-137). Before this, the upload
    /// result could never be saved as branding: the validator demanded
    /// absolute https, so on any http/dev origin the primary upload path
    /// always failed store.validation. The relative form is matched
    /// STRICTLY to the upload shape (32-hex scope, GUID file name, raster
    /// extension — no PDF, no query/fragment, no traversal, no other
    /// same-origin path), so accepting it opens no new surface: it names
    /// exactly the files the anonymous media route already serves. Other
    /// schemes (http, data:, javascript:), protocol-relative URLs and
    /// arbitrary relative paths stay refused.
    /// </summary>
    internal static bool IsAcceptableBrandingUrl(string? value)
    {
        var clean = CleanText(value);
        if (clean is null) return true;
        if (clean.Length > 500) return false;
        if (IsPlatformMediaUrl(clean)) return true;
        return Uri.TryCreate(clean, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && !string.IsNullOrEmpty(uri.Host);
    }

    private static bool IsPlatformMediaUrl(string value)
    {
        const string prefix = "/media/files/";
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = value[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return false;
        var scope = rest[..slash];
        var fileName = rest[(slash + 1)..];
        if (scope.Length != 32 || !scope.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return false;
        var dot = fileName.LastIndexOf('.');
        if (dot <= 0) return false;
        if (fileName[dot..] is not (".jpg" or ".png" or ".webp")) return false;
        return Guid.TryParseExact(fileName[..dot], "N", out _);
    }

    /// <summary>
    /// Slug normalization (single source for create, rename and lookup): lowercase,
    /// every run of non [a-z0-9] characters collapses to one hyphen, hyphens trimmed
    /// from the ends; the result must be 3–80 characters or the slug is invalid (a name
    /// with no Latin letters or digits at all produces no slug — the caller supplies
    /// an explicit one). Reserved platform words are rejected by the callers.
    /// </summary>
    internal static string? NormalizeSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var lowered = raw.Trim().ToLowerInvariant();
        var builder = new StringBuilder(lowered.Length);
        var lastWasDash = false;
        foreach (var ch in lowered)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                builder.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && builder.Length > 0)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }
        var slug = builder.ToString().TrimEnd('-');
        return slug.Length is >= 3 and <= 80 ? slug : null;
    }

    /// <summary>OB-11 derivation for a name the owner did NOT type a slug/code
    /// for: same normalization as <see cref="NormalizeSlug"/> but never
    /// failing — over-long results truncate to 80 at a hyphen boundary (a
    /// single over-long word hard-truncates), a result under 3 characters
    /// (short or non-Latin-only name) falls back to <paramref name="fallback"/>
    /// (keeping any usable fragment as a suffix, e.g. "ab" → "shop-ab"), and a
    /// reserved derived word is suffixed ("admin" → "admin-shop") instead of
    /// refused. Explicit slugs/codes never pass through here.</summary>
    internal static string DeriveSlug(string? name, string fallback)
    {
        var raw = NormalizeSlugUnbounded(name);
        string derived;
        if (raw is null || raw.Length < 3)
            derived = raw is null ? fallback : $"{fallback}-{raw}";
        else
            derived = TruncateSlug(raw, 80);
        if (ReservedSlugs.Contains(derived))
            derived = TruncateSlug($"{derived}-{fallback}", 80);
        return derived;
    }

    private static string? NormalizeSlugUnbounded(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var lowered = raw.Trim().ToLowerInvariant();
        var builder = new StringBuilder(lowered.Length);
        var lastWasDash = false;
        foreach (var ch in lowered)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                builder.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && builder.Length > 0)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }
        var slug = builder.ToString().TrimEnd('-');
        return slug.Length == 0 ? null : slug;
    }

    /// <summary>Truncates to at most <paramref name="maxLength"/> characters,
    /// preferring the last hyphen boundary inside the limit so no word is
    /// cut in half when a boundary exists.</summary>
    internal static string TruncateSlug(string slug, int maxLength)
    {
        if (slug.Length <= maxLength) return slug;
        var cut = slug[..maxLength];
        var boundary = cut.LastIndexOf('-');
        return (boundary >= 3 ? cut[..boundary] : cut).TrimEnd('-');
    }

    /// <summary>OB-11: the slug_taken refusal names a suggested available
    /// slug (base-2, base-3, … checked against live slugs AND aliases) so
    /// the owner can accept it in one tap instead of guessing.</summary>
    private async Task<StoreResult<StoreDto>> SlugTakenFailureAsync(
        string slug, Guid? excludingStoreId, CancellationToken ct)
    {
        for (var n = 2; n <= 999; n++)
        {
            var suffix = $"-{n}";
            var candidate = TruncateSlug(slug, 80 - suffix.Length) + suffix;
            if (ReservedSlugs.Contains(candidate)) continue;
            if (!await SlugTakenAsync(candidate, excludingStoreId, ct))
                return Fail<StoreDto>("store.slug_taken",
                    $"That slug is already in use by another store. Try '{candidate}'.", 409);
        }
        return Fail<StoreDto>("store.slug_taken",
            "That slug is already in use by another store.", 409);
    }

    // One reserved set for create/rename/derive/branch-code/resolution/
    // serving (StoreSlugRules, 2027-01-02 clean-address rule).
    private static readonly IReadOnlySet<string> ReservedSlugs = StoreSlugRules.Reserved;

    // Q-16 (L10-10): one supported-currency registry (CoreKit.Shared).
    private static string NormalizeCurrency(string? currency)
        => CoreKit.Shared.Currencies.Normalize(currency);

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
