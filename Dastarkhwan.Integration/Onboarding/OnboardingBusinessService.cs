using CoreKit.Access.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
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
    /// <summary>True when a subscription (normally the free trial) is in place for the business.</summary>
    public bool SubscriptionStarted { get; init; }
    /// <summary>Name of the plan the business was started on, when one was assigned.</summary>
    public string? PlanName { get; init; }
    /// <summary>Freshly re-issued access token carrying the newly provisioned tenant_id claim.</summary>
    public string? AccessToken { get; init; }
    public DateTime? AccessTokenExpiresAt { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public int? StatusCode { get; init; }
}

/// <summary>
/// Service for creating a tenant on behalf of a self-registering user.
///
/// OWNERSHIP (D-058, ARCH-3): Integration owns the onboarding WORKFLOW — the
/// cross-module orchestration that sequences Identity (who is calling),
/// Tenant (create the business), Access (provision its roles) and
/// Subscription (start its trial) for one signup. The business RULES the
/// workflow applies live in their owning modules and are consumed only
/// through those modules' contracts: tenant creation rules in Tenant, role
/// provisioning in Access, and the plan effective-version resolution in
/// Subscription (<see cref="IPlatformSubscriptionService.GetCurrentPlanVersionAsync"/>).
/// This service must not re-implement another module's rule — before D-058 it
/// carried a hand-rolled copy of Subscription's version-resolution rule, and
/// the two copies could have drifted apart silently.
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
                StatusCode = 400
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
                StatusCode = MapStatusCode(err.Kind)
            };
        }

        var outcome = ensured.Value;
        var tenant = outcome.Tenant;

        // Tenant transaction has committed by now; idempotent ProvisionScopeAsync ensures default roles exist.
        await _maintenance.ProvisionScopeAsync(AccessScope.ForTenant(tenant.Id), ct);

        // Simple onboarding (D-026): the owner is never asked to pick a plan while signing up.
        // The business starts immediately on the free trial of the platform's recommended public
        // plan; choosing or changing a plan — and paying — happens later in Billing, and a plan
        // change only ever takes effect at renewal (D-025). Best effort by design: if no public
        // plan exists yet, or assignment fails, the business is still created and fully usable;
        // a subscription can be assigned afterwards.
// Trial start is idempotent: TryStartTrialAsync treats an already-active
        // subscription as "started", so retrying after a partial first run (tenant
        // created but trial assignment failed) no longer skips the trial forever.
        var trial = await TryStartTrialAsync(tenant.Id, ct);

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
            SubscriptionStarted = trial.Started,
            PlanName = trial.PlanName,
            AccessToken = refreshedToken?.AccessToken,
            AccessTokenExpiresAt = refreshedToken?.AccessTokenExpiresAt
        };
    }

    private async Task<(bool Started, string? PlanName)> TryStartTrialAsync(Guid tenantId, CancellationToken ct)
    {
        var subscriptions = _services.GetService<ISubscriptionService>();
        if (subscriptions is null) return (false, null);
        // Trial auto-start is the platform's own provisioning (D-026), not a user-driven
        // subscription operation — but it runs inside the signup request, so the new owner's
        // actor is ambient. The system-call scope states that intent explicitly so the
        // Subscription service-layer guard (D-030) treats these calls as a system caller
        // instead of demanding platform.subscriptions.manage from a tenant user.
        using var systemCall = SubscriptionSystemCall.Begin();
        try
        {
            var plans = await subscriptions.ListPlansAsync(includePrivate: false, page: 1, pageSize: 100, ct);
            foreach (var plan in plans.Items
                         .OrderByDescending(x => x.Recommended).ThenBy(x => x.DisplayOrder))
            {
                // Assign from the plan's CURRENT version, resolved by Subscription
                // behind its contract (D-058) — the newest published, already-effective
                // version. The rule lives only there: PlanDto's PublishedVersionId is
                // the newest published version even when it is future-dated, and
                // assigning that version is rejected, so the trial silently never
                // started (F-05) when onboarding picked the version itself.
                var version = await subscriptions.GetCurrentPlanVersionAsync(plan.Id, ct);
                if (version is null) continue;
                var assigned = await subscriptions.AssignAsync(new AssignSubscriptionRequest(
                    tenantId, version.Id, BillingCycle.Monthly,
                    Reason: "Free trial started automatically at signup."), ct);
                if (assigned.IsSuccess) return (true, plan.Name);
                if (assigned.Failure?.Code == "subscription.exists")
                {
                    // The user already has an active subscription for this tenant.
                    // Counts as "started" even though we didn't create it — the user is
                    // already subscribed.
                    _logger.LogInformation(
                        "Tenant {TenantId} already has an active subscription on plan {PlanId}; trial start counts as started.",
                        tenantId, plan.Id);
                    return (true, null);
                }
                // BL-8 (D-058): a failed assignment falls through to the NEXT
                // candidate plan instead of abandoning the trial — one
                // misconfigured recommended plan must not silently deny the
                // trial to every new signup. The loop only gives up when every
                // candidate has failed (the return after the loop); business
                // creation still succeeds either way, by the best-effort design
                // recorded above.
                _logger.LogWarning(
                    "Trial auto-start failed for tenant {TenantId} on plan {PlanId}: {Code} {Message}",
                    tenantId, plan.Id, assigned.Failure?.Code, assigned.Failure?.Message);
                continue;
            }
            return (false, null);
        }
        catch (Exception ex)
        {
            // Never let billing setup break business creation.
            _logger.LogWarning(ex, "Trial auto-start failed for tenant {TenantId}.", tenantId);
            return (false, null);
        }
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
