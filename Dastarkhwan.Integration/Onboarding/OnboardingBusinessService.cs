using CoreKit.Access.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Integration.Validation;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Onboarding;

/// <summary>Result of a self-service business creation attempt.</summary>
public sealed class OnboardingBusinessResult
{
    public bool IsSuccess { get; init; }
    public bool AlreadyExisted { get; init; }
    public Guid? TenantId { get; init; }
    public string? Name { get; init; }
    /// <summary>D-175: true exactly when a current subscription
    /// exists after the auto-assignment step (assigned now, or an
    /// existing one that won). False only in setup_pending.</summary>
    public bool SubscriptionStarted { get; init; }
    /// <summary>The assigned/existing plan's name; null in
    /// setup_pending (a private default's name never leaks before
    /// assignment).</summary>
    public string? PlanName { get; init; }
    /// <summary>D-175 assignment truth: "assigned" | "existing" |
    /// "setup_pending".</summary>
    public string AssignmentState { get; init; } = "setup_pending";
    public string? SubscriptionStatus { get; init; }
    public decimal? AmountDue { get; init; }
    public string? Currency { get; init; }
    public DateTime? PeriodEndsAtUtc { get; init; }
    public string? Message { get; init; }
    /// <summary>Freshly re-issued access token carrying the newly provisioned tenant_id claim.</summary>
    public string? AccessToken { get; init; }
    public DateTime? AccessTokenExpiresAt { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public int? StatusCode { get; init; }
    /// <summary>OB-09: field-level validation errors (JSON field path +
    /// plain message); Error stays the first message.</summary>
    public IReadOnlyList<(string Field, string Message)>? FieldErrors { get; init; }
}

/// <summary>
/// Service for creating a tenant on behalf of a self-registering user.
///
/// OWNERSHIP (D-058, ARCH-3): Integration owns the onboarding WORKFLOW — the
/// cross-module orchestration that sequences Identity (who is calling),
/// Tenant (create the business), Access (provision its roles) and
/// Subscription (auto-assign the platform default plan, D-175) for one
/// signup. The merchant chooses no plan and sends no plan input.
/// The business RULES the
/// workflow applies live in their owning modules and are consumed only
/// through those modules' contracts: tenant creation rules in Tenant, role
/// provisioning in Access. This service must not re-implement another
/// module's rule.
/// </summary>
public interface IOnboardingBusinessService
{
    /// <summary>
    /// Creates a tenant with the current user as owner, then provisions default
    /// Access roles for the tenant scope. Idempotent: if the caller already owns
    /// an active tenant, that tenant is returned instead of creating a duplicate.
    /// </summary>
    Task<OnboardingBusinessResult> CreateBusinessAsync(
        string name, CancellationToken ct = default);
}

/// <summary>
/// The onboarding workflow (see <see cref="IOnboardingBusinessService"/> for the
/// ownership statement): pure orchestration across module contracts — no
/// business rule of another module is implemented in this class.
/// </summary>
public sealed class OnboardingBusinessService : IOnboardingBusinessService
{
    private readonly ITenantService _tenantService;
    private readonly IAccessMaintenance _maintenance;
    private readonly IAuthService _auth;
    private readonly IServiceProvider _services;
    private readonly ILogger<OnboardingBusinessService> _logger;
    private readonly IValidator<CreateOnboardingBusinessRequest> _businessValidator;
    private readonly IRlsSystemScope? _rls;

    public OnboardingBusinessService(
        ITenantService tenantService,
        IAccessMaintenance maintenance,
        IAuthService auth,
        IServiceProvider services,
        ILogger<OnboardingBusinessService> logger,
        IValidator<CreateOnboardingBusinessRequest>? businessValidator = null,
        IRlsSystemScope? rls = null)
    {
        _tenantService = tenantService;
        _maintenance = maintenance;
        _auth = auth;
        _services = services;
        _logger = logger;
        // Optional so hand-built instances (tools, tests) keep working and the
        // service runs identically while RLS is disabled (the parameter is null
        // then, and ?.EnterSystem() is a no-op) — the IRlsSystemScope pattern.
        _rls = rls;
        // Optional so hand-built instances (tools, tests) keep working; production
        // composition supplies the registered validator (AddDastarkhwanIntegration).
        _businessValidator = businessValidator ?? new CreateOnboardingBusinessRequestValidator();
    }

    public async Task<OnboardingBusinessResult> CreateBusinessAsync(
        string name, CancellationToken ct = default)
    {
        // RLS system scope for the whole provisioning workflow (RLS plan §5):
        // onboarding is Integration/system composition — it creates the tenant
        // scope itself, so no app.current_tenant_id exists yet when the tenant,
        // owner-member, audit and outbox rows are written, and the caller's own
        // membership rows (read for idempotency) are likewise invisible under a
        // tenant GUC. Without the system branch those writes violate the
        // tenant_isolation WITH CHECK policy (SQLSTATE 42501) and the reads
        // silently return nothing whenever the RLS interceptors are enabled
        // (Development parity, and production after the SEC-01 activation).
        // TenantRoleReconciliation in this project enters the same scope for
        // the same reason. No-op while RLS is disabled (_rls is null then).
        using var _ = _rls?.EnterSystem();

        var current = await _auth.GetCurrentUserAsync(ct);
        if (current.IsFailure)
        {
            _logger.LogWarning("Business creation attempted by unauthenticated user.");
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = "You are not signed in.",
                ErrorCode = "auth.not_authenticated",
                StatusCode = 401
            };
        }

        var user = current.Value;

        if (!user.IsActive)
        {
            _logger.LogWarning("Business creation attempted by inactive user {UserId}.", user.Id);
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = "Your account is inactive.",
                ErrorCode = "auth.account_inactive",
                StatusCode = 403
            };
        }

        if (!user.EmailConfirmed)
        {
            _logger.LogWarning("Business creation attempted by unverified user {UserId}.", user.Id);
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = "Please confirm your email address first.",
                ErrorCode = "auth.email_not_confirmed",
                StatusCode = 403
            };
        }

        // Shape validation (FluentValidation Stage 4), at the position the
        // check effectively ran until now — inside Tenant's
        // EnsureOnboardingTenantAsync, whose core re-checks the name through
        // TenantValidation. CreateOnboardingBusinessRequestValidator lifts
        // those same name rules for Integration's own request shape; failure
        // returns the identical result the Tenant path produced (Tenant's
        // "validation.failed" code, 400, first message), which the endpoint
        // renders through the same CanonicalProblem call as before. The
        // authentication preconditions above still run first, exactly as
        // they did when the name check lived downstream. Tenant's own
        // re-check is retained (it also guards the platform create entry).
        var validation = await _businessValidator.ValidateAsync(
            new CreateOnboardingBusinessRequest { Name = name }, ct);
        if (!validation.IsValid)
        {
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = validation.Errors[0].ErrorMessage,
                ErrorCode = "validation.failed",
                StatusCode = 400,
                FieldErrors = validation.Errors
                    .Select(e => (JsonFieldPath(e.PropertyName), e.ErrorMessage))
                    .Distinct().Take(50).ToArray()
            };
        }

        var ensured = await _tenantService.EnsureOnboardingTenantAsync(
            new CreateTenantRequest
            {
                Name = name,
                ActivateImmediately = true,
                OwnerUserId = user.Id
            },
            user.Id,
            ct);

        if (ensured.IsFailure)
        {
            var err = ensured.Error!;
            _logger.LogWarning(
                "Business creation failed for user {UserId}: {Error}", user.Id, err.Message);
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = err.Message,
                ErrorCode = err.Code,
                StatusCode = MapStatusCode(err.Kind),
                FieldErrors = err.FieldErrors?
                    .Select(e => (e.Field, e.Message)).ToArray()
            };
        }

        var outcome = ensured.Value;
        var tenant = outcome.Tenant;

        // Tenant transaction has committed by now; idempotent ProvisionScopeAsync ensures default roles exist.
        await _maintenance.ProvisionScopeAsync(AccessScope.ForTenant(tenant.Id), ct);

        // D-175 (owner 2026-12-28, reversing D-146F's merchant
        // selection leg; no-auto-trial stands): the platform default
        // plan is auto-assigned here, at business creation — the ONE
        // assignment trigger (never also at store creation). The
        // step is idempotent by tenant: an existing current
        // subscription always wins, a retry after a failed step
        // heals a never-subscribed/setup-pending shop (an ended
        // cancelled/expired episode is NOT rejoined here — rejoin
        // is the explicit Plan & bills retry), and a
        // missing/ineligible default leaves the shell
        // with NO subscription/invoice and setup_pending truth
        // (operations fail closed; the heal retry in Plan & bills
        // assigns once the platform fixes the default). Assignment
        // failure never deletes the tenant and never claims success.
        // No plan/cycle/trial/price input exists on this request —
        // forged fields have nowhere to land.
        var assignment = await AssignDefaultPlanAsync(tenant.Id, ct);

        if (outcome.AlreadyExisted)
        {
            _logger.LogInformation(
                "User {UserId} already owns tenant {TenantId}; returning existing.",
                user.Id, tenant.Id);
        }
        else
        {
            _logger.LogInformation(
                "User {UserId} created business {TenantId} with name '{Name}'.",
                user.Id, tenant.Id, tenant.Name);
        }

        var tokenIssuer = _services.GetService<CoreKit.Identity.Contracts.IUserAccessTokenIssuer>();
        var refreshedToken = tokenIssuer is not null
            ? await tokenIssuer.IssueForCurrentUserAsync(ct)
            : null;

        return new OnboardingBusinessResult
        {
            IsSuccess = true,
            AlreadyExisted = outcome.AlreadyExisted,
            TenantId = tenant.Id,
            Name = tenant.Name,
            SubscriptionStarted = assignment.SubscriptionStarted,
            PlanName = assignment.PlanName,
            AssignmentState = assignment.AssignmentState,
            SubscriptionStatus = assignment.SubscriptionStatus,
            AmountDue = assignment.AmountDue,
            Currency = assignment.Currency,
            PeriodEndsAtUtc = assignment.PeriodEndsAtUtc,
            Message = assignment.Message,
            AccessToken = refreshedToken?.AccessToken,
            AccessTokenExpiresAt = refreshedToken?.AccessTokenExpiresAt
        };
    }

    private async Task<DefaultAssignmentDto> AssignDefaultPlanAsync(
        Guid tenantId, CancellationToken ct)
    {
        var assigner = _services.GetService<IDefaultPlanAssignmentService>();
        if (assigner is null)
        {
            // Composition without Subscription wired (hand-built
            // instances): honest setup_pending, never fake success.
            _logger.LogError(
                "Default plan assignment is not wired; tenant {TenantId} created with no plan.",
                tenantId);
            return SetupPending();
        }
        try
        {
            return await assigner.AssignDefaultPlanAsync(tenantId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Partial provisioning honesty: shell exists, operations
            // fail closed, retry heals. This is a platform incident,
            // not a merchant error — words say so.
            _logger.LogError(ex,
                "Default plan assignment failed for tenant {TenantId}; shop shell created, setup pending.",
                tenantId);
            return SetupPending();
        }
    }

    private static DefaultAssignmentDto SetupPending() => new(
        "setup_pending", false, null, null, null, null, null,
        "Your shop is created. We are finishing its plan setup — if this does not clear soon, please contact support.");

    // OB-09: FluentValidation property path -> JSON camelCase field path.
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
            if (head.Length > 0) head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }

    private static int MapStatusCode(TenantErrorKind kind) => kind switch
    {
        TenantErrorKind.Validation => 400,
        TenantErrorKind.Unauthorized => 401,
        TenantErrorKind.Forbidden => 403,
        TenantErrorKind.NotFound => 404,
        TenantErrorKind.Conflict => 409,
        _ => 500
    };
}
