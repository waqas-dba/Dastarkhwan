using CoreKit.Access.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Models;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Onboarding;

/// <summary>Result of a self-service business creation attempt.</summary>
public sealed class OnboardingBusinessResult
{
    public bool IsSuccess { get; init; }
    public bool AlreadyExisted { get; init; }
    public Guid? TenantId { get; init; }
    public string? Slug { get; init; }
    public string? Name { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public int? StatusCode { get; init; }
}

/// <summary>Service for creating a tenant on behalf of a self-registering user.</summary>
public interface IOnboardingBusinessService
{
    /// <summary>
    /// Creates a tenant with the current user as owner, then provisions default
    /// Access roles for the tenant scope. Idempotent: if the caller already owns
    /// an active tenant, that tenant is returned instead of creating a duplicate.
    /// </summary>
    Task<OnboardingBusinessResult> CreateBusinessAsync(
        string name, string? slug, CancellationToken ct = default);
}

public sealed class OnboardingBusinessService : IOnboardingBusinessService
{
    private readonly ITenantService _tenantService;
    private readonly IAccessMaintenance _maintenance;
    private readonly IAuthService _auth;
    private readonly ILogger<OnboardingBusinessService> _logger;

    public OnboardingBusinessService(
        ITenantService tenantService,
        IAccessMaintenance maintenance,
        IAuthService auth,
        ILogger<OnboardingBusinessService> logger)
    {
        _tenantService = tenantService;
        _maintenance = maintenance;
        _auth = auth;
        _logger = logger;
    }

    public async Task<OnboardingBusinessResult> CreateBusinessAsync(
        string name, string? slug, CancellationToken ct = default)
    {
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
                ErrorCode = "account_inactive",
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

        var ensured = await _tenantService.EnsureOnboardingTenantAsync(
            new CreateTenantRequest
            {
                Name = name,
                Slug = slug,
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

        if (outcome.AlreadyExisted)
        {
            _logger.LogInformation(
                "User {UserId} already owns tenant {TenantId} ({Slug}); returning existing.",
                user.Id, tenant.Id, tenant.Slug);
        }
        else
        {
            _logger.LogInformation(
                "User {UserId} created business {TenantId} ({Slug}) with name '{Name}'.",
                user.Id, tenant.Id, tenant.Slug, tenant.Name);
        }

        return new OnboardingBusinessResult
        {
            IsSuccess = true,
            AlreadyExisted = outcome.AlreadyExisted,
            TenantId = tenant.Id,
            Slug = tenant.Slug,
            Name = tenant.Name
        };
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
