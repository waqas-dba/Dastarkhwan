using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Validation;
using CoreKit.Shared;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Orders.Services;

/// <summary>
/// The Orders service (design §10): one implementation behind the tenant plane
/// (IOrderService) and the public plane (IOrderPublicService). Composition rules
/// enforced here, in order, for every placement:
///   1. tenant/store/branch resolved server-side (trusted context on the staff
///      plane; Store's public lookup on the public plane — identical failures,
///      no oracle);
///   2. branch channel eligibility composed through Store (entitled ∧
///      configured ∧ open) — order ACCEPTANCE is Orders' own enforcement;
///   3. pricing ONLY through Catalog's ICatalogOrderValidator against the
///      published snapshot; display names snapshotted from the Guid-bearing
///      published-menu read (design §11 option (a));
///   4. totals composed in ONE place (D-118): Total = (validator subtotal −
///      discount) + tax on the discounted base + the branch delivery fee
///      (Delivery orders only), with fee/tax read through Store's
///      IBranchOrderingSettingsReader and snapshotted — never client-supplied;
///   5. idempotency and numbering exactly per design §14.
/// Cross-module data is consumed only through contracts — never another
/// module's DbContext.
/// </summary>
public sealed partial class OrderService : IOrderService, IOrderPublicService, ITableSessionService
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly OrdersDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IOrdersPermissionChecker _permissions;
    private readonly IOrdersTenantStatusChecker _tenantStatus;
    private readonly IStoreResolver _stores;
    private readonly IBranchResolver _branches;
    private readonly IStoreAvailability _availability;
    private readonly IStorePublicLookup _publicLookup;
    private readonly ICatalogOrderValidator _validator;
    private readonly ICatalogPublicOrderResolver _publicResolver;
    private readonly ICatalogPublishedMenuReader _menuReader;
    private readonly IBranchOrderingSettingsReader _orderingSettings;
    private readonly IStorePublishedOrderingTermsReader _orderingTerms;
    private readonly IOrdersStaffMembershipChecker _membership;
    private readonly ITableContextResolver _tableContexts;
    private readonly IValidator<CreateStaffOrderRequest> _createStaffOrderValidator;
    private readonly IValidator<PublicOrderRequest> _publicOrderValidator;
    private readonly IValidator<CreateSessionOrderRequest> _sessionOrderValidator;
    private readonly IValidator<PublicDineInOrderRequest> _publicDineInValidator;
    private readonly IValidator<OpenTableSessionRequest> _openSessionValidator;
    private readonly IValidator<CancelTableSessionRequest> _cancelSessionValidator;
    private readonly IValidator<OrderTransitionRequest> _transitionValidator;
    private readonly IValidator<AdvanceFulfillmentRequest> _advanceFulfillmentValidator;
    private readonly IValidator<RecordOrderPaymentRequest> _recordPaymentValidator;
    private readonly IValidator<RefundOrderPaymentRequest> _refundPaymentValidator;
    private readonly IValidator<UpdateCustomerRequest> _updateCustomerValidator;
    private readonly IValidator<SaveCustomerAddressRequest> _saveAddressValidator;
    private readonly IValidator<PublicOrderCancelRequest> _publicCancelValidator;
    private readonly IValidator<EraseTenantCustomerDataRequest> _eraseDataValidator;
    private readonly OrdersOptions _options;
    private readonly IRlsSystemScope? _rls;
    private readonly IUserContactReader? _contacts;
    private readonly IBranchTableResolver? _tableNames;
    private readonly IDeliveryService? _delivery;
    private readonly IOrderCodLifecyclePort? _cod;
    private readonly IOrderCompletionNotifier? _completionNotifier;
    private readonly IOrderRefundNotifier? _refundNotifier;
    private readonly ILogger<OrderService>? _logger;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly AnonymousOrderAntiSpamGuard _antiSpam;

    // D-115 (N-26): every cross-module port is REQUIRED. They were optional
    // nullable parameters, so a composition that forgot one still booted and
    // only failed at runtime (a 409 channel_not_eligible on every placement,
    // or fail-closed 403s) — the host registers all of them (Store/Catalog
    // resolvers first-class, the permission/tenant-status bridges via
    // Integration), so requiring them costs nothing and fails fast at
    // construction, the standard DI posture.
    public OrderService(OrdersDbContext db, ICurrentTenant tenant, IHttpContextAccessor http, TimeProvider time,
        IOrdersPermissionChecker permissions, IOrdersTenantStatusChecker tenantStatus,
        IStoreResolver stores, IBranchResolver branches,
        IStoreAvailability availability, IStorePublicLookup publicLookup,
        ICatalogOrderValidator validator, ICatalogPublishedMenuReader menuReader,
        IBranchOrderingSettingsReader orderingSettings,
        IStorePublishedOrderingTermsReader orderingTerms,
        IOrdersStaffMembershipChecker membership,
        ITableContextResolver tableContexts,
        ICatalogPublicOrderResolver publicResolver,
        // Request-shape validators (FluentValidation Stage 4): optional
        // trailing parameters, appended after the D-115 required ports so
        // hand-built instances (tools, tests) keep working with the module's
        // own validators; production composition supplies the registered
        // instances (AddOrders).
        IValidator<CreateStaffOrderRequest>? createStaffOrderValidator = null,
        IValidator<PublicOrderRequest>? publicOrderValidator = null,
        IValidator<CreateSessionOrderRequest>? sessionOrderValidator = null,
        IValidator<PublicDineInOrderRequest>? publicDineInValidator = null,
        IValidator<OpenTableSessionRequest>? openSessionValidator = null,
        IValidator<CancelTableSessionRequest>? cancelSessionValidator = null,
        IValidator<OrderTransitionRequest>? transitionValidator = null,
        IValidator<AdvanceFulfillmentRequest>? advanceFulfillmentValidator = null,
        IValidator<RecordOrderPaymentRequest>? recordPaymentValidator = null,
        IValidator<RefundOrderPaymentRequest>? refundPaymentValidator = null,
        IValidator<UpdateCustomerRequest>? updateCustomerValidator = null,
        IValidator<SaveCustomerAddressRequest>? saveAddressValidator = null,
        IValidator<PublicOrderCancelRequest>? publicCancelValidator = null,
        IValidator<EraseTenantCustomerDataRequest>? eraseDataValidator = null,
        OrdersOptions? options = null,
        // B1: the RLS system scope for the anonymous public plane. Optional
        // by design for partial compositions (the IRlsSystemScope
        // contract's documented pattern); AddAccessRls registers it
        // unconditionally — the CatalogResolver / StoreResolver posture,
        // now on the Orders public entry points too.
        IRlsSystemScope? rls = null,
        // B7: Identity's contact reader, for staff-activity display names.
        // Optional trailing port (the validators' posture): absent, names
        // answer null and every count is unchanged — a name is enrichment,
        // never a gate on the report.
        IUserContactReader? contacts = null,
        // Public-ordering program: Store's branch-table name read, for
        // the dine-in table name on the public receipt (the WhatsApp
        // handoff's trusted table context). Optional trailing port
        // (the contacts posture): absent, TableName answers null and
        // the composed message is the pre-existing fulfilment-only
        // shape — enrichment, never a gate. Production composition
        // registers it in AddStore.
        IBranchTableResolver? tableNames = null,
        // Delivery extraction: the Delivery module service (quote, job
        // creation, fulfilment composition). Optional trailing port;
        // absent, delivery placement/completion fail closed.
        IDeliveryService? delivery = null,
        // D-149: Payments COD lifecycle (ensure/cancel/collected fact).
        // Optional trailing port; absent, COD ensure is skipped and the
        // completion guard falls back to the order's own payment state.
        IOrderCodLifecyclePort? cod = null,
        ILogger<OrderService>? logger = null,
        IBranchAccessGuard? branchGuard = null,
        // BILL-04: post-commit commission accrual notification
        // (Integration adapter over Subscription). Optional trailing
        // port; absent, completion stands and Subscription's
        // reconciliation sweep over completion history still accrues.
        IOrderCompletionNotifier? completionNotifier = null,
        // BILL-05: post-commit commission refund-reversal
        // notification (Integration adapter over Subscription),
        // all order types. Optional trailing port; absent, the
        // refund stands and Subscription's sweep over refund
        // payment rows still posts the reversal.
        IOrderRefundNotifier? refundNotifier = null,
        // S-02: layered anonymous anti-spam. Production composition
        // (AddOrders) supplies the SINGLETON guard so counters outlive one
        // request; the default keeps hand-built instances (tests, tools)
        // guarded within their own lifetime.
        AnonymousOrderAntiSpamGuard? antiSpam = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _tenant = tenant ?? throw new ArgumentNullException(nameof(tenant));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _permissions = permissions ?? throw new ArgumentNullException(nameof(permissions));
        _tenantStatus = tenantStatus ?? throw new ArgumentNullException(nameof(tenantStatus));
        _stores = stores ?? throw new ArgumentNullException(nameof(stores));
        _branches = branches ?? throw new ArgumentNullException(nameof(branches));
        _availability = availability ?? throw new ArgumentNullException(nameof(availability));
        _publicLookup = publicLookup ?? throw new ArgumentNullException(nameof(publicLookup));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _menuReader = menuReader ?? throw new ArgumentNullException(nameof(menuReader));
        _orderingSettings = orderingSettings ?? throw new ArgumentNullException(nameof(orderingSettings));
        _orderingTerms = orderingTerms ?? throw new ArgumentNullException(nameof(orderingTerms));
        _membership = membership ?? throw new ArgumentNullException(nameof(membership));
        _tableContexts = tableContexts ?? throw new ArgumentNullException(nameof(tableContexts));
        _publicResolver = publicResolver ?? throw new ArgumentNullException(nameof(publicResolver));
        _createStaffOrderValidator = createStaffOrderValidator ?? new CreateStaffOrderRequestValidator();
        _publicOrderValidator = publicOrderValidator ?? new PublicOrderRequestValidator();
        _sessionOrderValidator = sessionOrderValidator ?? new CreateSessionOrderRequestValidator();
        _publicDineInValidator = publicDineInValidator ?? new PublicDineInOrderRequestValidator();
        _openSessionValidator = openSessionValidator ?? new OpenTableSessionRequestValidator();
        _cancelSessionValidator = cancelSessionValidator ?? new CancelTableSessionRequestValidator();
        _transitionValidator = transitionValidator ?? new OrderTransitionRequestValidator();
        _advanceFulfillmentValidator = advanceFulfillmentValidator ?? new AdvanceFulfillmentRequestValidator();
        _recordPaymentValidator = recordPaymentValidator ?? new RecordOrderPaymentRequestValidator();
        _refundPaymentValidator = refundPaymentValidator ?? new RefundOrderPaymentRequestValidator();
        _updateCustomerValidator = updateCustomerValidator ?? new UpdateCustomerRequestValidator();
        _saveAddressValidator = saveAddressValidator ?? new SaveCustomerAddressRequestValidator();
        _publicCancelValidator = publicCancelValidator ?? new PublicOrderCancelRequestValidator();
        _eraseDataValidator = eraseDataValidator ?? new EraseTenantCustomerDataRequestValidator();
        _options = options ?? new OrdersOptions();
        _rls = rls;
        _contacts = contacts;
        _tableNames = tableNames;
        _delivery = delivery;
        _cod = cod;
        _logger = logger;
        _branchGuard = branchGuard;
        _completionNotifier = completionNotifier;
        _refundNotifier = refundNotifier;
        _antiSpam = antiSpam ?? new AnonymousOrderAntiSpamGuard();
    }

    /// <summary>M1: delivery-job creation is post-commit enrichment of a
    /// placement that has already succeeded — its failure must never
    /// fail (or appear to fail) the placement. The job heals on the
    /// idempotent replay and on assign/transition load-or-create, and
    /// reads synthesize AwaitingDispatch meanwhile.</summary>
    private async Task EnsureDeliveryJobNonFatalAsync(
        Guid tenantId, Guid orderId, Guid branchId, CancellationToken ct)
    {
        if (_delivery is null) return;
        try { await _delivery.EnsureJobAsync(tenantId, orderId, branchId, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "Delivery job creation failed for order {OrderId} of tenant {TenantId}; " +
                "placement stands, the job heals on replay/assign/transition.",
                orderId, tenantId);
        }
    }

    /// <summary>D-149: COD-row creation is post-commit enrichment of a
    /// delivery placement that has already succeeded — its failure must
    /// never fail the placement. The row heals on the idempotent replay
    /// and on Payments ensure/collect (synthetic Pending meanwhile).</summary>
    private async Task EnsureCodNonFatalAsync(
        Guid tenantId, Guid orderId, Guid branchId, decimal total, string currency, CancellationToken ct)
    {
        if (_cod is null) return;
        try { await _cod.EnsureCodAsync(tenantId, orderId, branchId, total, currency, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "COD record creation failed for order {OrderId} of tenant {TenantId}; " +
                "placement stands, the record heals on replay/ensure/collect.",
                orderId, tenantId);
        }
    }

    /// <summary>ARCH-01: the cancel/reject transition has already committed
    /// when this runs, so BOTH fan-out legs are independently non-fatal —
    /// a Delivery failure must neither 500 a cancel that succeeded nor
    /// skip the COD leg (and vice versa). Each leg heals on its module's
    /// next touch (Delivery load-or-create / COD ensure-cancel).</summary>
    private async Task OnOrderCancelledNonFatalAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        if (_delivery is not null)
        {
            try { await _delivery.OnOrderCancelledAsync(tenantId, orderId, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning(ex,
                    "Delivery cancellation failed for order {OrderId} of tenant {TenantId}; " +
                    "the cancellation stands and the COD leg still runs.",
                    orderId, tenantId);
            }
        }
        if (_cod is null) return;
        try { await _cod.OnOrderCancelledAsync(tenantId, orderId, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "COD cancellation failed for order {OrderId} of tenant {TenantId}.",
                orderId, tenantId);
        }
    }

    /// <summary>L4 F-1: a refund has already committed when this runs, so
    /// reopening the COD lifecycle is non-fatal here — Payments also
    /// reconciles a refunded Collected row against order facts on its
    /// gate/collect/ensure paths, so a missed hook can never leave the
    /// Delivered/Complete gates passing unpaid.</summary>
    private async Task OnOrderRefundedNonFatalAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        if (_cod is null) return;
        try { await _cod.OnOrderRefundedAsync(tenantId, orderId, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "COD reopen after refund failed for order {OrderId} of tenant {TenantId}; " +
                "the refund stands and Payments reconciles on its next touch.",
                orderId, tenantId);
        }
    }

    /// <summary>BILL-04: the completion transition has already
    /// committed when this runs, so commission accrual notification
    /// is non-fatal — a failure must neither 500 a completion that
    /// succeeded nor lose the accrual: Subscription's sweep over
    /// completion history heals it, and exactly-once lives in its
    /// unique constraints, so duplicate delivery is harmless.</summary>
    private async Task OnOrderCompletedNonFatalAsync(
        Guid tenantId, Guid orderId, DateTime completedAtUtc, CancellationToken ct)
    {
        if (_completionNotifier is null) return;
        try { await _completionNotifier.OnOrderCompletedAsync(tenantId, orderId, completedAtUtc, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "Commission completion notification failed for order {OrderId} of tenant {TenantId}; " +
                "the completion stands and the commission sweep heals accrual.",
                orderId, tenantId);
        }
    }

    /// <summary>BILL-05: the refund has already committed when
    /// this runs, so commission reversal notification is non-fatal
    /// — a failure must neither 500 a refund that succeeded nor
    /// lose the reversal: Subscription's sweep over refund payment
    /// rows heals it, and exactly-once lives in its
    /// UNIQUE(OrderPaymentId), so duplicate delivery (including
    /// the idempotent-replay re-offer) is harmless. All order
    /// types: commission applies to every channel, unlike the
    /// Delivery-only COD reopen above.</summary>
    private async Task OnOrderRefundedCommissionNonFatalAsync(
        Guid tenantId, Guid orderId, Guid orderPaymentId, CancellationToken ct)
    {
        if (_refundNotifier is null) return;
        try { await _refundNotifier.OnOrderRefundedAsync(tenantId, orderId, orderPaymentId, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "Commission refund notification failed for order {OrderId} of tenant {TenantId}; " +
                "the refund stands and the commission sweep heals the reversal.",
                orderId, tenantId);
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

    private Guid? CurrentTenantId => _tenant.IsResolved ? _tenant.Id : null;

    private static OrdersResult<T> Fail<T>(string code, string message, int status = 400)
        => OrdersResult<T>.Fail(code, message, status);

    /// <summary>
    /// The one service-boundary validation execution point (FluentValidation
    /// Stage 4, plan §C.1): runs the request's validator and returns the FIRST
    /// failure message, or null when the request's shape is valid — preserving
    /// the module's existing single-message failure behaviour (D-059 canonical
    /// envelope). Each operation calls it at exactly the position its former
    /// inline shape checks ran (after the same guards/resolution those checks
    /// followed) and maps a non-null message to the module's existing
    /// orders.validation failure — or to the operation's dedicated code where
    /// one exists (orders.invalid_amount on the payment paths, chosen by the
    /// first error's property name; the dine-in QR plane collapses it to
    /// orders.not_found like every non-passthrough failure there). Business,
    /// database and authorization checks are never in validators and stay in
    /// the operations themselves.
    /// </summary>
    private async Task<string?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        return validation.IsValid ? null : validation.Errors[0].ErrorMessage;
    }

    // ---------------------------------------------------------------------------
    // Service-layer authorization (D-030 fail-closed, mirroring Catalog): the
    // endpoints already require these permissions; the service re-checks them.
    // System-call scopes proceed; no actor / no checker / no permission = 403.
    // Writes use the fresh (cache-bypassing) check.
    // ---------------------------------------------------------------------------

    private const string ForbiddenCode = "orders.forbidden";
    private const string ForbiddenMessage = "The current user does not have permission to perform this order operation.";
    private const string TenantSuspendedCode = "orders.tenant_suspended";
    private const string TenantSuspendedMessage = "The tenant is not active; order operations are unavailable.";
    private const string NotFoundCode = "orders.not_found";
    private const string NotFoundMessage = "The order was not found.";

    private static bool IsSystemCall => OrdersSystemCall.IsActive;

    private async Task<OrdersResult<T>?> GuardAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        // D-153: branch-only holders pass the coarse gate; the resource /
        // list branch restriction below is the authoritative narrowing.
        if (!allowed && _branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
        {
            var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
            allowed = branches is null || branches.Count > 0;
        }
        return allowed ? null : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>D-153 resource-branch check (tenant OR that exact branch).</summary>
    private async Task<OrdersResult<T>?> GuardBranchAsync<T>(
        Guid branchId, string permission, bool fresh, CancellationToken ct)
    {
        if (IsSystemCall || _branchGuard is null) return null;
        return await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct)
            ? null
            : Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    private async Task<bool> BranchAllowedAsync(
        Guid branchId, string permission, bool fresh, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
           || await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct);

    /// <summary>D-153 tenant-wide surfaces (customer directory) stay tenant-only.</summary>
    private async Task<bool> TenantOnlyAsync(string permission, bool fresh, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
           || await _branchGuard.HasTenantPermissionAsync(permission, fresh, ct);

    /// <summary>Null = tenant-wide; otherwise restrict to these branches.</summary>
    private async Task<IReadOnlyList<Guid>?> AuthorizedBranchesAsync(string permission, CancellationToken ct)
        => IsSystemCall || _branchGuard is null
            ? null
            : await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);

    /// <summary>Kitchen moves (start-preparing / mark-ready) accept kitchen.update
    /// OR orders.update (design §10); both checks are fresh on this write path.</summary>
    private async Task<OrdersResult<T>?> GuardKitchenWriteAsync<T>(CancellationToken ct)
    {
        if (IsSystemCall) return null;
        if (ActorId is null) return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
        if (await _permissions.HasFreshPermissionAsync(OrdersPermissionNames.KitchenUpdate, ct)) return null;
        if (await _permissions.HasFreshPermissionAsync(OrdersPermissionNames.Update, ct)) return null;
        if (_branchGuard is not null)
        {
            foreach (var permission in new[] { OrdersPermissionNames.KitchenUpdate, OrdersPermissionNames.Update })
            {
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                if (branches is null || branches.Count > 0) return null;
            }
        }
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    /// <summary>Customers/Reports gate (02 §4.8): orders.view alone —
    /// held by every stock role — must not expose the customer book or
    /// sales reports to waiter/kitchen. The caller must ALSO hold
    /// billing.view (Owner/Cashier/Manager templates) or
    /// tenants.members.read (Owner/Manager; Branch Manager in branch
    /// scope). Customers are a tenant-wide surface, so
    /// <paramref name="tenantOnly"/> requires the members.read leg in
    /// tenant scope (billing.view is never branch-allowable, so its
    /// ambient check is already tenant-only); reports accept a
    /// branch-scope members.read. Fail closed on every leg.</summary>
    private async Task<bool> HasCustomersReportsAccessAsync(
        bool fresh, bool tenantOnly, CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (ActorId is null) return false;
        var billing = fresh
            ? await _permissions.HasFreshPermissionAsync(OrdersPermissionNames.BillingView, ct)
            : await _permissions.HasPermissionAsync(OrdersPermissionNames.BillingView, ct);
        if (billing) return true;
        if (tenantOnly)
        {
            return _branchGuard is null
                ? fresh
                    ? await _permissions.HasFreshPermissionAsync(OrdersPermissionNames.MembersRead, ct)
                    : await _permissions.HasPermissionAsync(OrdersPermissionNames.MembersRead, ct)
                : await _branchGuard.HasTenantPermissionAsync(
                    OrdersPermissionNames.MembersRead, fresh, ct);
        }
        var members = fresh
            ? await _permissions.HasFreshPermissionAsync(OrdersPermissionNames.MembersRead, ct)
            : await _permissions.HasPermissionAsync(OrdersPermissionNames.MembersRead, ct);
        if (members) return true;
        if (_branchGuard is null) return false;
        var branches = await _branchGuard.AuthorizedBranchIdsAsync(
            OrdersPermissionNames.MembersRead, ct);
        return branches is null || branches.Count > 0;
    }

    private async Task<bool> GuardListAsync(string permission, CancellationToken ct)
    {
        if (IsSystemCall) return true;
        if (ActorId is null) return false;
        if (await _permissions.HasPermissionAsync(permission, ct)) return true;
        if (_branchGuard is null || !AccessScopePolicy.IsBranchAllowable(permission)) return false;
        var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
        return branches is null || branches.Count > 0;
    }

    private async Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct)
    {
        try { return await _tenantStatus.IsActiveAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<OrdersResult<T>?> GuardTenantActiveAsync<T>(Guid tenantId, CancellationToken ct)
        => await IsTenantActiveAsync(tenantId, ct)
            ? null
            : Fail<T>(TenantSuspendedCode, TenantSuspendedMessage, 403);

    // Only a PostgreSQL unique violation (SQLSTATE 23505) proves a lost insert
    // race; any other database failure surfaces instead (the D-036 discipline).
    internal static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: "23505" })
                return true;
        return false;
    }

    // ---------------------------------------------------------------------------
    // Creation (shared by the staff and public planes)
    // ---------------------------------------------------------------------------

    private sealed record CreationInput(
        Guid TenantId, Guid StoreId, Guid BranchId, string BranchCode,
        OrderChannel Channel, OrderType OrderType,
        IReadOnlyList<OrderLineRequest> Lines, string CustomerName, string? CustomerPhoneRaw,
        string IdempotencyKey, decimal? ExpectedTotal,
        string? DeliveryAddress, string? DeliveryInstructions, string? Notes,
        Guid? ActorUserId, OrderActorKind ActorKind,
        // D-118: the staff-plane discount, threaded through the one creation
        // path. The public path constructs this with None — structurally
        // incapable of discounting.
        OrderDiscountType DiscountType = OrderDiscountType.None,
        decimal? DiscountValue = null, string? DiscountReason = null,
        // D-120: the customer delivery coordinates, threaded through the one
        // creation path like the discount. Both planes may supply them; the
        // service-area check in CreateOrderAsync decides whether they are
        // required (branch radius configured) or merely snapshotted.
        decimal? DeliveryLatitude = null, decimal? DeliveryLongitude = null,
        // D-121: the dine-in session link, threaded through the one creation
        // path like the discount and the coordinates. Only the two session
        // paths (staff session add, customer QR add) construct this with a
        // session; a DineIn input WITHOUT one is rejected in CreateOrderAsync,
        // so no other caller can mint an unattached dine-in order.
        Guid? TableSessionId = null, Guid? TableId = null,
        // D-125 (B-07): the stated payment intent, threaded through the one
        // creation path like the discount. Validated against the branch's
        // payment-method settings (in the ordering-settings read) and
        // snapshotted; the session paths construct this without one.
        OrderPaymentIntent? PaymentIntent = null,
        // Table + verification snapshots (2026-12-16): names as sold
        // and the QR verification verdict, threaded from the two
        // session paths. S-05 (L5-05): the guest fix itself NEVER
        // enters this funnel — it is judged in the QR path and only
        // policy + outcome + rounded accuracy snapshot here, so no
        // stored value (fingerprint included) can recover precise
        // coordinates (binding: precise coordinates not retained).
        string? TableNameSnapshot = null, string? SectionNameSnapshot = null,
        string? DineInVerificationOutcome = null, string? DineInVerificationPolicy = null,
        int? DineInAccuracyMeters = null, DateTime? DineInVerifiedAtUtc = null,
        // S-01 (L4-01): only the anonymous public planes (website +
        // table QR) issue a per-order public access token. Staff/session
        // placements construct this without it — no public credential
        // exists for those orders and they fail closed publicly.
        bool IssuePublicAccessToken = false,
        // E-02/Q-05: guest identity optional — the customer QR plane
        // (the table is the identity) and staff WalkIn counter sales
        // (the customer is here now). Every other plane/type keeps
        // the mandatory name + mobile legs below.
        bool GuestIdentityOptional = false,
        // Q-03 (L12-11): branch/store display names AS SOLD, threaded
        // from whichever plane resolved them; null only from a caller
        // that cannot name them (receipt then falls back live).
        string? BranchNameSnapshot = null,
        string? StoreNameSnapshot = null,
        // Customer-plane Ordering Terms consent as stated by the client
        // (ticked + hash of the text shown). The funnel re-reads the
        // CURRENT published terms inside the creation transaction and
        // re-compares before insert (consent TOCTOU): a publish/
        // unpublish mid-funnel refuses orders.terms_changed and never
        // snapshots superseded or withdrawn terms. Null on staff planes
        // (no customer consent is stated or snapshotted there).
        OrderingTermsConsent? TermsConsent = null);

    private sealed record OrderingTermsConsent(bool Accepted, string? AcceptedContentSha256);

    /// <summary>What the creation funnel returns: the order id, plus —
    /// public placements only — the access-token PLAINTEXT for the
    /// placement response. The plaintext is generated inside the funnel,
    /// hashed onto the order row, and never stored or logged; staff
    /// callers receive null and never see a credential.</summary>
    private sealed record CreatedOrder(Guid Id, string? PublicAccessToken);

    public async Task<OrdersResult<OrderDetailDto>> CreateStaffOrderAsync(
        CreateStaffOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Create, fresh: true, ct) is { } guard)
            return guard;
        if (CurrentTenantId is not { } tenantId)
            return Fail<OrderDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (await GuardTenantActiveAsync<OrderDetailDto>(tenantId, ct) is { } suspended)
            return suspended;
        if (request.Channel is not (OrderChannel.Staff or OrderChannel.WhatsApp))
            return Fail<OrderDetailDto>("orders.validation",
                "Staff-plane creation accepts the Staff or WhatsApp channel only.", 400);
        // D-121 (F5): a dine-in order exists only ON a table session, and
        // sessions are reached through the dedicated session paths
        // (ITableSessionService.AddSessionOrderAsync / the customer QR add) —
        // never through this generic create, where a client-supplied session
        // id could attach an order to a session it does not own.
        if (request.OrderType == OrderType.DineIn)
            return Fail<OrderDetailDto>("orders.validation",
                "A dine-in order is placed on a table session, not through staff order creation.", 400);
        // D-118: a discount is an additional privilege on top of creation —
        // applying one requires the orders.discount permission, fresh-checked
        // like every write, before any placement work runs. A caller without
        // it gets the standard orders.forbidden, discount or not attempted
        // beyond this point.
        if (request.DiscountType != OrderDiscountType.None
            && await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Discount, fresh: true, ct) is { } discountGuard)
            return discountGuard;
        var store = await _stores.GetStoreByTenantAsync(tenantId, ct);
        if (store is null)
            return Fail<OrderDetailDto>(NotFoundCode, "The branch was not found.", 404);
        var branch = await _branches.GetBranchAsync(tenantId, request.BranchId, ct);
        if (branch is null || branch.StoreId != store.StoreId)
            return Fail<OrderDetailDto>(NotFoundCode, "The branch was not found.", 404);
        if (await GuardBranchAsync<OrderDetailDto>(branch.BranchId, OrdersPermissionNames.Create, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (request.DiscountType != OrderDiscountType.None
            && await GuardBranchAsync<OrderDetailDto>(branch.BranchId, OrdersPermissionNames.Discount, fresh: true, ct) is { } discountBranchGuard)
            return discountBranchGuard;
        // Request shape (FluentValidation Stage 4): the funnel's former
        // request-validation block for this plane, executed here at exactly
        // its position — after the guards and branch resolution above.
        if (await FirstValidationErrorAsync(_createStaffOrderValidator, request, ct) is { } validation)
            return Fail<OrderDetailDto>("orders.validation", validation, 400);

        var created = await CreateOrderAsync(new CreationInput(
            tenantId, store.StoreId, branch.BranchId, branch.Code,
            request.Channel, request.OrderType, request.Lines, request.CustomerName ?? string.Empty,
            request.CustomerPhone, request.IdempotencyKey, ExpectedTotal: null,
            request.DeliveryAddress, request.DeliveryInstructions, request.Notes,
            ActorId, OrderActorKind.Staff,
            request.DiscountType, request.DiscountValue, request.DiscountReason,
            request.DeliveryLatitude, request.DeliveryLongitude,
            PaymentIntent: request.PaymentIntent,
            // Q-05 (L3-09): walk-in counter sale — identity optional
            // (validator above enforces the same leg); every other
            // staff type keeps name + mobile mandatory in the funnel.
            GuestIdentityOptional: request.OrderType == OrderType.WalkIn,
            BranchNameSnapshot: branch.Name, StoreNameSnapshot: store.Name), ct);
        if (!created.IsSuccess) return Fail<OrderDetailDto>(created.Failure!.Code, created.Failure.Message, created.Failure.HttpStatus);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(created.Value!.Id, ct));
    }

    /// <summary>
    /// B1 (P0): every anonymous public-plane entry point runs inside the RLS
    /// system scope. The public plane has no authenticated tenant, so under
    /// FORCE RLS the ambient session carries no tenant GUC and every
    /// policy-bound table the placement funnel touches — CAT_Menus /
    /// CAT_PublishedMenus in Catalog's resolver/validator, the Store
    /// eligibility/settings reads, and Orders' own ORD_* rows — fails closed
    /// to zero rows: order-code resolution saw no published menu and EVERY
    /// public order refused 409 orders.price_changed, and status / receipt /
    /// cancel / table-bill could not see their own rows either. This is the
    /// established N-11 pattern (CatalogResolver.GetPublicMenuAsync,
    /// StoreResolver's anonymous resolvers, onboarding / tenant-resolution /
    /// platform-login membership paths): system scope ONLY where anonymous
    /// access is by design, with isolation still enforced by the explicit
    /// tenant/store predicates every public query already names (slug →
    /// store → tenant, token → table chain, order number + phone +
    /// access-token hash) and by
    /// the published-snapshot-only catalog reads. The staff plane never
    /// enters it — its tenant GUC scopes it exactly as before.
    /// </summary>
    private IDisposable? EnterPublicSystemScope() => _rls?.EnterSystem();

    /// <summary>Q-08 (L4-04): once slug/token resolution has named
    /// the tenant, narrow the anonymous request from system scope
    /// to that ONE tenant for the remainder. Nested resolver reads
    /// that legitimately need system (Catalog/Store public legs)
    /// re-enter it themselves and restore this scope on dispose;
    /// Orders' own funnel/reads/writes run tenant-scoped, so a
    /// missing app predicate cannot cross tenants under RLS.</summary>
    private IDisposable? EnterPublicTenantScope(Guid tenantId) => _rls?.EnterTenant(tenantId);

    public async Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAsync(
        string? slug, string? branchCode, PublicOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        // Identical failure for every non-servable state (ST-09 discipline): a
        // hidden/unknown store, an unknown branch and an ineligible branch are
        // indistinguishable from the outside.
        var store = await _publicLookup.GetPublicStoreAsync(slug, ct);
        // S-5: a plan without store.digital_menu hides the menu ("order by
        // phone") — anonymous placement must refuse identically, or a deep
        // link/direct API call with known codes bypasses the entitlement.
        // Staff placement never passes through here and is unaffected.
        if (store is null || !store.DigitalMenuEnabled)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        var branch = await _publicLookup.GetPublicBranchIdentityAsync(slug, branchCode, ct);
        if (branch is null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        using var tenantScope = EnterPublicTenantScope(store.TenantId);
        var publishedTerms = await _orderingTerms.GetPublishedOrderingTermsAsync(store.TenantId, store.StoreId, ct);
        // Early consent refusal (fast path; the funnel re-reads inside
        // the creation transaction and is authoritative). An exact
        // idempotent replay must NOT be refused here because terms were
        // republished since the original placement — if the key already
        // names an order, let the funnel's fingerprint check decide
        // replay vs conflict.
        var termsRefusal = publishedTerms is not null
            && !string.Equals(request.AcceptedTermsContentSha256,
                publishedTerms.ContentSha256, StringComparison.OrdinalIgnoreCase)
            ? ("orders.terms_changed",
                "The Ordering Terms changed. Review the current terms and agree again.", 409)
            : publishedTerms is not null && !request.AcceptOrderingTerms
                ? ("orders.terms_acceptance_required",
                    "Please agree to the store's current Ordering Terms before placing your order.", 400)
                : ((string, string, int)?)null;
        if (termsRefusal is { } refusal
            && await FindByIdempotencyKeyAsync(store.TenantId, request.IdempotencyKey, ct) is null)
            return Fail<PublicOrderPlacementDto>(refusal.Item1, refusal.Item2, refusal.Item3);

        // D-123 (B-01): order-code lines are resolved to Guids BEFORE the
        // one creation funnel — everything downstream (eligibility, the
        // validator, snapshots, the idempotency fingerprint) sees the same
        // Guid lines a staff placement carries, unchanged.
        var lines = await ResolvePublicLinesAsync(store.TenantId, store.StoreId, branch.BranchId,
            request.Lines, ct);
        if (!lines.IsSuccess)
            return Fail<PublicOrderPlacementDto>(lines.Failure!.Code, lines.Failure.Message, lines.Failure.HttpStatus);
        // Request shape (FluentValidation Stage 4): the funnel's former
        // request-validation block for this plane, executed here at exactly
        // its position — after the public store/branch resolution above (an
        // unknown store or branch still answers the identical not-found
        // first) and after order-code line resolution. Failures surface as
        // orders.validation exactly as the funnel's did.
        if (await FirstValidationErrorAsync(_publicOrderValidator, request, ct) is { } validation)
            return Fail<PublicOrderPlacementDto>("orders.validation", validation, 400);

        // S-02: layered anti-spam (IP + phone + branch velocity) before
        // the funnel — a throttled burst creates nothing. One plain
        // refusal for every leg; a funnel refusal below releases the
        // reservation so genuine corrections never burn quota.
        if (!TryReserveAnonymousOrder(store.TenantId, branch.BranchId, tableSessionId: null,
                request.CustomerPhone, request.IdempotencyKey, out var antiSpamLease))
            return AntiSpamRefusal<PublicOrderPlacementDto>();

        // S-02 settle on EVERY exit: a funnel exception or cancellation
        // (client abort — RequestAborted) releases the reservation and
        // rethrows unchanged. Settling only on the result path would let
        // an abort-flood hold phone/branch/session slots for the full
        // window with zero orders placed, locking out genuine customers.
        OrdersResult<CreatedOrder?> created;
        try
        {
            created = await CreateOrderAsync(new CreationInput(
                store.TenantId, store.StoreId, branch.BranchId, branch.Code,
                OrderChannel.Website, request.OrderType, lines.Value!, request.CustomerName,
                request.CustomerPhone, request.IdempotencyKey, request.ExpectedTotal,
                request.DeliveryAddress, request.DeliveryInstructions, request.Notes,
                ActorUserId: null, OrderActorKind.Customer,
                DeliveryLatitude: request.DeliveryLatitude, DeliveryLongitude: request.DeliveryLongitude,
                PaymentIntent: request.PaymentIntent,
                IssuePublicAccessToken: true,
                BranchNameSnapshot: branch.Name, StoreNameSnapshot: store.Name,
                TermsConsent: new OrderingTermsConsent(
                    request.AcceptOrderingTerms, request.AcceptedTermsContentSha256)), ct);
        }
        catch
        {
            antiSpamLease.Release();
            throw;
        }
        // S-02 settle: placed (or idempotent replay) keeps the slot; any
        // funnel refusal frees it (exception/cancellation freed it above).
        if (created.IsSuccess) antiSpamLease.Commit(); else antiSpamLease.Release();
        if (!created.IsSuccess)
        {
            // E-09: eligibility refusals pass through with their real
            // reason (orders.branch_closed / orders.channel_not_eligible)
            // — the store/branch already resolved publicly above, so this
            // is no existence oracle, and a shop that closed mid-checkout
            // must never read as "could not be found". Unknown/hidden
            // stores still answer the identical not-found before here.
            return Fail<PublicOrderPlacementDto>(created.Failure!.Code, created.Failure.Message, created.Failure.HttpStatus);
            // OB-06: orders.delivery_out_of_area / delivery_area_not_set
            // pass through the same way — shop configuration the customer
            // can act on, not an existence signal.
        }
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(x => x.Id == created.Value!.Id, ct);
        // S-01: the access-token plaintext rides this response ONCE; only
        // its hash is at rest. It is never logged.
        return OrdersResult<PublicOrderPlacementDto>.Success(
            new PublicOrderPlacementDto(order.OrderNumber, order.OrderStatus,
                created.Value!.PublicAccessToken));
    }

    public async Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAtMainBranchAsync(
        string? slug, PublicOrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        // B-10 (D-125): resolve the store's main branch through Store's
        // public lookup (the same STR-FR-027 visibility gate as every
        // public read) and delegate to the IDENTICAL placement funnel with
        // the main branch's public code — the short route is sugar over
        // the canonical code route, never a second placement path. No
        // visible store, or no Active main branch, answers the one generic
        // refusal, indistinguishable from an unknown branch code.
        var main = await _publicLookup.GetPublicMainBranchIdentityAsync(slug, ct);
        if (main is null)
            return Fail<PublicOrderPlacementDto>(NotFoundCode, "The store or branch could not be found.", 404);
        // FA-RW-08: the short route must not bypass mandatory city/branch
        // selection (D-159). It may only guess the branch when exactly
        // ONE Active branch is eligible for the requested order type and
        // that branch is the main one; a multi-branch shop answers a
        // plain branch-selection refusal and the customer orders through
        // the canonical branch route the gate confirmed. A lookup that
        // cannot list branches fails closed the same way.
        var branches = await _publicLookup.GetPublicBranchIdentitiesAsync(slug, ct);
        var eligible = branches?.Where(b => request.OrderType switch
        {
            OrderType.Delivery => b.DeliveryEnabled,
            OrderType.Takeaway => b.TakeawayEnabled,
            _ => true,
        }).ToArray();
        if (eligible is null || eligible.Length != 1 || eligible[0].BranchId != main.BranchId)
            return Fail<PublicOrderPlacementDto>("orders.branch_selection_required",
                "Please choose your branch before ordering.", 409);
        return await PlacePublicOrderAsync(slug, main.Code, request, ct);
    }

    /// <summary>
    /// Public-plane order-code resolution (D-123, B-01): a line is
    /// code-addressed when it carries an OrderCode AND no MenuItemId (the
    /// public menu exposes no Guids, so a real customer client can only ever
    /// send codes); a line WITH a MenuItemId keeps Guid addressing and its
    /// codes are ignored. Coded lines are resolved through Catalog's
    /// ICatalogPublicOrderResolver in one call, in request order, and merged
    /// back over the original lines (quantity and kitchen note preserved).
    /// ANY resolution failure — stale version, malformed code, unknown
    /// option — answers the one orders.price_changed refusal: the menu the
    /// customer ordered from is not the menu that would be priced, which is
    /// exactly the fact that code exists to report, and no wrong-item order
    /// can ever be created from a code that does not resolve.
    /// </summary>
    private async Task<OrdersResult<IReadOnlyList<OrderLineRequest>>> ResolvePublicLinesAsync(
        Guid tenantId, Guid storeId, Guid branchId, IReadOnlyList<OrderLineRequest> lines, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
            return OrdersResult<IReadOnlyList<OrderLineRequest>>.Success(
                lines ?? Array.Empty<OrderLineRequest>());
        var codedIndexes = new List<int>();
        var coded = new List<CatalogPublicOrderLineRequest>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line is not null && line.MenuItemId == Guid.Empty
                && !string.IsNullOrWhiteSpace(line.OrderCode))
            {
                codedIndexes.Add(i);
                coded.Add(new CatalogPublicOrderLineRequest(line.OrderCode!, line.VariantOrderCode,
                    line.ModifierOrderCodes ?? Array.Empty<string>(), line.Quantity));
            }
        }
        if (coded.Count == 0)
            return OrdersResult<IReadOnlyList<OrderLineRequest>>.Success(lines);
        var resolution = await _publicResolver.ResolveAsync(
            new CatalogPublicOrderResolutionRequest(tenantId, storeId, branchId, coded), ct);
        if (!resolution.IsResolved)
            return Fail<IReadOnlyList<OrderLineRequest>>("orders.price_changed",
                "The menu has changed since it was viewed; please review the current menu and place the order again.", 409);
        var merged = lines.ToArray();
        for (var j = 0; j < codedIndexes.Count; j++)
        {
            var original = lines[codedIndexes[j]];
            var resolvedLine = resolution.Lines[j];
            merged[codedIndexes[j]] = new OrderLineRequest(resolvedLine.MenuItemId, resolvedLine.VariantId,
                resolvedLine.ModifierIds, original.Quantity, original.Notes);
        }
        return OrdersResult<IReadOnlyList<OrderLineRequest>>.Success(merged);
    }

    /// <summary>
    /// The one creation path. Returns the new (or idempotently replayed) order's
    /// id on success. Steps: request validation → idempotency pre-check →
    /// eligibility → ordering-settings read → service-area validation (D-120,
    /// Delivery + configured radius only) → validator pricing → expected-total
    /// check → numbered insert inside one transaction (advisory-locked
    /// counter), with the dine-in session re-validated inside that transaction
    /// before the insert (D-121 review fix-up L-1) → unique-race re-read.
    /// Staff, public and WhatsApp placements ALL pass through here, so the
    /// delivery legs (D-115) and the area check land on every channel by
    /// construction.
    /// </summary>
    private async Task<OrdersResult<CreatedOrder?>> CreateOrderAsync(CreationInput input, CancellationToken ct)
    {
        // -- Request validation -------------------------------------------------
        // FluentValidation Stage 4: the request-shape legs of this block —
        // lines present / ≤ MaxOrderLines (D-115, N-17), line quantities ≤
        // MaxLineQuantity, the idempotency key, the delivery-address
        // requirement, the D-120 coordinate rules, the ORD-17 F-6 length
        // guards and the D-118 discount / D-125 payment-intent shape — now
        // live in the four placement requests' validators, executed by each
        // entry point at exactly this block's position for its plane. TWO
        // legs are RETAINED here because no request validator can see the
        // values they judge: the customer name and phone, which the session
        // plane DEFAULTS from the session row (AddSessionOrderAsync) — the
        // funnel validates the defaulted values. On the other three planes
        // the request validators run the identical predicates first, so
        // these legs are pass-through there.
        // E-02: on the QR plane (GuestIdentityOptional) a blank name /
        // absent phone is a legitimate anonymous table guest; a
        // supplied-but-unusable value still refuses. All other planes
        // keep the mandatory legs exactly as before.
        if (input.CustomerName.Trim().Length > 160
            || (!input.GuestIdentityOptional && string.IsNullOrWhiteSpace(input.CustomerName)))
            return Fail<CreatedOrder?>("orders.validation", "A customer name is required.", 400);
        var phone = OrdersPhone.Normalize(input.CustomerPhoneRaw);
        if (phone is null && !(input.GuestIdentityOptional
                && string.IsNullOrWhiteSpace(input.CustomerPhoneRaw)))
            return Fail<CreatedOrder?>("orders.validation", "A valid Pakistani mobile number is required.", 400);
        // Dine-in link (D-121): a DineIn order MUST ride on a table session —
        // the two session paths are the only constructors that supply one,
        // so this leg makes an unattached dine-in order structurally
        // impossible on every other path (including the generic public
        // placement, which is branch-addressed, not table-addressed).
        if (input.OrderType == OrderType.DineIn && input.TableSessionId is null)
            return Fail<CreatedOrder?>("orders.validation",
                "A dine-in order requires an open table session.", 400);
        var fingerprint = Fingerprint(input, phone ?? string.Empty);

        // -- Idempotency pre-check (§14: same key + same details ⇒ existing) ---
        var existing = await FindByIdempotencyKeyAsync(input.TenantId, input.IdempotencyKey, ct);
        if (existing is not null)
        {
            if (existing.IdempotencyFingerprint == fingerprint
                && existing.OrderType == OrderType.Delivery)
            {
                await EnsureDeliveryJobNonFatalAsync(input.TenantId, existing.Id, existing.BranchId, ct);
                await EnsureCodNonFatalAsync(input.TenantId, existing.Id, existing.BranchId,
                    existing.Total, existing.Currency, ct);
            }
            if (existing.IdempotencyFingerprint != fingerprint)
                return Fail<CreatedOrder?>("orders.idempotency_conflict",
                    "Idempotency key was already used with different order details.", 409);
            // S-01 replay: only the hash is at rest, so the original
            // plaintext cannot be re-disclosed. An exact replay (same
            // idempotency key — a client-generated random UUID — AND the
            // same full fingerprint) is proof of placement at least as
            // strong as the token itself, so it ROTATES the token and
            // returns the fresh plaintext; the previous link dies. This
            // is what lets a customer whose placement response was lost
            // to a network drop recover access by retrying, instead of
            // being locked out of their own order.
            var replayToken = input.IssuePublicAccessToken
                ? await RotatePublicAccessTokenAsync(existing.Id, ct)
                : null;
            return OrdersResult<CreatedOrder?>.Success(new CreatedOrder(existing.Id, replayToken));
        }

        // -- Eligibility (Store legs: entitled ∧ configured ∧ open) ------------
        var branchChannel = BranchChannelFor(input.Channel, input.OrderType);
        var eligibility = await _availability.GetBranchChannelEligibilityAsync(
            input.TenantId, input.BranchId, branchChannel, UtcNow, ct);
        if (eligibility is null || !eligibility.IsEligible)
            return EligibilityRefusal<CreatedOrder?>(eligibility, branchChannel,
                staffPlane: input.ActorKind == OrderActorKind.Staff);
        // D-115 (N-03): a Delivery order must pass the DELIVERY legs as well,
        // whatever channel it arrived on. Previously a WhatsApp order with
        // OrderType=Delivery checked only the WhatsAppOrdering legs, so a
        // branch with no delivery entitlement, no Delivery channel flag and
        // items not offered for delivery could still take a delivery order.
        // The check mirrors the website/staff delivery path exactly: Store
        // eligibility for BranchChannel.Delivery here, and Catalog Delivery
        // applicability in the second validation below.
        if (input.OrderType == OrderType.Delivery && branchChannel != BranchChannel.Delivery)
        {
            var deliveryEligibility = await _availability.GetBranchChannelEligibilityAsync(
                input.TenantId, input.BranchId, BranchChannel.Delivery, UtcNow, ct);
            if (deliveryEligibility is null || !deliveryEligibility.IsEligible)
                return EligibilityRefusal<CreatedOrder?>(deliveryEligibility, BranchChannel.Delivery,
                    staffPlane: input.ActorKind == OrderActorKind.Staff);
        }

        // -- Ordering settings (D-118): the branch's delivery fee and the
        // store's tax rate, read through Store's port — Orders never touches
        // Store's DbContext. Read BEFORE pricing (D-120): the service-area
        // check below needs the radius and marker, and an out-of-area order
        // must fail cheap, before the validator does any work. The branch
        // was already resolved, so a null answer here is a composition
        // failure: fail closed with the same placement-refusal code
        // eligibility uses. E-09 keeps this composition failure as
        // orders.channel_not_eligible; it is not an entitlement leg and
        // must not be reported as channel_not_in_plan.
        var settings = await _orderingSettings.GetBranchOrderingSettingsAsync(
            input.TenantId, input.BranchId, ct);
        if (settings is null)
            return Fail<CreatedOrder?>("orders.channel_not_eligible", "This branch cannot accept orders for this channel right now.", 409);

        // -- Payment-intent validation (D-125, B-07): a stated intent the
        // branch has switched OFF is refused here — after eligibility, with
        // the settings read that carries the toggles, before pricing. The
        // refusal is channel_not_eligible-STYLE (409, placement refused,
        // nothing created) under its own code, so clients can tell the
        // customer "pick another way to pay" instead of a generic failure.
        // On the public plane the code passes through (see
        // PlacePublicOrderAsync): the branch's accepted methods are
        // customer-facing configuration, not an existence signal. An absent
        // intent on a DELIVERY order still means cash on delivery (the COD
        // row is always created and gates completion), so the branch COD
        // toggle is enforced for it too — otherwise a COD-disabled branch
        // silently receives COD orders from any client that omits intent.
        // Absent intent on non-delivery (staff counter) keeps pre-B-07
        // behaviour: no stated method, nothing to refuse.
        var effectiveIntent = input.PaymentIntent
            ?? (input.OrderType == OrderType.Delivery ? OrderPaymentIntent.CashOnDelivery : null);
        if (effectiveIntent is { } intent)
        {
            // D-149: COD only on delivery orders, counter cash only
            // otherwise, manual transfer never for a new placement. The
            // branch toggles still apply on top of the type rule.
            var accepted = intent switch
            {
                OrderPaymentIntent.CashAtCounter => input.OrderType != OrderType.Delivery
                    && settings.CashAtCounterEnabled,
                OrderPaymentIntent.CashOnDelivery => input.OrderType == OrderType.Delivery
                    && settings.CashOnDeliveryEnabled,
                _ => false
            };
            if (!accepted)
                return Fail<CreatedOrder?>("orders.payment_method_not_eligible",
                    intent == OrderPaymentIntent.ManualTransfer
                        ? "Manual bank transfer is not accepted; delivery orders are cash on delivery and other orders settle in cash at the counter."
                        : "This branch does not accept the stated payment method for this order type.", 409);
        }

        // -- Service-area validation + fee quote (Delivery module): the
        // exact former placement semantics live in IDeliveryService
        // .QuoteAsync (pin required only when a radius/polygon is
        // configured, broken config fails closed, boundary = inside).
        // Placement error codes/messages stay the Orders ones customers
        // already see. Absent Delivery service = fail closed.
        decimal? deliveryDistanceKm = null;
        Guid? deliveryZoneId = null;
        string? deliveryZoneName = null;
        var deliveryFee = 0m;
        if (input.OrderType == OrderType.Delivery)
        {
            if (_delivery is null)
                return Fail<CreatedOrder?>("orders.channel_not_eligible",
                    "This branch cannot accept orders for this channel right now.", 409);
            var quote = await _delivery.QuoteAsync(input.TenantId, input.BranchId,
                input.DeliveryLatitude, input.DeliveryLongitude, ct);
            deliveryDistanceKm = quote.DistanceKm;
            deliveryZoneId = quote.MatchedZoneId;
            deliveryZoneName = quote.MatchedZoneName;
            deliveryFee = quote.DeliveryFeeAmount;
            if (!quote.IsAvailable)
            {
                return quote.ReasonCode switch
                {
                    "pin_required" => Fail<CreatedOrder?>("orders.validation",
                        "A delivery location is required for this branch.", 400),
                    "out_of_area" => Fail<CreatedOrder?>("orders.delivery_out_of_area",
                        "The delivery address is outside this branch's delivery area.", 409),
                    // E-04/OB-06: delivery on, no live area — fail
                    // closed, never unlimited. Not an existence signal.
                    "no_delivery_area" or "delivery_area_not_set" =>
                        Fail<CreatedOrder?>("orders.delivery_area_not_set",
                        "This branch has not set its delivery area yet, so delivery orders cannot be taken.", 409),
                    _ => Fail<CreatedOrder?>("orders.channel_not_eligible",
                        "This branch cannot accept orders for this channel right now.", 409),
                };
            }
        }

        // -- Pricing: the validator is the ONLY price source --------------------
        // Phase 2 single-read rule (L3 F-1 / L4 F-5 root fix): the validator
        // returns the snapshot payload (names, variant, prep notes, modifier
        // names/deltas) from the SAME published-snapshot read that priced
        // each line, so placement never re-reads the published menu to name
        // what was charged. The Phase 1 bracket (menu read → validate →
        // menu read, retry on change) is gone: a republish mid-placement
        // now either prices+names wholly from the old version or wholly
        // from the new one (the ExpectedTotal guard below still refuses a
        // public order whose price moved) — never a mixed snapshot, and a
        // charged modifier can no longer be silently dropped.
        var validation = await _validator.ValidateAsync(new CatalogOrderValidationRequest(
            input.TenantId, input.StoreId, input.BranchId, CatalogChannelFor(branchChannel),
            input.Lines.Select(l => new CatalogOrderLineRequest(
                l.MenuItemId, l.VariantId, l.ModifierIds ?? Array.Empty<Guid>(), l.Quantity)).ToArray()), ct);
        if (!validation.IsValid)
            return Fail<CreatedOrder?>(validation.FailureCode ?? "catalog.not_found",
                "The order could not be validated against the published menu.", 400);
        // D-115 (N-03, Catalog leg): every item must ALSO be offered for
        // Delivery when the order type is Delivery and the source channel
        // was not already validated as Delivery. (Second validation reads
        // the same cached snapshot content in Catalog; it prices nothing
        // new — only the channel leg differs.)
        if (input.OrderType == OrderType.Delivery && branchChannel != BranchChannel.Delivery)
        {
            var deliveryValidation = await _validator.ValidateAsync(new CatalogOrderValidationRequest(
                input.TenantId, input.StoreId, input.BranchId, CatalogChannel.Delivery,
                input.Lines.Select(l => new CatalogOrderLineRequest(
                    l.MenuItemId, l.VariantId, l.ModifierIds ?? Array.Empty<Guid>(), l.Quantity)).ToArray()), ct);
            if (!deliveryValidation.IsValid)
                return Fail<CreatedOrder?>(deliveryValidation.FailureCode ?? "catalog.not_found",
                    "The order could not be validated against the published menu.", 400);
        }

        // -- THE total computation (D-118): the one place order money is
        // composed, in the PRD §8 invoice order — subtotal, discount, tax
        // on the discounted base, service charge on the SAME discounted
        // base (D-133, A-05: parallel to tax, never stacked — the charge
        // is not taxed and tax is not charged on it), delivery fee
        // (Delivery orders only; the fee itself is NOT taxed). The three
        // decimal.Round calls below (percent discount, tax, service
        // charge) are the only rounding points in the module
        // (AwayFromZero); the inputs themselves were reject-never-round
        // validated (D-100).
        var subtotal = validation.Total;
        var discountAmount = input.DiscountType switch
        {
            OrderDiscountType.Percent => decimal.Round(
                subtotal * input.DiscountValue!.Value / 100m, 2, MidpointRounding.AwayFromZero),
            OrderDiscountType.FixedAmount => input.DiscountValue!.Value,
            _ => 0m
        };
        // A fixed discount may zero the goods, never make them negative
        // (the percent leg is bounded by its ≤ 100 validation above).
        if (discountAmount > subtotal)
            return Fail<CreatedOrder?>("orders.validation",
                "The discount may not exceed the order subtotal.", 400);
        // -- Discount approval tier (D-124, B-03): when the store has
        // configured DiscountApprovalThresholdPercent, a discount whose
        // EFFECTIVE percentage of the subtotal exceeds it needs more than
        // orders.discount — the caller must also hold discounts.approve,
        // fresh-checked like every write permission. Percent discounts
        // compare directly; fixed amounts compare as their percentage of
        // the subtotal. A null threshold (the default) means no tier —
        // the pre-B-03 behaviour. The check sits in this one creation
        // path, so generic staff placement AND the B-04 session adds
        // inherit it by construction; the public/QR planes carry no
        // discount and never reach it. Whether the tier was exercised is
        // snapshotted onto the order below.
        var discountApprovalExercised = false;
        if (input.DiscountType != OrderDiscountType.None
            && settings.DiscountApprovalThresholdPercent is { } approvalThreshold)
        {
            var effectivePercent = input.DiscountType == OrderDiscountType.Percent
                ? input.DiscountValue!.Value
                : subtotal > 0m ? discountAmount / subtotal * 100m : 0m;
            if (effectivePercent > approvalThreshold)
            {
                // D-153: approval must hold for THIS branch (tenant or branch grant).
                var approved = IsSystemCall
                    || (input.ActorUserId is not null
                        && (_branchGuard is not null
                            ? await _branchGuard.HasPermissionForBranchAsync(input.BranchId,
                                OrdersPermissionNames.DiscountsApprove, fresh: true, ct)
                            : await _permissions.HasFreshPermissionAsync(
                                OrdersPermissionNames.DiscountsApprove, ct)));
                if (!approved)
                    return Fail<CreatedOrder?>("orders.discount_approval_required",
                        "This discount exceeds the store's approval threshold; the discounts.approve permission is required.", 403);
                discountApprovalExercised = true;
            }
        }
        var taxableBase = subtotal - discountAmount;
        var taxAmount = decimal.Round(
            taxableBase * settings.TaxRatePercent / 100m, 2, MidpointRounding.AwayFromZero);
        // Service charge (D-133, A-05): computed on taxableBase — the
        // same discounted base as tax — immediately after the tax
        // computation; the module's third rounding point.
        var serviceChargeAmount = decimal.Round(
            taxableBase * settings.ServiceChargeRatePercent / 100m, 2, MidpointRounding.AwayFromZero);
        var deliveryCharge = input.OrderType == OrderType.Delivery ? deliveryFee : 0m;
        var total = taxableBase + taxAmount + serviceChargeAmount + deliveryCharge;
        if (OrdersMoney.Validate(total, "total") is { } moneyError)
            return Fail<CreatedOrder?>("orders.validation", moneyError, 400);

        // -- Price-change guard (public placement, spec §7.1) -------------------
        if (input.ExpectedTotal is { } expected && expected != total)
            return Fail<CreatedOrder?>("orders.price_changed",
                $"The menu prices have changed; the current total is {total:0.00}.", 409);

        // -- Name snapshots from the validator's own read (single-read rule).
        // The published-menu reader is consulted ONLY if a validator failed
        // to carry the payload (test fakes); the real Catalog validator
        // always populates it, so production placement makes no second
        // catalog read here.
        Dictionary<Guid, CatalogPublishedMenuItemReadDto>? menuById = null;
        if (validation.Lines.Any(l => l.ProductName is null))
        {
            var menu = await _menuReader.GetPublishedMenuAsync(
                input.TenantId, input.StoreId, input.BranchId, ct);
            if (menu is null)
                return Fail<CreatedOrder?>("catalog.menu_not_published",
                    "The order could not be validated against the published menu.", 400);
            menuById = menu.Items.ToDictionary(i => i.MenuItemId);
        }

        // -- Duplicate detection (D-126, B-15, detection-lite) ----------------
        // Soft flag only, NEVER a refusal (PRD §6: "flag for review, not
        // auto-fraud"): an identical (branch, phone, line-set) order inside
        // the 10-minute window marks this placement a possible duplicate.
        // The probe reuses the fingerprint machinery's hashing discipline
        // over the narrower duplicate inputs; an idempotent replay returned
        // earlier and never reaches here, so a replay is never flagged.
        var duplicateHash = DuplicateHash(input, phone ?? string.Empty);
        var windowStart = UtcNow.AddMinutes(-10);
        // E-02: no phone = no duplicate identity to match on — two
        // anonymous tables ordering the same food are not duplicates
        // of each other, so the probe only matches a real phone.
        // MVP-04 tuning (L5-19): only a LIVE match flags — a cancelled,
        // rejected or completed earlier order is not evidence this one is
        // a repeat (genuine reorders after finishing must not false-flag),
        // and an identical round inside the SAME table session is the
        // table ordering again, not a duplicate. The matched order is
        // kept so staff can open it from the queue/detail.
        var duplicateMatch = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == input.TenantId && x.BranchId == input.BranchId
                && phone != null && x.CustomerPhone == phone && x.DuplicateLineHash == duplicateHash
                && x.CreatedAtUtc >= windowStart && x.CreatedAtUtc <= UtcNow
                && x.OrderStatus != OrderStatus.Cancelled
                && x.OrderStatus != OrderStatus.Rejected
                && x.OrderStatus != OrderStatus.Completed
                && (input.TableSessionId == null || x.TableSessionId != input.TableSessionId))
            .OrderByDescending(x => x.CreatedAtUtc)
            .Select(x => new { x.Id, x.OrderNumber })
            .FirstOrDefaultAsync(ct);
        var isPossibleDuplicate = duplicateMatch is not null;
        // MVP-04 reason codes, frozen at placement. Advisory only: the
        // order is placed exactly as an unflagged one (never auto-reject).
        var suspiciousReasons = new List<string>();
        if (isPossibleDuplicate) suspiciousReasons.Add(SuspiciousOrderReasons.Duplicate);
        if (_options.SuspiciousQuantityThreshold > 0
            && input.Lines.Sum(l => (long)l.Quantity) >= _options.SuspiciousQuantityThreshold)
            suspiciousReasons.Add(SuspiciousOrderReasons.ExcessiveQuantity);
        if (_options.SuspiciousTotalThreshold > 0 && total >= _options.SuspiciousTotalThreshold)
            suspiciousReasons.Add(SuspiciousOrderReasons.ExcessiveTotal);

        var now = UtcNow;
        // S-01 (L4-01): mint the public access token inside the funnel so
        // hash and order commit in the same insert. The plaintext lives
        // only in this local and the placement response; the row carries
        // the SHA-256 hash alone. Staff placements mint nothing.
        var publicAccessToken = input.IssuePublicAccessToken
            ? PublicOrderAccessToken.Generate()
            : null;
        var order = new Order
        {
            Id = Guid.NewGuid(),
            TenantId = input.TenantId,
            StoreId = input.StoreId,
            BranchId = input.BranchId,
            Channel = input.Channel,
            OrderType = input.OrderType,
            OrderStatus = OrderStatus.PendingConfirmation,
            PaymentStatus = PaymentStatus.Unpaid,
            FulfillmentStatus = OrderStatusTransitions.InitialFulfillmentFor(input.OrderType),
            // E-02: an anonymous table guest reads plainly as
            // "Table guest" to staff (the table snapshot names which
            // table); no phone is stored as empty, never invented.
            CustomerName = string.IsNullOrWhiteSpace(input.CustomerName)
                ? input.OrderType == OrderType.WalkIn ? "Counter guest" : "Table guest"
                : input.CustomerName.Trim(),
            CustomerPhone = phone ?? string.Empty,
            DeliveryAddress = input.OrderType == OrderType.Delivery ? input.DeliveryAddress?.Trim() : null,
            DeliveryInstructions = input.OrderType == OrderType.Delivery ? input.DeliveryInstructions?.Trim() : null,
            // Geo snapshots (D-120): the coordinates as supplied and the
            // distance computed above, frozen at placement — Delivery only,
            // exactly like the delivery address fields.
            DeliveryLatitude = input.OrderType == OrderType.Delivery ? input.DeliveryLatitude : null,
            DeliveryLongitude = input.OrderType == OrderType.Delivery ? input.DeliveryLongitude : null,
            DeliveryDistanceKm = input.OrderType == OrderType.Delivery ? deliveryDistanceKm : null,
            DeliveryZoneId = input.OrderType == OrderType.Delivery ? deliveryZoneId : null,
            DeliveryZoneName = input.OrderType == OrderType.Delivery ? deliveryZoneName : null,
            Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
            Subtotal = subtotal,
            DeliveryCharge = deliveryCharge,
            // Money snapshots (D-118): frozen at placement — a later fee or
            // tax-rate change never rewrites this order.
            DiscountType = input.DiscountType,
            DiscountValue = input.DiscountValue ?? 0m,
            DiscountAmount = discountAmount,
            DiscountReason = input.DiscountType == OrderDiscountType.None
                ? null : input.DiscountReason!.Trim(),
            // Discount-approval snapshot (D-124, B-03): the threshold in
            // effect at placement and whether the approve tier was
            // exercised for this order, frozen like the tax rate below.
            DiscountApprovalThresholdPercent = settings.DiscountApprovalThresholdPercent,
            DiscountApprovalExercised = discountApprovalExercised,
            TaxRatePercent = settings.TaxRatePercent,
            TaxAmount = taxAmount,
            // Service-charge snapshots (D-133, A-05): frozen at
            // placement like the tax pair above.
            ServiceChargeRatePercent = settings.ServiceChargeRatePercent,
            ServiceChargeAmount = serviceChargeAmount,
            Total = total,
            // Dine-in link (D-121): frozen at placement like every other
            // placement fact; null for every non-dine-in order.
            TableSessionId = input.TableSessionId,
            TableId = input.TableId,
            // Table + verification snapshots (2026-12-16): frozen at
            // placement; no raw guest coordinates anywhere on the row.
            BranchNameSnapshot = input.BranchNameSnapshot,
            StoreNameSnapshot = input.StoreNameSnapshot,
            TableNameSnapshot = input.TableNameSnapshot,
            SectionNameSnapshot = input.SectionNameSnapshot,
            DineInVerificationOutcome = input.DineInVerificationOutcome,
            DineInVerificationPolicy = input.DineInVerificationPolicy,
            DineInAccuracyMeters = input.DineInAccuracyMeters,
            DineInVerifiedAtUtc = input.DineInVerifiedAtUtc,
            // Payment intent (D-125, B-07): frozen at placement — a later
            // payment-methods change never rewrites what this customer
            // stated. Informational only; PaymentStatus above stays Unpaid.
            PaymentIntent = input.PaymentIntent,
            // Duplicate detection (D-126, B-15): frozen at placement like
            // every placement fact; the flag rides the NewOrder notification
            // staged below and the staff detail projection.
            IsPossibleDuplicate = isPossibleDuplicate,
            DuplicateLineHash = duplicateHash,
            SuspiciousReasons = suspiciousReasons.Count == 0
                ? null : string.Join(",", suspiciousReasons),
            SuspiciousMatchedOrderId = duplicateMatch?.Id,
            SuspiciousMatchedOrderNumber = duplicateMatch?.OrderNumber,
            Currency = validation.Currency ?? "PKR",
            AmountPaid = 0m,
            CreatedByUserId = input.ActorUserId,
            PublicAccessTokenHash = publicAccessToken is null
                ? null
                : PublicOrderAccessToken.Hash(publicAccessToken),
            // Consent snapshot is stamped inside the creation transaction
            // from the re-read current terms (see TermsConsent above);
            // it stays null here so a stale early read can never leak in.
            AcceptedOrderingTermsVersionId = null,
            AcceptedOrderingTermsVersion = null,
            AcceptedOrderingTermsContentSha256 = null,
            AcceptedOrderingTermsContent = null,
            AcceptedOrderingTermsAtUtc = null,
            IdempotencyKey = input.IdempotencyKey,
            IdempotencyFingerprint = fingerprint,
            ConcurrencyStamp = Guid.NewGuid(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        // The validator returns its lines in REQUEST order (CatalogResolver
        // .ValidateAsync iterates request.Lines and appends in that order), so
        // validated and request lines pair by ordinal index (ORD-17 F-2).
        // Matching by (MenuItemId, VariantId) instead would snapshot the FIRST
        // matching request line's modifiers/notes onto every duplicate line.
        foreach (var (line, requestLine) in validation.Lines.Zip(input.Lines))
        {
            // Payload-first: names/deltas as priced. The menuById fallback
            // (payload-less validator) hard-fails a missing charged
            // item/variant/modifier exactly as before — never a silent drop.
            CatalogPublishedMenuItemReadDto? menuItem = null;
            if (line.ProductName is null
                && (menuById is null || !menuById.TryGetValue(line.MenuItemId, out menuItem)))
                return Fail<CreatedOrder?>("catalog.item_not_found",
                    "The order could not be validated against the published menu.", 400);
            string? variantName = line.VariantName;
            if (line.VariantId is { } vid && variantName is null)
            {
                variantName = menuItem?.Variants.FirstOrDefault(v => v.VariantId == vid)?.Name;
                if (variantName is null)
                    return Fail<CreatedOrder?>("catalog.variant_invalid",
                        "The order could not be validated against the published menu.", 400);
            }
            var item = new OrderItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                MenuItemId = line.MenuItemId,
                VariantId = line.VariantId,
                ProductName = line.ProductName ?? menuItem!.Name,
                VariantName = variantName,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                LineTotal = line.LineTotal,
                Notes = string.IsNullOrWhiteSpace(requestLine.Notes) ? null : requestLine.Notes.Trim(),
                // B-24: prep notes frozen in the same snapshot read.
                PrepNotes = line.PrepNotes ?? menuItem?.PrepNotes,
                // Q-03 (L12-05): price history frozen from the
                // validator's same read; kind mapped by name (the two
                // Contracts projects declare mirror enums).
                OriginalUnitPrice = line.OriginalUnitPrice,
                DiscountType = line.DiscountType switch
                {
                    CatalogDiscountType.Percentage => ProductDiscountType.Percentage,
                    CatalogDiscountType.FixedAmount => ProductDiscountType.FixedAmount,
                    _ => null,
                },
                DiscountValue = line.DiscountValue,
                SavingsAmount = line.SavingsAmount,
            };
            if (line.Modifiers is not null)
            {
                foreach (var modifier in line.Modifiers)
                {
                    item.Modifiers.Add(new OrderItemModifier
                    {
                        Id = Guid.NewGuid(),
                        OrderItemId = item.Id,
                        ModifierId = modifier.ModifierId,
                        ModifierName = modifier.ModifierName,
                        PriceDelta = modifier.PriceDelta,
                    });
                }
            }
            else
            {
                foreach (var modifierId in (requestLine.ModifierIds ?? Array.Empty<Guid>()).Distinct())
                {
                    var modifier = menuItem?.Modifiers.FirstOrDefault(m => m.ModifierId == modifierId);
                    if (modifier is null)
                        return Fail<CreatedOrder?>("catalog.modifier_invalid",
                            "The order could not be validated against the published menu.", 400);
                    item.Modifiers.Add(new OrderItemModifier
                    {
                        Id = Guid.NewGuid(),
                        OrderItemId = item.Id,
                        ModifierId = modifier.ModifierId,
                        ModifierName = modifier.Name,
                        PriceDelta = modifier.PriceDelta,
                    });
                }
            }
            // Deal (2026-12-15): the frozen composition from the SAME
            // validated line (fallback: the trusted published read)
            // snapshots onto the order line for the kitchen — the deal
            // price above is the only price; components carry no price.
            var dealComponents = line.DealComponents ?? menuItem?.DealComponents;
            if (dealComponents is not null)
            {
                var displayOrder = 0;
                foreach (var component in dealComponents)
                    item.DealComponents.Add(new OrderItemDealComponent
                    {
                        Id = Guid.NewGuid(),
                        OrderItemId = item.Id,
                        ComponentName = component.Name,
                        Quantity = component.Quantity,
                        DisplayOrder = displayOrder++,
                    });
            }
            order.Items.Add(item);
        }
        order.History.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            FromStatus = null,
            ToStatus = OrderStatus.PendingConfirmation,
            ActorUserId = input.ActorUserId,
            ActorKind = input.ActorKind,
            Reason = null,
            CreatedAtUtc = now,
        });

        // -- Numbered insert in ONE transaction (§14) ---------------------------
        // A-01 (D-131): the insert runs in a bounded retry loop (at most
        // ONE retry) for the customer-upsert race alone — two branches of
        // one tenant taking a first-ever order for the same phone in the
        // same instant, where the loser's save hits the customer unique
        // index. Every other outcome exits the loop on its first pass,
        // exactly as before.
        for (var attempt = 0; ; attempt++)
        {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            // D-121 review fix-up (L-1, N-1) + S-04 serialization: the
            // session link is re-validated INSIDE the placement
            // transaction, immediately before the insert — and now
            // SERIALIZED against request-bill/close/cancel, which a
            // bare re-read under READ COMMITTED could not guarantee
            // (close could commit between this read and the insert,
            // or read the orders before the insert and close over
            // it). Two arbitrators, one winner:
            //  1. the per-session advisory lock (PostgreSQL), taken
            //     here before the re-read and by every staff
            //     transition before its fresh reload + settled check;
            //  2. the session row's ConcurrencyStamp version touch
            //     staged below in THIS transaction on every provider:
            //     if a transition committed first, this update's
            //     version predicate matches nothing and the save
            //     answers session_not_open; if placement commits
            //     first, the transition's save conflicts and staff
            //     reload to see the live unsettled order.
            // The read is tracked (the touch needs the row) under an
            // explicit tenant — IgnoreQueryFilters + TenantId ==
            // input.TenantId, the FindByIdempotencyKeyAsync pattern
            // this method already uses, so it works identically on
            // the staff plane (ambient tenant) and the public QR
            // plane (no ambient tenant) while still requiring the
            // session to belong to the order's tenant. The check is
            // also REFERENTIAL (N-1): the session must exist, sit on
            // the input's branch, and — when the input carries a
            // table — sit on that table. Any failure answers
            // orders.session_not_open (409) before any row is
            // written; the QR caller maps it to the plain
            // orders.table_not_open, the staff path surfaces it.
            if (input.TableSessionId is { } sessionId)
            {
                await TakeTableSessionLockAsync(sessionId, ct);
                var session = await _db.TableSessions.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == input.TenantId && x.Id == sessionId, ct);
                if (session is null || session.Status != TableSessionStatus.Open
                    // D-126 (B-14): a past-expiry session is not open, even
                    // if no touch has lazily cancelled it yet.
                    || (session.ExpiresAtUtc is { } expires && expires <= UtcNow)
                    || session.BranchId != input.BranchId
                    || (input.TableId is { } tableId && session.TableId != tableId))
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return Fail<CreatedOrder?>("orders.session_not_open",
                        "Orders can only be added to an open table session.", 409);
                }
                // S-04 version touch: rotate the stamp in the same
                // save as the order insert (see above). A staff
                // member holding the pre-order stamp gets the honest
                // concurrency conflict and reloads over the new round.
                session.ConcurrencyStamp = Guid.NewGuid();
                session.UpdatedAtUtc = now;
            }
            // Consent TOCTOU re-check, inside the creation transaction
            // immediately before insert: re-read the CURRENT published
            // Ordering Terms (pointer target) and re-compare the client's
            // stated acceptance/hash. The per-store/kind advisory lock —
            // the same key Store's publish/unpublish/restore take — means
            // no publication change can commit between this re-read and
            // the order insert on PostgreSQL. A publish/unpublish that
            // landed mid-funnel (including first terms appearing, or
            // ticked terms being withdrawn) refuses terms_changed; the
            // snapshot below is stamped from THIS read, never the stale
            // early one. Idempotent replays returned earlier and never
            // reach here, so replay semantics are unchanged.
            if (input.TermsConsent is { } consent)
            {
                await TakeCustomerPolicyLockAsync(input.StoreId, ct);
                var currentTerms = await _orderingTerms.GetPublishedOrderingTermsAsync(
                    input.TenantId, input.StoreId, ct);
                var refusal = currentTerms switch
                {
                    null when !string.IsNullOrWhiteSpace(consent.AcceptedContentSha256)
                        => ("orders.terms_changed",
                            "The Ordering Terms changed. Review the current terms and agree again.", 409),
                    not null when !string.Equals(consent.AcceptedContentSha256,
                            currentTerms.ContentSha256, StringComparison.OrdinalIgnoreCase)
                        => ("orders.terms_changed",
                            "The Ordering Terms changed. Review the current terms and agree again.", 409),
                    not null when !consent.Accepted
                        => ("orders.terms_acceptance_required",
                            "Please agree to the store's current Ordering Terms before placing your order.", 400),
                    _ => ((string, string, int)?)null,
                };
                if (refusal is { } termsRefusal)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return Fail<CreatedOrder?>(termsRefusal.Item1, termsRefusal.Item2, termsRefusal.Item3);
                }
                order.AcceptedOrderingTermsVersionId = currentTerms?.VersionId;
                order.AcceptedOrderingTermsVersion = currentTerms?.Version;
                order.AcceptedOrderingTermsContentSha256 = currentTerms?.ContentSha256;
                order.AcceptedOrderingTermsContent = currentTerms?.Content;
                // Placement-time acceptance stamp (not tick time).
                order.AcceptedOrderingTermsAtUtc = currentTerms is null ? null : now;
            }
            order.OrderNumber = await AllocateOrderNumberAsync(input, now, ct);
            _db.Orders.Add(order);
            // D-119 (F3): the staff NewOrder notification is staged in the
            // SAME placement transaction — order and notification commit
            // together or not at all (the TenantAlert discipline, D-044).
            // An idempotent replay returns earlier and never reaches here,
            // so a replay never duplicates the notification.
            StageNotification(order, OrderNotificationKind.NewOrder);
            // A-01 (D-131): the customer upsert rides the SAME placement
            // transaction, beside the notification — load-or-create the
            // customer for this order's (tenant, normalized phone),
            // maintain its counters, capture the delivery address, and
            // link order.CustomerId before the save. A replay never
            // reaches here, so it never double-counts.
            await UpsertCustomerForOrderAsync(order, ct);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            // Delivery job (extraction): created idempotently right after
            // the order commits, so rider assignment before Ready works
            // exactly as before. A crash between the two writes heals on
            // the idempotent replay below (and assign/transition
            // load-or-create in Delivery).
            if (input.OrderType == OrderType.Delivery)
            {
                await EnsureDeliveryJobNonFatalAsync(input.TenantId, order.Id, input.BranchId, ct);
                await EnsureCodNonFatalAsync(input.TenantId, order.Id, input.BranchId,
                    order.Total, order.Currency, ct);
            }
            return OrdersResult<CreatedOrder?>.Success(new CreatedOrder(order.Id, publicAccessToken));
        }
        catch (DbUpdateConcurrencyException ex) when (input.TableSessionId is not null
            && ex.Entries.Any(e => e.Entity is TableSession))
        {
            // S-04: a staff transition (request-bill/close/cancel,
            // waiter assignment, lazy expiry) committed between the
            // session re-read and this save — the version touch
            // matched nothing, so the whole placement (order,
            // notification, customer upsert) rolls back with it.
            // Placement lost the race; exactly one winner stands.
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            return Fail<CreatedOrder?>("orders.session_not_open",
                "Orders can only be added to an open table session.", 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost the insert race: re-read and mirror the §14 semantics — the
            // winner's row decides replay vs conflict.
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            var winner = await FindByIdempotencyKeyAsync(input.TenantId, input.IdempotencyKey, ct);
            if (winner is not null)
            {
                if (winner.IdempotencyFingerprint == fingerprint
                    && winner.OrderType == OrderType.Delivery)
                {
                    await EnsureDeliveryJobNonFatalAsync(input.TenantId, winner.Id, winner.BranchId, ct);
                    await EnsureCodNonFatalAsync(input.TenantId, winner.Id, winner.BranchId,
                        winner.Total, winner.Currency, ct);
                }
                if (winner.IdempotencyFingerprint != fingerprint)
                    return Fail<CreatedOrder?>("orders.idempotency_conflict",
                        "Idempotency key was already used with different order details.", 409);
                // S-01: same rotate-on-exact-replay as the pre-check —
                // the race loser's response carries the live token.
                var winnerToken = input.IssuePublicAccessToken
                    ? await RotatePublicAccessTokenAsync(winner.Id, ct)
                    : null;
                return OrdersResult<CreatedOrder?>.Success(new CreatedOrder(winner.Id, winnerToken));
            }
            // A-01 (D-131): no idempotency winner, but the violation was
            // the customer unique index — a concurrent first order for
            // the same phone at another branch won the customer insert.
            // The customer row now exists, so ONE retry takes the
            // upsert's update path; the retry is safe because the
            // number allocation and the idempotency semantics re-run
            // inside the new transaction exactly as on a first pass.
            // A second failure propagates as before.
            if (attempt == 0
                && await IsCustomerUniqueRaceAsync(ex, input.TenantId, order.CustomerPhone, ct))
                continue;
            throw;
        }
        }
    }

    /// <summary>Per-store OrderingTerms advisory lock (PostgreSQL only),
    /// shared with Store's publish/unpublish/restore via
    /// <see cref="CustomerPolicyLockKeys"/>: placement's consent re-read
    /// and the order insert are serialized against publication changes.
    /// Lock order is session-then-policy here; no path takes them in the
    /// inverse order. Callers must already hold a transaction.</summary>
    private async Task TakeCustomerPolicyLockAsync(Guid storeId, CancellationToken ct)
    {
        if (!string.Equals(_db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal))
            return;
        var lockKey = CustomerPolicyLockKeys.ForStore(storeId, CustomerPolicyKind.OrderingTerms);
        await _db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", new object[] { lockKey }, ct);
    }

    /// <summary>
    /// Allocates the next per-branch per-day sequence inside the creation
    /// transaction: pg_advisory_xact_lock serializes allocators for the same
    /// (tenant, branch, day) on PostgreSQL; the counter row's PK and the
    /// UNIQUE (TenantId, OrderNumber) index are the backstops. The business
    /// date is the UTC date (branch-local dating is a later refinement — the
    /// sequence only needs to be unique and monotonic per day bucket).
    /// </summary>
    private async Task<string> AllocateOrderNumberAsync(CreationInput input, DateTime now, CancellationToken ct)
    {
        if (string.Equals(_db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal))
        {
            var lockKey = $"orders:number:{input.TenantId}:{input.BranchId}:{now:yyyyMMdd}";
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", new object[] { lockKey }, ct);
        }
        var businessDate = DateOnly.FromDateTime(now);
        var counter = await _db.OrderCounters.FirstOrDefaultAsync(
            x => x.TenantId == input.TenantId && x.BranchId == input.BranchId && x.BusinessDate == businessDate, ct);
        if (counter is null)
        {
            counter = new OrderCounter
            {
                TenantId = input.TenantId,
                BranchId = input.BranchId,
                BusinessDate = businessDate,
                LastSequence = 0,
            };
            _db.OrderCounters.Add(counter);
        }
        counter.LastSequence++;
        return $"DK-{input.BranchCode}-{now:yyyyMMdd}-{counter.LastSequence:D4}";
    }

    /// <summary>
    /// S-01: replaces an order's public access token with a fresh one and
    /// returns the plaintext. Used ONLY by the exact-replay paths (same
    /// idempotency key + same fingerprint — proof of placement), because
    /// hash-at-rest makes re-disclosing the original plaintext
    /// impossible. ExecuteUpdate, deliberately: rotation must not rotate
    /// the ConcurrencyStamp (a customer's retry must not invalidate a
    /// staff member's in-flight optimistic-concurrency write), and the
    /// update is a single-column credential swap with no other invariant.
    /// The previous token stops verifying the moment this commits.
    /// </summary>
    private async Task<string> RotatePublicAccessTokenAsync(Guid orderId, CancellationToken ct)
    {
        var token = PublicOrderAccessToken.Generate();
        var hash = PublicOrderAccessToken.Hash(token);
        await _db.Orders.IgnoreQueryFilters()
            .Where(x => x.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PublicAccessTokenHash, hash), ct);
        return token;
    }

    private async Task<Order?> FindByIdempotencyKeyAsync(Guid tenantId, string key, CancellationToken ct)
        => await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == key, ct);

    /// <summary>The detail fingerprint an idempotent replay must match (§14
    /// "same details"): a SHA-256 hex digest (64 lowercase chars) of the
    /// canonical detail string — branch, channel, type, customer, delivery
    /// fields, order notes and every line's item/variant/modifiers/quantity/
    /// notes, order-insensitive per line set. Only the digest is stored
    /// (ORD-17 F-1): the canonical string itself overflows the 200-char
    /// IdempotencyFingerprint column for a normal multi-line order and
    /// PostgreSQL rejected the insert (SQLSTATE 22001).</summary>
    private static string Fingerprint(CreationInput input, string normalizedPhone)
    {
        var lines = input.Lines
            .Select(l => $"{l.MenuItemId}:{l.VariantId}:{(l.ModifierIds is null ? "" : string.Join(",", l.ModifierIds.OrderBy(m => m)))}:{l.Quantity}:{l.Notes?.Trim() ?? ""}")
            .OrderBy(s => s, StringComparer.Ordinal);
        var canonical = string.Join("|",
            input.BranchId, input.Channel, input.OrderType,
            input.CustomerName.Trim(), normalizedPhone,
            input.DeliveryAddress?.Trim() ?? "", input.DeliveryInstructions?.Trim() ?? "",
            input.Notes?.Trim() ?? "",
            // D-118: the client-supplied discount is part of "the same
            // details" — a replay that changes it is a key reuse, not a
            // replay. Tax and fee are NOT fingerprinted: they are
            // server-derived from settings, exactly like prices.
            input.DiscountType, input.DiscountValue, input.DiscountReason?.Trim() ?? "",
            // D-120: the client-supplied delivery coordinates are part of
            // "the same details" too (the D-118 discount precedent) — a
            // replay that moves the delivery location is a key reuse, not
            // a replay. The computed distance is NOT fingerprinted: it is
            // server-derived, exactly like prices and tax.
            input.DeliveryLatitude, input.DeliveryLongitude,
            // D-121: the session link is part of "the same details" too —
            // the same key replayed against a DIFFERENT session is a key
            // reuse, not a replay.
            input.TableSessionId, input.TableId,
            // D-125 (B-07): the stated payment intent is client-supplied,
            // so it is part of "the same details" too (the D-118/D-120
            // precedent) — a replay that changes how the customer says
            // they will pay is a key reuse, not a replay.
            input.PaymentIntent,
            string.Join(";", lines));
        // S-05 (L5-05): the dine-in guest fix + location status are
        // deliberately NOT fingerprinted. The previous segment put
        // exact latitude/longitude/accuracy into this unsalted
        // SHA-256, so a database reader could brute-force the small
        // branch-area search space and recover the guest's precise
        // fix — breaching the binding "precise coordinates not
        // retained" rule — and ordinary GPS jitter turned a
        // legitimate retry into idempotency_conflict. The
        // verification verdict is server-derived (like price/tax,
        // already excluded); only policy + outcome + rounded
        // accuracy are snapshotted on the order. A replay differing
        // only in fix/status is the same order and dedupes (and
        // rotates the S-01 token); a materially different order
        // still conflicts on the details above. Pre-S-05
        // location-bearing fingerprints are scrubbed by migration
        // 20261217153000_ScrubDineInLocationIdempotencyFingerprints.
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>The duplicate-detection hash (D-126, B-15): a SHA-256 hex
    /// digest of the duplicate canonical string — branch, normalized phone
    /// and the order-insensitive line set (item/variant/modifiers/quantity,
    /// the Fingerprint line encoding) — deliberately NARROWER than the
    /// idempotency fingerprint: a re-order with a different name, notes or
    /// channel is still the same duplicate suspect, while a changed line
    /// set is not.</summary>
    private static string DuplicateHash(CreationInput input, string normalizedPhone)
    {
        var lines = input.Lines
            .Select(l => $"{l.MenuItemId}:{l.VariantId}:{(l.ModifierIds is null ? "" : string.Join(",", l.ModifierIds.OrderBy(m => m)))}:{l.Quantity}")
            .OrderBy(s => s, StringComparer.Ordinal);
        var canonical = string.Join("|", input.BranchId, normalizedPhone, string.Join(";", lines));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>Order-size caps (D-115, N-17): per-module copy of the caps
    /// Catalog's validator enforces (CatalogResolver.MaxOrderLines /
    /// MaxLineQuantity) — 100 lines, 1,000 units per line.</summary>
    // Internal since FluentValidation Stage 4: the Orders validators mirror
    // these caps (OrderLineRequestValidator and the placement validators), so
    // the boundary value can never diverge between the two.
    internal const int MaxOrderLines = 100;
    internal const int MaxLineQuantity = 1000;

    /// <summary>Channel mapping (design §8): WhatsApp provenance checks the
    /// WhatsAppOrdering applicability; Website/Staff check Takeaway, or Delivery
    /// when the order type is Delivery. A Delivery order type ADDITIONALLY
    /// checks the Delivery legs in CreateOrderAsync (D-115, N-03), whatever
    /// the provenance.
    /// WalkIn (D-115, N-07): a WalkIn order is a counter sale — the customer
    /// is physically at the branch and is handed the order there, which IS
    /// the Takeaway fulfilment shape (AwaitingPickup → HandedOver, the same
    /// terminal fulfillment). It is therefore eligibility-checked against
    /// the Takeaway legs deliberately, NOT as a dine-in proxy.
    /// DineIn (D-121, F5 — AMENDS D-004): a DineIn order type maps to the
    /// DineIn legs (single-channel, unlike Delivery's dual leg): the
    /// ordering.dine_in entitlement ∧ the branch DineIn flag ∧ open, and
    /// Catalog item DineIn applicability. The mapping is checked BEFORE the
    /// WhatsApp branch — a WhatsApp dine-in order never reaches here (the
    /// staff plane requires Channel == Staff for session orders, and the
    /// generic staff create rejects DineIn outright; the customer path is
    /// the QR add, Channel == Website).</summary>
    private static BranchChannel BranchChannelFor(OrderChannel channel, OrderType type)
        => type == OrderType.DineIn
            ? BranchChannel.DineIn
            : channel == OrderChannel.WhatsApp
                ? BranchChannel.WhatsAppOrdering
                : type == OrderType.Delivery ? BranchChannel.Delivery : BranchChannel.Takeaway;

    private static CatalogChannel CatalogChannelFor(BranchChannel channel) => channel switch
    {
        BranchChannel.DineIn => CatalogChannel.DineIn,
        BranchChannel.Delivery => CatalogChannel.Delivery,
        BranchChannel.WhatsAppOrdering => CatalogChannel.WhatsAppOrdering,
        _ => CatalogChannel.Takeaway,
    };

    /// <summary>E-09: name the real eligibility leg instead of one
    /// remedy-blind refusal. Staff plane (trusted): distinct codes —
    /// orders.channel_not_in_plan / orders.channel_switched_off /
    /// orders.branch_closed — and a plain sentence naming every failed
    /// leg, so staff know whether to fix the plan, switch the channel
    /// on, or wait for opening. Public plane: the closed leg is distinct
    /// (orders.branch_closed with the next opening in branch time — the
    /// customer already addressed this branch and its open state is
    /// already public, so this is no existence oracle), while the
    /// entitlement/configuration legs stay collapsed into
    /// orders.channel_not_eligible so plan state never leaks publicly;
    /// that code now passes through to the customer as the truthful
    /// "cannot take this kind of order" instead of a fake not-found.
    /// A null verdict (composition failure) keeps the generic refusal.</summary>
    private OrdersResult<T> EligibilityRefusal<T>(
        BranchChannelEligibilityDto? eligibility, BranchChannel channel, bool staffPlane)
    {
        if (eligibility is null)
            return Fail<T>("orders.channel_not_eligible",
                "This branch cannot accept orders for this channel right now.", 409);
        // Delivery-channel pause (2027-01-02): every other leg passes
        // and only the pause stops delivery — say exactly that, on
        // both planes (the pause is already public on the branch
        // profile). Pickup/dine-in never reach this branch.
        if (channel == BranchChannel.Delivery && eligibility.DeliveryPaused
            && eligibility.IsEntitled && eligibility.IsConfigured && eligibility.IsOpen)
            return Fail<T>("orders.delivery_paused",
                "Delivery is paused at this branch. Pickup is available.", 409);
        var channelName = channel switch
        {
            BranchChannel.DineIn => "Dine-in ordering",
            BranchChannel.Delivery => "Delivery",
            BranchChannel.WhatsAppOrdering => "WhatsApp ordering",
            _ => "Takeaway ordering",
        };
        var closedWords = eligibility.NextOpeningUtc is { } opens
            ? $"This branch is closed now. It opens {OpensAtWords(opens, eligibility.Timezone)}."
            : "This branch is closed now.";
        if (!staffPlane)
        {
            return !eligibility.IsOpen && eligibility.IsEntitled && eligibility.IsConfigured
                ? Fail<T>("orders.branch_closed", closedWords, 409)
                : Fail<T>("orders.channel_not_eligible",
                    "This shop cannot take this kind of order right now. Please call the shop.", 409);
        }
        var legs = new List<string>();
        if (!eligibility.IsEntitled) legs.Add($"{channelName} is not in your plan.");
        if (!eligibility.IsConfigured) legs.Add($"{channelName} is switched off for this branch.");
        if (!eligibility.IsOpen) legs.Add(closedWords);
        var code = !eligibility.IsEntitled
            ? "orders.channel_not_in_plan"
            : !eligibility.IsConfigured
                ? "orders.channel_switched_off"
                : "orders.branch_closed";
        return Fail<T>(code, string.Join(" ", legs), 409);
    }

    /// <summary>"5:00 pm" today, "Mon 9:00 am" another day — always in the
    /// branch's timezone (E-10), never the server's or the device's.
    /// Falls back to UTC only when the zone cannot be resolved.</summary>
    private string OpensAtWords(DateTime nextOpeningUtc, string? timezone)
    {
        var zone = timezone is not null
            && TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out var found)
            ? found : TimeZoneInfo.Utc;
        var openingLocal = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(nextOpeningUtc, DateTimeKind.Utc), zone);
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone);
        var hour = openingLocal.Hour % 12 == 0 ? 12 : openingLocal.Hour % 12;
        var time = $"{hour}:{openingLocal.Minute:00} {(openingLocal.Hour >= 12 ? "pm" : "am")}";
        return openingLocal.Date == nowLocal.Date
            ? time
            : $"{openingLocal.DayOfWeek.ToString()[..3]} {time}";
    }

    // ---------------------------------------------------------------------------
    // Reads
    // ---------------------------------------------------------------------------

    public async Task<OrdersPage<OrderSummaryDto>> ListOrdersAsync(OrderListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null)
            return new OrdersPage<OrderSummaryDto>(Array.Empty<OrderSummaryDto>(), 1, 0, 0);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var q = ApplyListFilters(_db.Orders.AsNoTracking().AsQueryable(), query);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        var totalCount = await q.CountAsync(ct);
        // OldestFirst is the work-queue read: the page itself must hold
        // the longest-waiting orders (sorting a newest-first page in
        // the client hides them past one page). (CreatedAtUtc, Id) is
        // a stable total order both ways; the existing
        // (TenantId, OrderStatus, CreatedAtUtc) / (TenantId, BranchId,
        // CreatedAtUtc) indexes serve either direction, so no new
        // index/migration. Permission, tenant filter and authorized-
        // branch intersection above are unchanged by the sort.
        var ordered = query.OldestFirst
            ? q.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            : q.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id);
        var rows = await ordered
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OrderSummaryDto(x.Id, x.OrderNumber, x.BranchId, x.Channel, x.OrderType,
                x.OrderStatus, x.PaymentStatus, x.FulfillmentStatus, x.CustomerName,
                x.Total, x.Currency, x.AmountPaid, x.CreatedAtUtc, null,
                x.UpdatedAtUtc, x.ConcurrencyStamp, x.TableNameSnapshot))
            .ToListAsync(ct);
        return new OrdersPage<OrderSummaryDto>(await EnrichSummariesAsync(CurrentTenantId.Value, rows, ct), page, pageSize, totalCount);
    }

    /// <summary>Incremental polling feed: bounded (100), branch-scoped
    /// exactly like the list, ordered by (changed-at, Id) so the cursor
    /// is stable. A null/invalid cursor seeds at server-now with no
    /// items — a fresh screen never replays history or toasts old orders.
    /// Clients dedupe by Id+status; the 60s list reconciler covers any
    /// same-microsecond seed edge.</summary>
    public async Task<OrdersResult<OrderChangesDto>> GetOrderChangesAsync(
        string? cursor = null, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderChangesDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var now = UtcNow;
        if (!TryParseCursor(cursor, out var sinceUtc, out var afterId))
            return OrdersResult<OrderChangesDto>.Success(new OrderChangesDto(
                Array.Empty<OrderSummaryDto>(), EncodeCursor(now, new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff")), now, false));
        var q = _db.Orders.AsNoTracking().AsQueryable();
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        var rows = await q
            .Where(x => (x.UpdatedAtUtc ?? x.CreatedAtUtc) > sinceUtc
                || ((x.UpdatedAtUtc ?? x.CreatedAtUtc) == sinceUtc && x.Id.CompareTo(afterId) > 0))
            .OrderBy(x => x.UpdatedAtUtc ?? x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(101)
            .Select(x => new OrderSummaryDto(x.Id, x.OrderNumber, x.BranchId, x.Channel, x.OrderType,
                x.OrderStatus, x.PaymentStatus, x.FulfillmentStatus, x.CustomerName,
                x.Total, x.Currency, x.AmountPaid, x.CreatedAtUtc, null,
                x.UpdatedAtUtc, x.ConcurrencyStamp, x.TableNameSnapshot))
            .ToListAsync(ct);
        var hasMore = rows.Count > 100;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var enriched = await EnrichSummariesAsync(CurrentTenantId!.Value, rows, ct);
        var next = rows.Count > 0
            ? EncodeCursor(rows[^1].UpdatedAtUtc ?? rows[^1].CreatedAtUtc, rows[^1].Id)
            : cursor;
        return OrdersResult<OrderChangesDto>.Success(
            new OrderChangesDto(enriched, next, now, hasMore));
    }

    private static string EncodeCursor(DateTime utc, Guid id)
        => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{utc.Ticks}:{id:N}"));

    private static bool TryParseCursor(string? cursor, out DateTime sinceUtc, out Guid afterId)
    {
        sinceUtc = default;
        afterId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(cursor)) return false;
        try
        {
            var raw = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var parts = raw.Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(parts[1], "N", out afterId))
                return false;
            sinceUtc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public async Task<OrdersResult<OrderStatusCountsDto>> GetOrderCountsAsync(
        Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderStatusCountsDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var q = _db.Orders.AsNoTracking().AsQueryable();
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        var grouped = await q.GroupBy(x => x.OrderStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        int Of(OrderStatus status) => grouped.FirstOrDefault(g => g.Status == status)?.Count ?? 0;
        var needsCheck = await q.CountAsync(x =>
            (x.SuspiciousReasons != null || x.IsPossibleDuplicate)
            && x.OrderStatus != OrderStatus.Completed
            && x.OrderStatus != OrderStatus.Rejected
            && x.OrderStatus != OrderStatus.Cancelled
            && !_db.SuspiciousReviews.Any(r => r.OrderId == x.Id), ct);
        return OrdersResult<OrderStatusCountsDto>.Success(new OrderStatusCountsDto(
            Of(OrderStatus.PendingConfirmation), Of(OrderStatus.Confirmed),
            Of(OrderStatus.Preparing), Of(OrderStatus.Ready),
            Of(OrderStatus.Completed), Of(OrderStatus.Rejected),
            Of(OrderStatus.Cancelled), needsCheck));
    }

    public async Task<OrdersResult<OrderDetailDto>> GetOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: false, ct);
        if (order is null)
            return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderDetailDto>(order.BranchId, OrdersPermissionNames.View, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        return OrdersResult<OrderDetailDto>.Success(await ProjectDetailAsync(order, ct));
    }

    /// <summary>The ONE OrderListQuery filter application (design §10): the
    /// tenant list, the platform-support list (D-127, B-17) and the CSV
    /// export (D-127, B-19) all run over exactly these predicates, so a
    /// filter means the same thing on every surface that accepts it.</summary>
    private IQueryable<Order> ApplyListFilters(IQueryable<Order> q, OrderListQuery query)
    {
        if (query.Status is { } status) q = q.Where(x => x.OrderStatus == status);
        // A-04 (D-130): the payment-status leg — "unpaid bills" is the
        // list (and, through this shared method, the export) filtered
        // to PaymentStatus.Unpaid.
        if (query.PaymentStatus is { } paymentStatus) q = q.Where(x => x.PaymentStatus == paymentStatus);
        // MVP-04 Needs-check queue: flagged, not yet checked, still live.
        // A checked or finished order leaves the queue; its flag + check
        // history remain on the detail.
        if (query.NeedsCheck == true)
            q = q.Where(x => (x.SuspiciousReasons != null || x.IsPossibleDuplicate)
                && x.OrderStatus != OrderStatus.Completed
                && x.OrderStatus != OrderStatus.Rejected
                && x.OrderStatus != OrderStatus.Cancelled
                && !_db.SuspiciousReviews.Any(r => r.OrderId == x.Id));
        if (query.Channel is { } channel) q = q.Where(x => x.Channel == channel);
        if (query.OrderType is { } type) q = q.Where(x => x.OrderType == type);
        if (query.BranchId is { } branchId) q = q.Where(x => x.BranchId == branchId);
        if (query.FromUtc is { } from) q = q.Where(x => x.CreatedAtUtc >= from);
        if (query.ToUtc is { } to) q = q.Where(x => x.CreatedAtUtc <= to);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            // Customer phones are stored normalized to E.164 (D-044/Q-16),
            // while staff naturally search the local spelling. When the
            // whole search term is a valid mobile, match both spellings;
            // otherwise phoneSearch falls back to the raw term.
            var phoneSearch = PhoneNumbers.Normalize(search) ?? search;
            // MVP-16: search by customer name and table too.
            q = q.Where(x => x.OrderNumber.Contains(search) || x.CustomerPhone.Contains(search)
                || x.CustomerPhone.Contains(phoneSearch)
                || x.CustomerName.Contains(search)
                || (x.TableNameSnapshot != null && x.TableNameSnapshot.Contains(search)));
        }
        return q;
    }

    // ---------------------------------------------------------------------------
    // Receipt (D-119, F2): a read model over the frozen snapshots — no new
    // table, no recomputation. Branch/store display identity comes through
    // Store's resolver contracts, never Store's DbContext.
    // ---------------------------------------------------------------------------

    public async Task<OrdersResult<OrderReceiptDto>> GetReceiptAsync(Guid orderId, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderReceiptDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: false, ct);
        if (order is null)
            return Fail<OrderReceiptDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderReceiptDto>(order.BranchId, OrdersPermissionNames.View, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        var branch = await _branches.GetBranchAsync(order.TenantId, order.BranchId, ct);
        var store = await _stores.GetStoreByTenantAsync(order.TenantId, ct);
        // Printer module MVP: the branch's current display identity for
        // the printed bill (logo/phones/address/timezone), through
        // Store's narrow staff-scoped resolver. Null (unwired/foreign)
        // prints those lines absent — never invented.
        var identity = await _branches.GetBranchReceiptIdentityAsync(order.TenantId, order.BranchId, ct);
        return OrdersResult<OrderReceiptDto>.Success(new OrderReceiptDto(
            // Snapshot-first (printer module MVP): the branch name AS
            // SOLD, so a reprint after a rename matches the original;
            // the live name is only the pre-snapshot fallback.
            order.Id, order.OrderNumber, order.BranchId,
            order.BranchNameSnapshot ?? branch?.Name ?? string.Empty,
            store?.Slug ?? string.Empty, order.Channel, order.OrderType,
            order.OrderStatus, order.PaymentStatus, await ComposedFulfillmentAsync(order, ct),
            order.CustomerName, order.CustomerPhone, order.DeliveryAddress, order.Notes,
            order.Items.Select(ProjectItem).ToArray(),
            order.Subtotal, order.DiscountType, order.DiscountValue, order.DiscountAmount, order.DiscountReason,
            order.TaxRatePercent, order.TaxAmount,
            order.ServiceChargeRatePercent, order.ServiceChargeAmount,
            order.DeliveryCharge, order.Total, order.Currency,
            order.AmountPaid, order.AmountRefunded,
            order.Total - (order.AmountPaid - order.AmountRefunded),
            order.CreatedAtUtc,
            order.Payments.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
                .Select(p => new OrderPaymentDto(p.Id, p.OrderId, p.Method, p.Amount, p.Status,
                    p.RecordedByUserId, p.Reference, p.CreatedAtUtc)).ToArray(),
            order.PaymentIntent,
            await ResolveTableNameAsync(order, ct),
            // Printer module MVP, appended: store name snapshot-first
            // (live name only as the pre-snapshot fallback), section
            // and delivery instructions from the order snapshots, then
            // the branch display identity resolved above.
            order.StoreNameSnapshot ?? store?.Name,
            order.SectionNameSnapshot,
            order.DeliveryInstructions,
            identity?.StoreLogoUrl,
            identity?.StorePhone,
            identity?.BranchPhone,
            identity?.BranchAddress,
            identity?.BranchTimezone));
    }

    /// <summary>The kitchen queue cap (ORD-17 F-8): the oldest 100 live
    /// orders — a kitchen display never pages beyond that, and an unbounded
    /// read must not grow with a stuck backlog.</summary>
    internal const int KitchenQueueCap = 100;

    public async Task<OrdersResult<KitchenQueueDto>> GetKitchenQueueAsync(Guid branchId, CancellationToken ct = default)
    {
        if (await GuardAsync<KitchenQueueDto>(OrdersPermissionNames.KitchenView, fresh: false, ct) is { } guard)
            return guard;
        if (await GuardBranchAsync<KitchenQueueDto>(branchId, OrdersPermissionNames.KitchenView, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        var live = _db.Orders.AsNoTracking()
            .Where(x => x.BranchId == branchId
                && (x.OrderStatus == OrderStatus.Confirmed || x.OrderStatus == OrderStatus.Preparing));
        // B7: the truncation signal — the full live count beside the capped
        // page, so orders behind the cap are visible as a number, never
        // silently hidden.
        var total = await live.CountAsync(ct);
        var rows = await live
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(KitchenQueueCap)
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.Items).ThenInclude(i => i.DealComponents)
            // PERF-14: split query — one join would multiply order columns
            // by items x modifiers on this 30s-polled queue (cap 100).
            .AsSplitQuery()
            .ToListAsync(ct);
        // The kitchen projection is need-to-know: item snapshots and the
        // customer name only — no payment data, no phone, no address.
        var liveTableNames = await LiveTableNamesAsync(
            rows.FirstOrDefault()?.TenantId ?? Guid.Empty,
            rows.Where(o => o.TableNameSnapshot is null).Select(o => o.TableId), ct);
        var queue = rows.Select(o => new KitchenOrderDto(
            o.Id, o.OrderNumber, o.OrderType, o.OrderStatus, o.CustomerName, o.Notes, o.CreatedAtUtc,
            o.Items.Select(ProjectItem).ToArray(),
            o.TableNameSnapshot
                ?? (o.TableId is { } kitchenTableId
                    && liveTableNames.TryGetValue(kitchenTableId, out var kitchenName)
                    ? kitchenName : null))).ToArray();
        return OrdersResult<KitchenQueueDto>.Success(new KitchenQueueDto(
            queue, total, total > queue.Length, KitchenQueueCap));
    }

    public async Task<OrdersResult<OrderSummaryReportDto>> GetOrderSummaryAsync(
        DateTime fromUtc, DateTime toUtc, Guid? branchId = null, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderSummaryReportDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        if (!await HasCustomersReportsAccessAsync(fresh: false, tenantOnly: false, ct))
            return Fail<OrderSummaryReportDto>(ForbiddenCode, ForbiddenMessage, 403);
        // B7: the summary takes the reports' range guard — it was the one
        // unguarded range read (inverted / unbounded spans aggregated the
        // tenant's whole history). Same bounds, same failure.
        if (GuardReportRange<OrderSummaryReportDto>(fromUtc, toUtc) is { } range)
            return range;
        var q = _db.Orders.AsNoTracking()
            .Where(x => x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc <= toUtc);
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        if (await AuthorizedBranchesAsync(OrdersPermissionNames.View, ct) is { } authorized)
            q = q.Where(x => authorized.Contains(x.BranchId));
        // FQA-019: ONE grouped aggregate query replaces the previous 17
        // sequential aggregates (count + 3 group-bys + 13 sums/first-row)
        // that each rescanned this same filtered set — at 250k orders the
        // 180-day dashboard summary paid ~2.4s of repeated scans, ~11x the
        // 7-day cost, as a noisy neighbour on every other tenant.
        // Aggregation still happens IN THE DATABASE (D-115 N-22): at most
        // statuses × channels × types rows (7×3×4 = 84) come back, never
        // order rows. The group key carries OrderStatus, so every figure
        // the old queries computed over a status-defined subset (Completed
        // sales/breakouts, live collected/outstanding, dead held cash, the
        // due/unfinished split) derives exactly from the plain per-group
        // column sums below — the subsets partition the groups and decimal
        // addition/subtraction is exact, so no figure moves by a paisa.
        // Deliberately NOT parallelised: one DbContext, one tenant/RLS
        // session, sequential by design.
        var groups = await q
            .GroupBy(x => new { x.OrderStatus, x.Channel, x.OrderType })
            .Select(g => new
            {
                g.Key.OrderStatus,
                g.Key.Channel,
                g.Key.OrderType,
                Count = g.Count(),
                Total = g.Sum(x => x.Total),
                AmountPaid = g.Sum(x => x.AmountPaid),
                AmountRefunded = g.Sum(x => x.AmountRefunded),
                Subtotal = g.Sum(x => x.Subtotal),
                DiscountAmount = g.Sum(x => x.DiscountAmount),
                TaxAmount = g.Sum(x => x.TaxAmount),
                DeliveryCharge = g.Sum(x => x.DeliveryCharge),
                ServiceChargeAmount = g.Sum(x => x.ServiceChargeAmount),
                // Currency rides along as the group's minimum (semantics
                // note at the report construction below).
                Currency = g.Min(x => x.Currency),
            })
            .ToListAsync(ct);

        var totalOrders = 0;
        var byStatus = new Dictionary<OrderStatus, int>();
        var byChannel = new Dictionary<OrderChannel, int>();
        var byType = new Dictionary<OrderType, int>();
        // Sales count Completed only; collected is recorded money, kept
        // distinct from order totals (design §10).
        decimal salesTotal = 0m, collected = 0m, outstanding = 0m;
        // D-115 (N-04c): cash collected on cancelled/rejected orders and
        // not yet refunded stays VISIBLE (held) instead of vanishing from
        // every money figure; refunds handed back are reported too.
        decimal heldOnCancelled = 0m, refunded = 0m;
        // D-118 (F1) + D-133 (A-05): the money breakouts over the SAME
        // Completed set SalesTotal counts, so the report reconciles:
        // SalesTotal == SubtotalTotal − DiscountAmountTotal
        // + TaxAmountTotal + ServiceChargeAmountTotal
        // + DeliveryChargeTotal.
        decimal subtotalTotal = 0m, discountTotal = 0m, taxTotal = 0m,
            deliveryChargeTotal = 0m, serviceChargeTotal = 0m;
        // MVP-14 due/unfinished split of OutstandingAmount.
        decimal outstandingDue = 0m, outstandingUnfinished = 0m;

        foreach (var g in groups)
        {
            totalOrders += g.Count;
            byStatus[g.OrderStatus] = byStatus.GetValueOrDefault(g.OrderStatus) + g.Count;
            byChannel[g.Channel] = byChannel.GetValueOrDefault(g.Channel) + g.Count;
            byType[g.OrderType] = byType.GetValueOrDefault(g.OrderType) + g.Count;
            refunded += g.AmountRefunded;
            var netCollected = g.AmountPaid - g.AmountRefunded;
            var balance = g.Total - netCollected;
            if (g.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected)
            {
                heldOnCancelled += netCollected;
                continue;
            }
            collected += netCollected;
            outstanding += balance;
            if (g.OrderStatus == OrderStatus.Completed)
            {
                salesTotal += g.Total;
                subtotalTotal += g.Subtotal;
                discountTotal += g.DiscountAmount;
                taxTotal += g.TaxAmount;
                deliveryChargeTotal += g.DeliveryCharge;
                serviceChargeTotal += g.ServiceChargeAmount;
                outstandingDue += balance;
            }
            else
            {
                outstandingUnfinished += balance;
            }
        }

        var report = new OrderSummaryReportDto(
            fromUtc, toUtc, branchId, totalOrders,
            byStatus, byChannel, byType,
            salesTotal, collected, outstanding,
            // Currency was previously an unordered FirstOrDefault over the
            // filtered set: an arbitrary row's currency when a range mixed
            // currencies (undefined behaviour — a tenant trades in one).
            // FQA-019 tightens it to a deterministic pick, the smallest
            // currency code present, from the per-group minima above.
            // Single-currency ranges (the only real case) are unchanged,
            // and the empty range still answers "PKR".
            groups.Select(g => g.Currency).Min(StringComparer.Ordinal) ?? "PKR",
            heldOnCancelled, refunded,
            SubtotalTotal: subtotalTotal,
            DiscountAmountTotal: discountTotal,
            TaxAmountTotal: taxTotal,
            DeliveryChargeTotal: deliveryChargeTotal,
            ServiceChargeAmountTotal: serviceChargeTotal,
            OutstandingDueAmount: outstandingDue,
            OutstandingUnfinishedAmount: outstandingUnfinished);
        return OrdersResult<OrderSummaryReportDto>.Success(report);
    }

    // ---------------------------------------------------------------------------
    // Transitions and fulfillment
    // ---------------------------------------------------------------------------

    public async Task<OrdersResult<OrderDetailDto>> TransitionAsync(
        Guid orderId, OrderTransitionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var isKitchenMove = request.TargetStatus is OrderStatus.Preparing or OrderStatus.Ready;
        var guard = isKitchenMove
            ? await GuardKitchenWriteAsync<OrderDetailDto>(ct)
            : await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Update, fresh: true, ct);
        if (guard is not null) return guard;

        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        // D-153: kitchen moves need kitchen.update or orders.update on this branch.
        var branchAllowed = isKitchenMove
            ? await BranchAllowedAsync(order.BranchId, OrdersPermissionNames.KitchenUpdate, fresh: true, ct)
              || await BranchAllowedAsync(order.BranchId, OrdersPermissionNames.Update, fresh: true, ct)
            : await BranchAllowedAsync(order.BranchId, OrdersPermissionNames.Update, fresh: true, ct);
        if (!branchAllowed) return Fail<OrderDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended) return suspended;
        if (request.ExpectedConcurrencyStamp is { } expected && expected != order.ConcurrencyStamp)
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);

        var from = order.OrderStatus;
        var to = request.TargetStatus;
        if (!OrderStatusTransitions.IsAllowed(from, to))
            return Fail<OrderDetailDto>("orders.invalid_transition",
                $"An order in {from} cannot move to {to}.", 409);
        // D-115 (N-04): collected money blocks a cancel/reject until it has
        // been handed back. Previously a fully-paid order could be cancelled
        // with the cash simply stranded (PaymentStatus.Refunded was never
        // assigned anywhere); now the refund path must run first, for the
        // full collected amount.
        if (to is OrderStatus.Cancelled or OrderStatus.Rejected
            && order.AmountPaid - order.AmountRefunded > 0)
            return Fail<OrderDetailDto>("orders.refund_required",
                "A refund for the full collected amount must be recorded before this order can be cancelled or rejected.", 409);
        if (OrderStatusTransitions.RequiresReason(from, to) && string.IsNullOrWhiteSpace(request.Reason))
            return Fail<OrderDetailDto>("orders.validation",
                "A reason is required for this transition.", 400);
        // Length guard (ORD-17 F-6), via OrderTransitionRequestValidator
        // (FluentValidation Stage 4) at the former check's position.
        if (await FirstValidationErrorAsync(_transitionValidator, request, ct) is { } transitionValidation)
            return Fail<OrderDetailDto>("orders.validation", transitionValidation, 400);
        if (to == OrderStatus.Completed)
        {
            // Delivery completion is Delivery-owned (job Delivered);
            // pickup completion keeps the HandedOver leg here.
            var fulfillmentDone = order.OrderType == OrderType.Delivery
                ? _delivery is not null && await _delivery.IsDeliveredAsync(order.TenantId, order.Id, ct)
                : order.FulfillmentStatus == FulfillmentStatus.HandedOver;
            if (!fulfillmentDone)
                return Fail<OrderDetailDto>("orders.invalid_transition",
                    "The order cannot complete before its fulfillment is finished.", 409);
            // D-149: a delivery order completes only once its COD cash is
            // collected (Payments lifecycle when wired; the order's own
            // net-paid state otherwise). Counter orders keep the existing
            // settle-at-counter behaviour.
            if (order.OrderType == OrderType.Delivery)
            {
                var collected = _cod is not null
                    ? await _cod.IsCollectedAsync(order.TenantId, order.Id, ct)
                    : order.AmountPaid - order.AmountRefunded >= order.Total;
                if (!collected)
                    return Fail<OrderDetailDto>("orders.cod_not_collected",
                        "Collect the cash on delivery before completing this order.", 409);
            }
        }

        order.OrderStatus = to;
        order.UpdatedAtUtc = UtcNow;
        order.ConcurrencyStamp = Guid.NewGuid();
        // D-119 (F3): a cancel notifies the staff inbox in the same save —
        // a cancel can hit a confirmed/preparing order other staff are
        // working. Rejected is deliberately not notified (see
        // OrderNotificationKind). This is the STAFF cancel; the customer
        // self-cancel (A-11, D-129) performs the same writes on the
        // public plane beside GetPublicOrderStatusAsync, with
        // ActorKind = Customer.
        if (to == OrderStatus.Cancelled)
            StageNotification(order, OrderNotificationKind.OrderCancelled);
        // MVP-15: rejected + ready join the staff inbox in the same save.
        if (to == OrderStatus.Rejected)
            StageNotification(order, OrderNotificationKind.OrderRejected);
        if (to == OrderStatus.Ready)
            StageNotification(order, OrderNotificationKind.OrderReady);
        var transitionAtUtc = UtcNow;
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            FromStatus = from,
            ToStatus = to,
            ActorUserId = ActorId,
            ActorKind = OrderActorKind.Staff,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            CreatedAtUtc = transitionAtUtc,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        }
        if (to is OrderStatus.Cancelled or OrderStatus.Rejected)
            await OnOrderCancelledNonFatalAsync(order.TenantId, order.Id, ct);
        if (to == OrderStatus.Completed)
            await OnOrderCompletedNonFatalAsync(order.TenantId, order.Id, transitionAtUtc, ct);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }

    public async Task<OrdersResult<OrderDetailDto>> AdvanceFulfillmentAsync(
        Guid orderId, AdvanceFulfillmentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderDetailDto>(order.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended) return suspended;
        if (request.ExpectedConcurrencyStamp is { } expected && expected != order.ConcurrencyStamp)
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        // Length guard (ORD-17 F-6), via AdvanceFulfillmentRequestValidator
        // (FluentValidation Stage 4) at the former check's position.
        if (await FirstValidationErrorAsync(_advanceFulfillmentValidator, request, ct) is { } fulfillmentValidation)
            return Fail<OrderDetailDto>("orders.validation", fulfillmentValidation, 400);
        // Pickup handover only: a delivery order's fulfilment advances
        // through the Delivery module (/delivery/orders/{id}/transition).
        // Fulfillment advances ONLY from Ready (design §8).
        if (order.OrderType == OrderType.Delivery
            || order.OrderStatus != OrderStatus.Ready
            || !OrderStatusTransitions.IsFulfillmentAdvanceAllowed(order.FulfillmentStatus, request.TargetStatus))
            return Fail<OrderDetailDto>("orders.invalid_transition",
                "Fulfillment cannot advance from its current state.", 409);
        var fromFulfillment = order.FulfillmentStatus;
        order.FulfillmentStatus = request.TargetStatus;
        order.UpdatedAtUtc = UtcNow;
        order.ConcurrencyStamp = Guid.NewGuid();
        // Fulfillment audit (D-124, B-05): EVERY fulfillment move — dispatch,
        // delivery, failed delivery, handover, retry — writes a history row
        // in the same save as the move itself, in the ONE history stream
        // (Kind = Fulfillment), carrying the actor, the timestamp and the
        // reason where one applies (a failed delivery's reason is the
        // record of why the delivery failed). Before B-05 these moves were
        // state-only: no actor, no timestamp, no proof anywhere.
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Kind = OrderHistoryKind.Fulfillment,
            FromStatus = order.OrderStatus,
            ToStatus = order.OrderStatus,
            FromFulfillmentStatus = fromFulfillment,
            ToFulfillmentStatus = request.TargetStatus,
            ActorUserId = ActorId,
            ActorKind = OrderActorKind.Staff,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            CreatedAtUtc = UtcNow,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        }
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }

    // ---------------------------------------------------------------------------
    // Payments (the ONLY path that moves PaymentStatus)
    // ---------------------------------------------------------------------------

    public async Task<OrdersResult<OrderDetailDto>> RecordPaymentAsync(
        Guid orderId, RecordOrderPaymentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.PaymentsConfirm, fresh: true, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderDetailDto>(order.BranchId, OrdersPermissionNames.PaymentsConfirm, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended) return suspended;

        // Request shape (FluentValidation Stage 4), via
        // RecordOrderPaymentRequestValidator at the former checks' position.
        // The dedicated orders.invalid_amount code is preserved exactly: an
        // Amount failure maps to it, key/reference failures to
        // orders.validation — chosen by the first error's property name.
        var paymentValidation = await _recordPaymentValidator.ValidateAsync(request, ct);
        if (!paymentValidation.IsValid)
        {
            var first = paymentValidation.Errors[0];
            return first.PropertyName == nameof(RecordOrderPaymentRequest.Amount)
                ? Fail<OrderDetailDto>("orders.invalid_amount", first.ErrorMessage, 400)
                : Fail<OrderDetailDto>("orders.validation", first.ErrorMessage, 400);
        }

        // D-149: cash only for new recordings, and a delivery order's
        // cash is collected through the Payments COD lifecycle
        // (POST /payments/cod/orders/{id}/collect), never this generic
        // counter path — one lifecycle, one ledger.
        if (request.Method != OrderPaymentMethod.Cash)
            return Fail<OrderDetailDto>("orders.payment_method_not_eligible",
                "Only cash payment can be recorded; there is no online or manual-transfer payment.", 409);
        if (order.OrderType == OrderType.Delivery)
            return Fail<OrderDetailDto>("orders.cod_collection_required",
                "Collect this delivery order's cash through the cash-on-delivery collection.", 409);

        var paymentCommit = false;
        return await OrderPaymentIdempotency.RunTenantKeyLockedAsync(
            _db, order.TenantId, request.IdempotencyKey, async () =>
        {
            paymentCommit = false;
            // Idempotent replay (§14, payments): same key + same payload
            // fingerprint returns the existing recording; same key +
            // different payload conflicts. P1: the key is tenant-scoped —
            // reuse on a different order of this tenant is a different
            // payload, never a second silent payment.
            var paymentFingerprint = OrderPaymentIdempotency.Fingerprint(
                order.TenantId, orderId, OrderPaymentIdempotency.PaymentKind,
                request.Amount, request.Method, request.Reference);
            var existingPayment = await FindPaymentByTenantKeyAsync(
                order.TenantId, request.IdempotencyKey, ct);
            if (existingPayment is not null)
                return existingPayment.OrderId == orderId
                    && existingPayment.Status == PaymentStatus.Paid
                    && OrderPaymentIdempotency.Matches(existingPayment, paymentFingerprint,
                        () => SamePaymentDetails(existingPayment, request))
                    ? OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct))
                    : Fail<OrderDetailDto>("orders.idempotency_conflict",
                        "Idempotency key was already used with different payment details.", 409);

            if (order.PaymentStatus == PaymentStatus.Paid && order.AmountPaid - order.AmountRefunded >= order.Total)
                return Fail<OrderDetailDto>("orders.payment_already_collected",
                    "This order has already been paid in full.", 409);
            if (order.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected)
                return Fail<OrderDetailDto>("orders.invalid_transition",
                    "A payment cannot be recorded against a cancelled or rejected order.", 409);

            // Outstanding is NET of refunds: money handed back on a live order
            // becomes collectable again (review M-1 follow-up, D-115).
            var outstanding = order.Total - (order.AmountPaid - order.AmountRefunded);
            if (request.Amount > outstanding)
                return Fail<OrderDetailDto>("orders.invalid_amount",
                    "The amount exceeds the order's outstanding balance.", 400);
            if (request.Amount < outstanding)
                return Fail<OrderDetailDto>("orders.invalid_amount",
                    "Partial payments are not supported; record the full outstanding balance.", 400);

            _db.OrderPayments.Add(new OrderPayment
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Method = request.Method,
                Amount = request.Amount,
                Status = PaymentStatus.Paid,
                RecordedByUserId = ActorId,
                Reference = string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
                IdempotencyKey = request.IdempotencyKey,
                IdempotencyFingerprint = paymentFingerprint,
                CreatedAtUtc = UtcNow,
            });
            order.AmountPaid += request.Amount;
            order.PaymentStatus = PaymentStatus.Paid;
            order.UpdatedAtUtc = UtcNow;
            order.ConcurrencyStamp = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
                paymentCommit = true;
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return Fail<OrderDetailDto>("orders.concurrency_conflict",
                    "The order was changed by someone else; reload and retry.", 409);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Lost the payment insert race: roll the aborted
                // transaction back, then re-read tenant-scoped and
                // mirror the replay rule.
                _db.ChangeTracker.Clear();
                await OrderPaymentIdempotency.RollbackCurrentAsync(_db, ct);
                var winner = await FindPaymentByTenantKeyAsync(
                    order.TenantId, request.IdempotencyKey, ct);
                if (winner is not null)
                    return winner.OrderId == orderId
                        && winner.Status == PaymentStatus.Paid
                        && OrderPaymentIdempotency.Matches(winner, paymentFingerprint,
                            () => SamePaymentDetails(winner, request))
                        ? OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(orderId, ct))
                        : Fail<OrderDetailDto>("orders.idempotency_conflict",
                            "Idempotency key was already used with different payment details.", 409);
                throw;
            }
            return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
        }, () => paymentCommit, ct);
    }

    /// <summary>
    /// Records a refund of money collected on an order (D-115, N-04): the
    /// standard counterpart of <see cref="RecordPaymentAsync"/>, following
    /// the same discipline — payments.confirm (fresh), append-only,
    /// idempotency-keyed (§14), D-100 money validation. The refund is stored
    /// as an OrderPayment row with Status = Refunded: that row is the audit
    /// record (amount, method, reference, acting user, timestamp), exactly
    /// as a collection row is. AmountRefunded accumulates; PaymentStatus
    /// becomes Refunded only when the full collected amount has been handed
    /// back. Refunding more than the un-refunded collected amount, or
    /// refunding an order with nothing collected, is refused — a double
    /// refund is impossible by construction.
    /// </summary>
    public async Task<OrdersResult<OrderDetailDto>> RefundPaymentAsync(
        Guid orderId, RefundOrderPaymentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.PaymentsConfirm, fresh: true, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderDetailDto>(order.BranchId, OrdersPermissionNames.PaymentsConfirm, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended) return suspended;

        // Request shape (FluentValidation Stage 4), via
        // RefundOrderPaymentRequestValidator at the former checks' position,
        // with the same dedicated-code mapping as the payment path: an
        // Amount failure is orders.invalid_amount, key/reference failures
        // are orders.validation.
        var refundValidation = await _refundPaymentValidator.ValidateAsync(request, ct);
        if (!refundValidation.IsValid)
        {
            var first = refundValidation.Errors[0];
            return first.PropertyName == nameof(RefundOrderPaymentRequest.Amount)
                ? Fail<OrderDetailDto>("orders.invalid_amount", first.ErrorMessage, 400)
                : Fail<OrderDetailDto>("orders.validation", first.ErrorMessage, 400);
        }

        var refundCommit = false;
        var refundHookNeeded = false;
        Guid? commissionRefundPaymentId = null;
        var refundResult = await OrderPaymentIdempotency.RunTenantKeyLockedAsync(
            _db, order.TenantId, request.IdempotencyKey, async () =>
        {
            refundCommit = false;
            refundHookNeeded = false;
            commissionRefundPaymentId = null;
            // Idempotent replay (§14, refunds): the (order, key) unique index
            // spans collections and refunds alike, so any existing row with this
            // key decides — a matching REFUND row replays; anything else is a
            // key reuse with different details.
            var refundFingerprint = OrderPaymentIdempotency.Fingerprint(
                order.TenantId, orderId, OrderPaymentIdempotency.RefundKind,
                request.Amount, request.Method, request.Reference);
            var existing = await FindPaymentByTenantKeyAsync(
                order.TenantId, request.IdempotencyKey, ct);
            if (existing is not null)
            {
                if (existing.OrderId != orderId
                    || existing.Status != PaymentStatus.Refunded
                    || !OrderPaymentIdempotency.Matches(existing, refundFingerprint,
                        () => SameRefundDetails(existing, request)))
                    return Fail<OrderDetailDto>("orders.idempotency_conflict",
                        "Idempotency key was already used with different payment details.", 409);
                // Replay also re-offers the COD reopen (L4 F-1): a first refund
                // whose hook was missed heals here instead of stranding the row.
                // Flagged, not run: the hook fires after the locked
                // transaction commits/rolls back, never inside it.
                refundHookNeeded = order.OrderType == OrderType.Delivery;
                commissionRefundPaymentId = existing.Id;
                return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
            }

            var refundable = order.AmountPaid - order.AmountRefunded;
            if (refundable <= 0)
                return Fail<OrderDetailDto>("orders.nothing_to_refund",
                    "This order has no collected amount left to refund.", 409);
            if (request.Amount > refundable)
                return Fail<OrderDetailDto>("orders.invalid_amount",
                    "The refund exceeds the collected amount that has not already been refunded.", 400);

            // Q-06 review: resolve the closed-session reopen BEFORE any
            // mutation. If a new live sitting already occupies the
            // table, reopening the old one to BillRequested would hit
            // the one-live-session-per-table unique index and roll the
            // whole refund back as a 500. Refuse plainly instead —
            // nothing recorded, staff close the new sitting first and
            // then record the refund (which reopens the old sitting).
            TableSession? refundSession = null;
            var reopeningClosedSession = false;
            if (order.TableSessionId is { } sessionId
                && order.Total - (order.AmountPaid - (order.AmountRefunded + request.Amount)) > 0)
            {
                refundSession = await _db.TableSessions.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == order.TenantId && x.Id == sessionId, ct);
                if (refundSession is { Status: TableSessionStatus.Closed })
                {
                    reopeningClosedSession = true;
                    if (await LiveSessionOccupiesTableAsync(order.TenantId, refundSession.TableId, refundSession.Id, ct))
                        return RefundTableOccupiedFail();
                }
            }

            var refundPaymentId = Guid.NewGuid();
            _db.OrderPayments.Add(new OrderPayment
            {
                Id = refundPaymentId,
                OrderId = order.Id,
                Method = request.Method,
                Amount = request.Amount,
                Status = PaymentStatus.Refunded,
                RecordedByUserId = ActorId,
                Reference = string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
                IdempotencyKey = request.IdempotencyKey,
                IdempotencyFingerprint = refundFingerprint,
                CreatedAtUtc = UtcNow,
            });
            order.AmountRefunded += request.Amount;
            if (order.AmountRefunded >= order.AmountPaid && order.AmountPaid > 0)
                order.PaymentStatus = PaymentStatus.Refunded;
            // Q-06 (L5-09): a refund that reopens a balance on a CLOSED
            // table session must not strand it invisibly — the sitting
            // returns to BillRequested (staff-visible, bill readable, no
            // new orders) until staff re-collect and close it again.
            // Same save as the refund, so the two never diverge. (The
            // occupied-table refusal above already ran; the save-race
            // leg is in the DbUpdateException catch below.)
            if (reopeningClosedSession && refundSession is not null)
            {
                refundSession.Status = TableSessionStatus.BillRequested;
                refundSession.BillRequestedAtUtc = UtcNow;
                refundSession.ClosedAtUtc = null;
                refundSession.ClosedByUserId = null;
                refundSession.UpdatedAtUtc = UtcNow;
                refundSession.ConcurrencyStamp = Guid.NewGuid();
            }
            order.UpdatedAtUtc = UtcNow;
            order.ConcurrencyStamp = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return Fail<OrderDetailDto>("orders.concurrency_conflict",
                    "The order was changed by someone else; reload and retry.", 409);
            }
            catch (DbUpdateException)
            {
                // Two known races land here: the idempotency-key insert
                // race (a winner refund row exists) and — Q-06 review —
                // a new sitting opening on the table between the
                // occupied pre-check and this save, so reopening the
                // closed sitting hits the one-live-session index. Both
                // answer plainly; anything else rethrows untouched.
                var tenantId = order.TenantId;
                var orderType = order.OrderType;
                _db.ChangeTracker.Clear();
                await OrderPaymentIdempotency.RollbackCurrentAsync(_db, ct);
                var winner = await FindPaymentByTenantKeyAsync(
                    tenantId, request.IdempotencyKey, ct);
                if (winner is not null)
                {
                    if (winner.OrderId != orderId
                        || winner.Status != PaymentStatus.Refunded
                        || !OrderPaymentIdempotency.Matches(winner, refundFingerprint,
                            () => SameRefundDetails(winner, request)))
                        return Fail<OrderDetailDto>("orders.idempotency_conflict",
                            "Idempotency key was already used with different payment details.", 409);
                    refundHookNeeded = orderType == OrderType.Delivery;
                    commissionRefundPaymentId = winner.Id;
                    return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(orderId, ct));
                }
                if (reopeningClosedSession && refundSession is not null
                    && await LiveSessionOccupiesTableAsync(tenantId, refundSession.TableId, refundSession.Id, ct))
                    return RefundTableOccupiedFail();
                throw;
            }
            refundCommit = true;
            refundHookNeeded = order.OrderType == OrderType.Delivery;
            commissionRefundPaymentId = refundPaymentId;
            return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
        }, () => refundCommit, ct);
        if (!refundResult.IsSuccess) return refundResult;
        // L4 F-1: the refund committed — reopen the COD lifecycle so the
        // Delivered/Complete gates refuse until the cash is re-collected.
        if (refundHookNeeded)
            await OnOrderRefundedNonFatalAsync(order.TenantId, order.Id, ct);
        // BILL-05: commission reversal for every order type,
        // independently non-fatal from the COD leg above.
        if (commissionRefundPaymentId is { } refundedPaymentId)
            await OnOrderRefundedCommissionNonFatalAsync(
                order.TenantId, order.Id, refundedPaymentId, ct);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }

    /// <summary>Q-06 review: is another LIVE sitting (Open or
    /// BillRequested) on this table, so a closed sitting cannot be
    /// reopened beside it (one-live-session-per-table index)?</summary>
    private Task<bool> LiveSessionOccupiesTableAsync(
        Guid tenantId, Guid tableId, Guid exceptSessionId, CancellationToken ct) =>
        _db.TableSessions.IgnoreQueryFilters().AsNoTracking().AnyAsync(x =>
            x.TenantId == tenantId && x.TableId == tableId && x.Id != exceptSessionId
            && (x.Status == TableSessionStatus.Open || x.Status == TableSessionStatus.BillRequested), ct);

    /// <summary>Q-06 review: the plain occupied-table refund
    /// refusal — nothing was recorded; the refund can be recorded
    /// once the new sitting is closed.</summary>
    private static OrdersResult<OrderDetailDto> RefundTableOccupiedFail() =>
        Fail<OrderDetailDto>("orders.refund_table_occupied",
            "This refund cannot be recorded yet: the order's table sitting is closed and a new sitting is using the table now. Close the new sitting first, then record the refund.",
            409);

    /// <summary>P1: the tenant-scoped idempotency lookup for order
    /// money rows. OrderPayment carries no TenantId (child via parent),
    /// so the tenant predicate rides the order join; a key recorded
    /// against any other order of this tenant is found and conflicts
    /// instead of silently recording a second payment. Explicit tenant
    /// predicate + IgnoreQueryFilters: correct under any RLS session
    /// scope the caller already holds for this order.</summary>
    private async Task<OrderPayment?> FindPaymentByTenantKeyAsync(
        Guid tenantId, string idempotencyKey, CancellationToken ct)
        => await (from payment in _db.OrderPayments.AsNoTracking()
                  join parent in _db.Orders.IgnoreQueryFilters().AsNoTracking()
                      on payment.OrderId equals parent.Id
                  where parent.TenantId == tenantId
                      && payment.IdempotencyKey == idempotencyKey
                  select payment).FirstOrDefaultAsync(ct);

    /// <summary>Whether a stored REFUND row is the same recording a replayed
    /// refund request describes (§14): amount, method and reference, with the
    /// request reference normalized exactly as it was stored.</summary>
    private static bool SameRefundDetails(OrderPayment payment, RefundOrderPaymentRequest request)
        => payment.Amount == request.Amount
           && payment.Method == request.Method
           && string.Equals(payment.Reference,
               string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
               StringComparison.Ordinal);

    /// <summary>Whether a stored payment is the SAME recording a replayed
    /// request describes (§14): amount, method AND reference (ORD-17 F-5 —
    /// the reference is part of the payment's details; a replay that changes
    /// it is a key reuse with different details, not a replay). The stored
    /// reference is the trimmed request value (null when blank), so the
    /// request side is normalized the same way before comparing.</summary>
    private static bool SamePaymentDetails(OrderPayment payment, RecordOrderPaymentRequest request)
        => payment.Amount == request.Amount
           && payment.Method == request.Method
           && string.Equals(payment.Reference,
               string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
               StringComparison.Ordinal);

    // ---------------------------------------------------------------------------
    // Public status and receipt (D-119: both consume the one
    // phone-and-token lookup below, so the two surfaces can never drift
    // apart in what they treat as findable; S-01 added the token leg)
    // ---------------------------------------------------------------------------

    public async Task<OrdersResult<PublicOrderStatusDto>> GetPublicOrderStatusAsync(
        string? slug, string? orderNumber, string? phone, string? accessToken,
        CancellationToken ct = default)
    {
        using var _ = EnterPublicSystemScope();
        var order = await FindPublicOrderAsync(slug, orderNumber, phone, accessToken, ct);
        if (order is null)
            return Fail<PublicOrderStatusDto>(NotFoundCode, "The order was not found.", 404);
        using var tenantScope = EnterPublicTenantScope(order.TenantId);
        return OrdersResult<PublicOrderStatusDto>.Success(new PublicOrderStatusDto(
            order.OrderNumber, order.OrderStatus, order.PaymentStatus,
            await ComposedFulfillmentAsync(order, ct),
            order.Total, order.Currency, order.CreatedAtUtc,
            OrderType: order.OrderType,
            StatusReason: PublicStatusReason(order)));
    }

    /// <summary>The plain reasons staff TAP in the portal (ReasonPicker
    /// REFUSE_REASONS / CANCEL_REASONS) — the only reason text that is
    /// customer-safe by construction. Keep in step with the portal list:
    /// a tapped reason the backend does not know projects as the
    /// generic line below, never verbatim.</summary>
    private static readonly string[] CustomerSafeTappedReasons =
    [
        "Kitchen is too busy right now",
        "We are closing now",
        "An item in this order is sold out",
        "Delivery is not possible to this address",
        "Customer asked to cancel",
        "Customer did not come",
        "We cannot make this order",
        "Order was made by mistake",
    ];

    /// <summary>Round-4 P1-1: project a stored transition reason to
    /// what the customer may see. Staff compose
    /// "&lt;tapped plain reason&gt; — &lt;internal note&gt;" (ReasonPicker
    /// composeReason) or write a free-text "Other" reason; the note /
    /// free text is internal and must never reach the public plane
    /// verbatim. Only an exact tapped reason (alone, or as the prefix
    /// before the " — " note separator) is projected; anything else
    /// answers a generic plain line for the terminal state.</summary>
    private static string? CustomerSafeStatusReason(string? reason, OrderStatus status)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return null;
        var trimmed = reason.Trim();
        foreach (var tapped in CustomerSafeTappedReasons)
        {
            if (string.Equals(trimmed, tapped, StringComparison.Ordinal)
                || trimmed.StartsWith(tapped + " \u2014 ", StringComparison.Ordinal))
                return tapped;
        }
        return status == OrderStatus.Rejected
            ? "The shop could not take this order right now"
            : "This order was cancelled";
    }

    /// <summary>E-07: the reason the customer is owed when their order
    /// was cancelled or rejected — the latest Status-history row that
    /// moved the order into its current terminal state, projected
    /// customer-safe (P1-1). Any other state (or no recorded reason)
    /// answers null: internal transition notes for live orders never
    /// reach the public plane.</summary>
    private static string? PublicStatusReason(Order order)
    {
        if (order.OrderStatus is not (OrderStatus.Cancelled or OrderStatus.Rejected))
            return null;
        var reason = order.History
            .Where(h => h.Kind == OrderHistoryKind.Status && h.ToStatus == order.OrderStatus)
            .OrderByDescending(h => h.CreatedAtUtc)
            .Select(h => h.Reason)
            .FirstOrDefault();
        return CustomerSafeStatusReason(reason, order.OrderStatus);
    }

    public async Task<OrdersResult<PublicOrderReceiptDto>> GetPublicReceiptAsync(
        string? slug, string? orderNumber, string? phone, string? accessToken,
        CancellationToken ct = default)
    {
        using var _ = EnterPublicSystemScope();
        // B9: receipt access survives unpublishing (number+phone+token proof).
        var (order, receiptStore) = await FindPublicOrderForReceiptAsync(
            slug, orderNumber, phone, accessToken, ct);
        if (order is null)
            return Fail<PublicOrderReceiptDto>(NotFoundCode, "The order was not found.", 404);
        using var tenantScope = EnterPublicTenantScope(order.TenantId);
        var branch = await _branches.GetBranchAsync(order.TenantId, order.BranchId, ct);
        // Trusted table context (public-ordering program): a dine-in
        // order's table NAME, resolved server-side from the order's
        // own TableId through Store's resolver under the order's
        // tenant+branch — the same phone-and-token lookup above is the
        // only door, so the oracle-free discipline is unchanged (a
        // wrong phone or token never reaches this line). Non-dine-in orders
        // and an unwired/unresolvable table answer null.
        var tableName = order.OrderType == OrderType.DineIn
            ? await ResolveTableNameAsync(order, ct)
            : null;
        return OrdersResult<PublicOrderReceiptDto>.Success(new PublicOrderReceiptDto(
            order.OrderNumber,
            // Q-03 (L12-11): identity AS SOLD first; live names only
            // for pre-snapshot orders. BranchCode stays the live
            // stable code (immutable by design).
            order.BranchNameSnapshot ?? branch?.Name ?? string.Empty,
            StoreName: order.StoreNameSnapshot ?? receiptStore?.Name ?? string.Empty,
            order.OrderType, order.OrderStatus, order.PaymentStatus,
            order.Items.Select(ProjectPublicItem).ToArray(),
            order.Subtotal, order.DiscountAmount, order.TaxRatePercent, order.TaxAmount,
            order.ServiceChargeRatePercent, order.ServiceChargeAmount,
            order.DeliveryCharge, order.Total, order.Currency, order.AmountPaid,
            order.Total - (order.AmountPaid - order.AmountRefunded),
            order.CreatedAtUtc, order.PaymentIntent,
            // B-25(c): the refunded amount joins the public receipt (the
            // customer's own money record, as on the staff receipt).
            order.AmountRefunded,
            // B9: stable public branch identity for code matching.
            BranchCode: branch?.Code,
            TableName: tableName,
            CustomerName: order.CustomerName,
            DeliveryAddress: order.DeliveryAddress,
            DeliveryInstructions: order.DeliveryInstructions,
            Notes: order.Notes,
            StatusReason: PublicStatusReason(order)));
    }

    /// <summary>
    /// Customer self-service cancellation (A-11, D-129 — PRD §4; S-01):
    /// the public plane's one WRITE. The credential is the status
    /// lookup's (order number + phone + access token, resolved through
    /// the same
    /// <see cref="FindPublicOrderAsync"/> discipline, tracked), so every
    /// lookup failure is the one identical orders.not_found — including a
    /// suspended tenant's order, whose store does not resolve publicly
    /// in the first place (the ST-09 hidden-store discipline inside
    /// IStorePublicLookup; deliberately NO tenant-status check here).
    /// A FOUND order answers honestly: dine-in session orders and any
    /// order past PendingConfirmation answer orders.invalid_transition,
    /// and a paid pending order answers the D-115 orders.refund_required
    /// — the caller holds the credential and the status lookup already
    /// reveals the state to it, so neither answer discloses anything.
    /// The writes mirror TransitionAsync's cancel block in the same
    /// transaction (status + stamp rotation, a Kind=Status history row
    /// with ActorKind = Customer — the enum value's first use — and the
    /// same staged OrderCancelled staff notification), but are performed
    /// here rather than through TransitionAsync: that operation is
    /// permission-guarded staff machinery with a hard-coded staff actor,
    /// and the public plane has no authenticated actor. The transition
    /// TABLE and the refund gate remain the single shared definitions.
    /// </summary>
    public async Task<OrdersResult<PublicOrderStatusDto>> CancelPublicOrderAsync(
        string? slug, string? orderNumber, PublicOrderCancelRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var _ = EnterPublicSystemScope();
        var order = await FindPublicOrderAsync(slug, orderNumber, request.Phone,
            request.AccessToken, ct, tracked: true);
        if (order is null)
            return Fail<PublicOrderStatusDto>(NotFoundCode, "The order was not found.", 404);
        using var tenantScope = EnterPublicTenantScope(order.TenantId);
        // Dine-in exclusion (D-129): a session order is one line of a
        // running bill staff manage; cancelling it from the public plane
        // would corrupt the bill's bookkeeping — the session/staff path
        // owns it.
        if (order.TableSessionId is not null)
            return Fail<PublicOrderStatusDto>("orders.invalid_transition",
                "A dine-in order belongs to a table session and cannot be cancelled here.", 409);
        // State gate (D-129): customer-cancel lives only in the window
        // before staff confirmation. The IsAllowed re-check is defence
        // in depth — the equality above already implies it, and the
        // table stays the single definition of legal moves.
        if (order.OrderStatus != OrderStatus.PendingConfirmation
            || !OrderStatusTransitions.IsAllowed(order.OrderStatus, OrderStatus.Cancelled))
            return Fail<PublicOrderStatusDto>("orders.invalid_transition",
                $"An order in {order.OrderStatus} cannot be cancelled by the customer.", 409);
        // Refund gate (D-115, verbatim rule): collected, unrefunded
        // money keeps the order staff-handled — staff record the refund,
        // then cancel. The public plane never moves money.
        if (order.AmountPaid - order.AmountRefunded > 0)
            return Fail<PublicOrderStatusDto>("orders.refund_required",
                "A refund for the full collected amount must be recorded before this order can be cancelled or rejected.", 409);
        // Length guard (ORD-17 F-6 pattern), via
        // PublicOrderCancelRequestValidator (FluentValidation Stage 4) at
        // the former check's position. No reason is REQUIRED (the table
        // demands none from PendingConfirmation).
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (await FirstValidationErrorAsync(_publicCancelValidator, request, ct) is { } cancelValidation)
            return Fail<PublicOrderStatusDto>("orders.validation", cancelValidation, 400);

        var from = order.OrderStatus;
        order.OrderStatus = OrderStatus.Cancelled;
        order.UpdatedAtUtc = UtcNow;
        order.ConcurrencyStamp = Guid.NewGuid();
        StageNotification(order, OrderNotificationKind.OrderCancelled);
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            // B-05's discriminator: a lifecycle transition is a Status
            // row (the default), never a Fulfillment row.
            Kind = OrderHistoryKind.Status,
            FromStatus = from,
            ToStatus = OrderStatus.Cancelled,
            ActorUserId = null,
            ActorKind = OrderActorKind.Customer,
            Reason = reason,
            CreatedAtUtc = UtcNow,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The race guard (D-129): a competing write rotated the
            // stamp first. Re-read the status — if staff confirmed the
            // order in the window, the honest answer is
            // invalid_transition; anything else is the plain conflict.
            _db.ChangeTracker.Clear();
            var current = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == order.Id)
                .Select(x => (OrderStatus?)x.OrderStatus)
                .FirstOrDefaultAsync(ct);
            if (current is { } status && status != OrderStatus.PendingConfirmation)
                return Fail<PublicOrderStatusDto>("orders.invalid_transition",
                    $"An order in {status} cannot be cancelled by the customer.", 409);
            return Fail<PublicOrderStatusDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        }
        await OnOrderCancelledNonFatalAsync(order.TenantId, order.Id, ct);
        return OrdersResult<PublicOrderStatusDto>.Success(new PublicOrderStatusDto(
            order.OrderNumber, order.OrderStatus, order.PaymentStatus,
            await ComposedFulfillmentAsync(order, ct),
            order.Total, order.Currency, order.CreatedAtUtc,
            OrderType: order.OrderType,
            StatusReason: CustomerSafeStatusReason(request.Reason, OrderStatus.Cancelled)));
    }

    /// <summary>
    /// The one public-plane order lookup (D-119 extraction; S-01 token
    /// leg): resolves the store through Store's public lookup, normalizes
    /// the phone, and loads the order (items/modifiers included,
    /// tracking-free) under an explicit tenant — the public plane has no
    /// ambient tenant, so the query opts out of the tenant filter and
    /// names its tenant itself. The presented access token must then
    /// verify (constant-time) against the order's stored hash: order
    /// number + phone alone — the L4-01 guessable credential — find
    /// NOTHING here, and neither does a neighbour order's token, a
    /// malformed token, or an order with no token issued (pre-S-01 /
    /// staff-placed; no grace path). Every failure — unknown store,
    /// blank number, un-normalizable phone, unknown number, phone
    /// mismatch, token mismatch — answers the same null, so callers
    /// surface the one identical orders.not_found (no oracle).
    /// </summary>
    private async Task<Order?> FindPublicOrderAsync(
        string? slug, string? orderNumber, string? phone, string? accessToken,
        CancellationToken ct, bool tracked = false)
    {
        var store = await _publicLookup.GetPublicStoreAsync(slug, ct);
        var normalizedPhone = OrdersPhone.Normalize(phone);
        if (store is null || normalizedPhone is null || string.IsNullOrWhiteSpace(orderNumber)
            || !PublicOrderAccessToken.IsWellFormed(accessToken))
            return null;
        var number = orderNumber.Trim();
        using var tenantScope = EnterPublicTenantScope(store.TenantId);
        var query = _db.Orders.IgnoreQueryFilters();
        if (!tracked)
            query = query.AsNoTracking()
                .Include(x => x.Items).ThenInclude(i => i.Modifiers)
                // E-07: history for the cancellation/rejection reason.
                .Include(x => x.History);
        // The tracked variant (A-11's cancel — the one public-plane
        // WRITE) loads the bare order row: the transition needs no
        // navigation properties, and tracking is what lets its save
        // carry the concurrency stamp.
        var order = await query
            .FirstOrDefaultAsync(x => x.TenantId == store.TenantId
                && x.OrderNumber == number && x.CustomerPhone == normalizedPhone, ct);
        return order is not null
            && PublicOrderAccessToken.Verify(accessToken, order.PublicAccessTokenHash)
            ? order
            : null;
    }

    /// <summary>B9 receipt variant: store resolves through the receipt
    /// identity (IsPublic does not gate it). Status/cancel keep the
    /// public-visibility gate. All failures remain the one null.</summary>
    private async Task<(Order? Order, StoreReceiptIdentity? Store)> FindPublicOrderForReceiptAsync(
        string? slug, string? orderNumber, string? phone, string? accessToken,
        CancellationToken ct)
    {
        var store = await _publicLookup.GetStoreForReceiptAsync(slug, ct);
        var normalizedPhone = OrdersPhone.Normalize(phone);
        if (store is null || normalizedPhone is null || string.IsNullOrWhiteSpace(orderNumber)
            || !PublicOrderAccessToken.IsWellFormed(accessToken))
            return (null, null);
        var number = orderNumber.Trim();
        using var tenantScope = EnterPublicTenantScope(store.TenantId);
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.Items).ThenInclude(i => i.DealComponents)
            .Include(x => x.History)
            .FirstOrDefaultAsync(x => x.TenantId == store.TenantId
                && x.OrderNumber == number && x.CustomerPhone == normalizedPhone, ct);
        // S-01: the token leg, identical to FindPublicOrderAsync — a
        // number+phone pair without the token finds nothing.
        if (order is null
            || !PublicOrderAccessToken.Verify(accessToken, order.PublicAccessTokenHash))
            return (null, null);
        return (order, store);
    }

    // ---------------------------------------------------------------------------
    // Projection helpers
    // ---------------------------------------------------------------------------

    private async Task<Order?> LoadTrackedOrNullAsync(Guid orderId, bool tracking, CancellationToken ct)
    {
        var q = _db.Orders.AsQueryable();
        if (!tracking) q = q.AsNoTracking();
        return await q
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.Items).ThenInclude(i => i.DealComponents)
            .Include(x => x.History)
            .Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.Id == orderId, ct);
    }

    private async Task<OrderDetailDto> LoadDetailAsync(Guid orderId, CancellationToken ct)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Include(x => x.Items).ThenInclude(i => i.Modifiers)
            .Include(x => x.Items).ThenInclude(i => i.DealComponents)
            .Include(x => x.History)
            .Include(x => x.Payments)
            .FirstAsync(x => x.Id == orderId, ct);
        return await ProjectDetailAsync(order, ct);
    }

    /// <summary>The public receipt's line projection (D-119 review fix-up):
    /// the same snapshot names/prices as <see cref="ProjectItem"/>, minus
    /// every internal id — the anonymous surface must never carry a Guid.</summary>
    private static PublicOrderReceiptItemDto ProjectPublicItem(OrderItem i) => new(
        i.ProductName, i.VariantName,
        i.Quantity, i.UnitPrice, i.LineTotal, i.Notes,
        i.Modifiers.Select(m => new PublicOrderReceiptModifierDto(m.ModifierName, m.PriceDelta)).ToArray(),
        // E-07/Q-03: deal composition as sold (presence of rows IS the
        // deal marker, the staff projection's rule).
        IsDeal: i.DealComponents.Count > 0,
        Components: i.DealComponents.Count > 0
            ? i.DealComponents
                .OrderBy(c => c.DisplayOrder).ThenBy(c => c.Id)
                .Select(c => new PublicOrderReceiptDealComponentDto(c.ComponentName, c.Quantity))
                .ToArray()
            : null,
        OriginalUnitPrice: i.OriginalUnitPrice,
        DiscountType: i.DiscountType,
        DiscountValue: i.DiscountValue,
        SavingsAmount: i.SavingsAmount);

    private static OrderItemDto ProjectItem(OrderItem i) => new(
        i.Id, i.MenuItemId, i.VariantId, i.ProductName, i.VariantName,
        i.Quantity, i.UnitPrice, i.LineTotal, i.Notes,
        i.Modifiers.Select(m => new OrderItemModifierDto(m.ModifierId, m.ModifierName, m.PriceDelta)).ToArray(),
        // B-24: the kitchen queue, staff detail and staff receipt all project
        // through this one method, so the prep-notes snapshot reaches exactly
        // the staff/kitchen surfaces — the public receipt's ProjectPublicItem
        // above is a separate projection and never carries it.
        i.PrepNotes,
        // Deal (2026-12-15): composition rows present = deal line.
        IsDeal: i.DealComponents.Count > 0,
        DealComponents: i.DealComponents
            .OrderBy(c => c.DisplayOrder).ThenBy(c => c.Id)
            .Select(c => new OrderItemDealComponentDto(c.ComponentName, c.Quantity))
            .ToArray(),
        OriginalUnitPrice: i.OriginalUnitPrice,
        DiscountType: i.DiscountType,
        DiscountValue: i.DiscountValue,
        SavingsAmount: i.SavingsAmount);

    /// <summary>Composed fulfilment for DTOs: pickup orders report their
    /// stored pickup value; delivery orders report the Delivery job
    /// status numeric (2-5, the former FulfillmentStatus values). A
    /// missing job/absent service reports AwaitingDispatch, the initial
    /// delivery state.</summary>
    private async Task<FulfillmentStatus> ComposedFulfillmentAsync(Order order, CancellationToken ct)
    {
        if (order.OrderType != OrderType.Delivery) return order.FulfillmentStatus;
        if (_delivery is null) return (FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch;
        var jobs = await _delivery.GetJobsAsync(order.TenantId, new[] { order.Id }, ct);
        return jobs.TryGetValue(order.Id, out var job)
            ? (FulfillmentStatus)(int)job.Status
            : (FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch;
    }

    /// <summary>Table name for one order: the placement snapshot
    /// first (rename-proof history), the live Store name only for
    /// pre-snapshot rows.</summary>
    private async Task<string?> ResolveTableNameAsync(Order order, CancellationToken ct)
        => order.TableNameSnapshot
           ?? (order.TableId is { } tableId && _tableNames is not null
               ? await _tableNames.GetTableNameAsync(order.TenantId, order.BranchId, tableId, ct)
               : null);

    /// <summary>Batch live table names for snapshot-less rows (one
    /// Store query for the page, never an N+1).</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> LiveTableNamesAsync(
        Guid tenantId, IEnumerable<Guid?> tableIds, CancellationToken ct)
    {
        var ids = tableIds.OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0 || _tableNames is null || tenantId == Guid.Empty)
            return new Dictionary<Guid, string>();
        return await _tableNames.GetTableNamesAsync(tenantId, ids, ct);
    }

    private async Task<IReadOnlyList<OrderSummaryDto>> EnrichSummariesAsync(
        Guid tenantId, IReadOnlyList<OrderSummaryDto> rows, CancellationToken ct)
    {
        // MVP-16: branch labels (distinct branches on the page only).
        if (rows.Count > 0)
        {
            var names = new Dictionary<Guid, string?>();
            foreach (var bid in rows.Select(r => r.BranchId).Distinct())
                names[bid] = (await _branches.GetBranchAsync(tenantId, bid, ct))?.Name;
            rows = rows.Select(r => r with { BranchName = names.GetValueOrDefault(r.BranchId) }).ToArray();
        }
        // MVP-04: suspicious reasons + queue state for the page in two
        // batch reads (flags, then which flagged orders were checked).
        if (rows.Count > 0)
        {
            var ids = rows.Select(r => r.Id).ToArray();
            var flags = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId && ids.Contains(x.Id)
                    && (x.SuspiciousReasons != null || x.IsPossibleDuplicate))
                .Select(x => new { x.Id, x.SuspiciousReasons, x.IsPossibleDuplicate, x.SuspiciousMatchedOrderNumber })
                .ToListAsync(ct);
            if (flags.Count > 0)
            {
                var flagById = flags.ToDictionary(f => f.Id);
                var checkedIds = (await _db.SuspiciousReviews.IgnoreQueryFilters().AsNoTracking()
                    .Where(r => r.TenantId == tenantId && ids.Contains(r.OrderId))
                    .Select(r => r.OrderId).Distinct().ToListAsync(ct)).ToHashSet();
                rows = rows.Select(r =>
                {
                    if (!flagById.TryGetValue(r.Id, out var f)) return r;
                    var reasons = !string.IsNullOrWhiteSpace(f.SuspiciousReasons)
                        ? f.SuspiciousReasons.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : new[] { SuspiciousOrderReasons.Duplicate };
                    return r with
                    {
                        SuspiciousReasons = reasons,
                        SuspiciousMatchedOrderNumber = f.SuspiciousMatchedOrderNumber,
                        NeedsSuspiciousCheck = !checkedIds.Contains(r.Id)
                            && !IsTerminalForSuspiciousQueue(r.Status),
                    };
                }).ToArray();
            }
        }
        // Table-name fallback for pre-snapshot dine-in rows: one
        // Orders probe for their table ids + one batch Store read.
        var legacyIds = rows
            .Where(r => r.OrderType == OrderType.DineIn && r.TableName is null)
            .Select(r => r.Id).ToArray();
        if (legacyIds.Length > 0)
        {
            var tableIdsByOrder = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId && legacyIds.Contains(x.Id) && x.TableId != null)
                .Select(x => new { x.Id, TableId = x.TableId!.Value })
                .ToDictionaryAsync(x => x.Id, x => x.TableId, ct);
            var liveNames = await LiveTableNamesAsync(tenantId, tableIdsByOrder.Values.Cast<Guid?>(), ct);
            if (liveNames.Count > 0)
                rows = rows.Select(r => r.TableName is null
                        && tableIdsByOrder.TryGetValue(r.Id, out var tableId)
                        && liveNames.TryGetValue(tableId, out var name)
                    ? r with { TableName = name }
                    : r).ToArray();
        }
        var deliveryIds = rows.Where(r => r.OrderType == OrderType.Delivery)
            .Select(r => r.Id).ToArray();
        if (deliveryIds.Length == 0 || _delivery is null)
            return rows.Select(r => r.OrderType == OrderType.Delivery
                ? r with { FulfillmentStatus = (FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch }
                : r).ToArray();
        var jobs = await _delivery.GetJobsAsync(tenantId, deliveryIds, ct);
        return rows.Select(r =>
        {
            if (r.OrderType != OrderType.Delivery) return r;
            return jobs.TryGetValue(r.Id, out var job)
                ? r with
                {
                    FulfillmentStatus = (FulfillmentStatus)(int)job.Status,
                    AssignedRiderUserId = job.AssignedRiderUserId
                }
                : r with { FulfillmentStatus = (FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch };
        }).ToArray();
    }

    private async Task<OrderDetailDto> ProjectDetailAsync(Order o, CancellationToken ct)
    {
        DeliveryJobDto? job = null;
        IReadOnlyList<DeliveryHistoryDto> deliveryHistory = Array.Empty<DeliveryHistoryDto>();
        if (o.OrderType == OrderType.Delivery && _delivery is not null)
        {
            var jobs = await _delivery.GetJobsAsync(o.TenantId, new[] { o.Id }, ct);
            jobs.TryGetValue(o.Id, out job);
            deliveryHistory = await _delivery.GetHistoryAsync(o.TenantId, o.Id, ct);
        }
        // The one history stream (D-124, B-05): status and fulfillment
        // entries interleaved by time. Delivery fulfilment entries now
        // live in DeliveryHistory and merge back here, so the detail
        // timeline is unchanged for staff.
        var history = o.History
            .Select(h => new OrderStatusHistoryDto(h.Id, h.FromStatus, h.ToStatus,
                h.ActorUserId, h.ActorKind, h.Reason, h.CreatedAtUtc,
                h.Kind, h.FromFulfillmentStatus, h.ToFulfillmentStatus))
            // M5: a delivery move is recorded while the order sits at
            // Ready (the only status delivery advances from) — that
            // recorded value, not the order's CURRENT status.
            .Concat(deliveryHistory.Select(h => new OrderStatusHistoryDto(
                h.Id, OrderStatus.Ready, OrderStatus.Ready, h.ActorUserId,
                OrderActorKind.Staff, h.Reason, h.CreatedAtUtc,
                OrderHistoryKind.Fulfillment,
                h.FromStatus is { } from ? (FulfillmentStatus)(int)from : null,
                (FulfillmentStatus)(int)h.ToStatus)))
            .OrderBy(h => h.CreatedAtUtc).ThenBy(h => h.Id).ToArray();
        var suspicious = await SuspiciousDetailLegsAsync(o, ct);
        // MVP-16: actor names (accepted / rider / waiter), names only.
        var acceptedById = o.History
            .Where(h => h.ToStatus == OrderStatus.Confirmed && h.ActorUserId != null)
            .OrderBy(h => h.CreatedAtUtc).Select(h => h.ActorUserId).FirstOrDefault();
        Guid? waiterId = null;
        if (o.TableSessionId is { } sessionId)
            waiterId = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == sessionId && s.TenantId == o.TenantId)
                .Select(s => s.WaiterUserId).FirstOrDefaultAsync(ct);
        var actorIds = new[] { acceptedById, job?.AssignedRiderUserId, waiterId }
            .OfType<Guid>().Distinct().ToArray();
        var actorNames = _contacts is not null && actorIds.Length > 0
            ? await _contacts.GetContactsAsync(actorIds, ct)
            : new Dictionary<Guid, CoreKit.Identity.Contracts.UserContact>();
        string? ActorName(Guid? id) => id is { } uid
            && actorNames.TryGetValue(uid, out var c) ? c.DisplayName : null;
        var branchName = (await _branches.GetBranchAsync(o.TenantId, o.BranchId, ct))?.Name;
        var fulfillment = o.OrderType == OrderType.Delivery
            ? (FulfillmentStatus)(int)(job?.Status ?? DeliveryStatus.AwaitingDispatch)
            : o.FulfillmentStatus;
        return new OrderDetailDto(
            o.Id, o.TenantId, o.StoreId, o.BranchId, o.OrderNumber, o.Channel, o.OrderType,
            o.OrderStatus, o.PaymentStatus, fulfillment,
            o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.DeliveryInstructions, o.Notes,
            o.Subtotal, o.DeliveryCharge,
            o.DiscountType, o.DiscountValue, o.DiscountAmount, o.DiscountReason,
            o.TaxRatePercent, o.TaxAmount,
            o.ServiceChargeRatePercent, o.ServiceChargeAmount,
            o.Total, o.Currency, o.AmountPaid, o.AmountRefunded,
            o.CreatedByUserId, o.CreatedAtUtc, o.UpdatedAtUtc, o.ConcurrencyStamp,
            o.Items.Select(ProjectItem).ToArray(),
            history,
            o.Payments.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
                .Select(p => new OrderPaymentDto(p.Id, p.OrderId, p.Method, p.Amount, p.Status,
                    p.RecordedByUserId, p.Reference, p.CreatedAtUtc)).ToArray(),
            job?.AssignedRiderUserId, job?.AssignedRiderAtUtc, job?.AssignedRiderByUserId,
            o.DeliveryLatitude, o.DeliveryLongitude, o.DeliveryDistanceKm,
            o.TableSessionId, o.TableId,
            o.PaymentIntent, CustomerWhatsAppUrl(o), o.IsPossibleDuplicate,
            o.DiscountApprovalThresholdPercent, o.DiscountApprovalExercised,
            job?.DispatchedAtUtc, job?.DeliveredAtUtc,
            o.DeliveryZoneId, o.DeliveryZoneName,
            await ResolveTableNameAsync(o, ct), o.SectionNameSnapshot,
            o.DineInVerificationOutcome, o.DineInVerificationPolicy,
            suspicious.Reasons,
            o.SuspiciousMatchedOrderId, o.SuspiciousMatchedOrderNumber,
            suspicious.NeedsCheck, suspicious.Reviews,
            branchName, ActorName(acceptedById),
            ActorName(job?.AssignedRiderUserId), ActorName(waiterId),
            // Staff-only consent evidence from the placement snapshot;
            // AcceptedAtUtc is the order-placement acceptance time.
            o.AcceptedOrderingTermsVersion is { } termsVersion
                && o.AcceptedOrderingTermsContentSha256 is { } termsHash
                && o.AcceptedOrderingTermsAtUtc is { } termsAt
                && o.AcceptedOrderingTermsContent is { } termsContent
                ? new AcceptedOrderingTermsDto(termsVersion, termsHash, termsAt, termsContent)
                : null);
    }

    /// <summary>The staff one-tap WhatsApp contact for an order's customer
    /// (D-125, B-11): the D-044 manual-share pattern applied to orders — a
    /// wa.me click-to-chat URL prefilled with the order number and current
    /// status, built from the customer's phone ON the order (no cross-module
    /// contact resolution is needed, unlike the dues list, whose recipient
    /// phone lives in Identity). The staff member opens it and presses send
    /// personally; nothing is ever sent automatically (automated WhatsApp
    /// sending stays a recorded deferral). Null when the order carries no
    /// usable phone — defensive: placement requires a valid phone today,
    /// but the projection must never mint a broken URL from a legacy or
    /// imported row.</summary>
    private static string? CustomerWhatsAppUrl(Order o)
    {
        if (string.IsNullOrWhiteSpace(o.CustomerPhone)) return null;
        // wa.me requires digits only: the international number without '+'.
        var digits = o.CustomerPhone.Trim().TrimStart('+');
        if (digits.Length == 0 || digits.Any(c => c is < '0' or > '9')) return null;
        var message =
            $"Hello {o.CustomerName}, this is about your order {o.OrderNumber}. " +
            $"Its current status is: {o.OrderStatus}. Thank you for ordering with us.";
        return $"https://wa.me/{digits}?text={Uri.EscapeDataString(message)}";
    }
}
