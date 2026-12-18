using CoreKit.Access.Contracts;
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
    /// <summary>Always false since D-146F: business creation starts no subscription;
    /// the owner chooses a plan explicitly in the onboarding plan step.</summary>
    public bool SubscriptionStarted { get; init; }
    /// <summary>Always null since D-146F (kept for contract compatibility).</summary>
    public string? PlanName { get; init; }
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
/// Tenant (create the business) and Access (provision its roles) for one
/// signup. Subscription is deliberately not touched here since D-146F:
/// plan selection is the owner's explicit onboarding step. The business RULES the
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

        // Plan selection is the owner's explicit choice during store creation
        // (D-146F, owner directive 2026-12-10; supersedes D-026's automatic
        // recommended-plan trial). Business creation deliberately starts NO
        // subscription: the onboarding wizard's plan step calls
        // POST /subscription/plans (RequestPlanAsync), which starts the chosen
        // plan's trial when it has one, or a Pending subscription with an
        // initial invoice when it does not. Until a plan is chosen (and, for a
        // trial-less plan, paid and verified) the entitlement reader grants
        // nothing, so branch creation, channel enables, menu building and
        // ordering all refuse fail-closed — no plan, no operations.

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
            // D-146F: no subscription is started here (see above); the fields
            // stay on the contract so existing clients keep parsing.
            SubscriptionStarted = false,
            PlanName = null,
            AccessToken = refreshedToken?.AccessToken,
            AccessTokenExpiresAt = refreshedToken?.AccessTokenExpiresAt
        };
    }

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
