using CoreKit.Access.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Onboarding;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Onboarding;

/// <summary>Result of a self-service business creation attempt.</summary>
public sealed class OnboardingBusinessResult
{
    public bool IsSuccess { get; init; }
    public Guid? TenantId { get; init; }
    public string? Slug { get; init; }
    public string? Name { get; init; }
    public string? Error { get; init; }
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
    private readonly ITenantMembershipService _membershipService;
    private readonly IAccessMaintenance _maintenance;
    private readonly IAuthService _auth;
    private readonly ILogger<OnboardingBusinessService> _logger;

    public OnboardingBusinessService(
        ITenantService tenantService,
        ITenantMembershipService membershipService,
        IAccessMaintenance maintenance,
        IAuthService auth,
        ILogger<OnboardingBusinessService> logger)
    {
        _tenantService = tenantService;
        _membershipService = membershipService;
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
            return new OnboardingBusinessResult { IsSuccess = false, Error = "not_authenticated" };
        }

        var user = current.Value;

        if (!user.IsActive)
        {
            _logger.LogWarning("Business creation attempted by inactive user {UserId}.", user.Id);
            return new OnboardingBusinessResult { IsSuccess = false, Error = "account_inactive" };
        }

        if (!user.EmailConfirmed)
        {
            _logger.LogWarning("Business creation attempted by unverified user {UserId}.", user.Id);
            return new OnboardingBusinessResult { IsSuccess = false, Error = "email_not_confirmed" };
        }

        // Idempotent: if the caller already owns an active tenant, return it instead of creating a duplicate.
        var memberships = await _membershipService.ListForUserAsync(user.Id, ct);
        if (memberships.IsSuccess)
        {
            var existingOwnerTenant = memberships.Value
                .FirstOrDefault(m => m.IsOwner && m.Status == TenantStatus.Active);
            if (existingOwnerTenant is not null)
            {
                _logger.LogInformation(
                    "User {UserId} already owns tenant {TenantId} ({Slug}); returning existing.", user.Id,
                    existingOwnerTenant.TenantId, existingOwnerTenant.Slug);
                return new OnboardingBusinessResult
                {
                    IsSuccess = true,
                    TenantId = existingOwnerTenant.TenantId,
                    Slug = existingOwnerTenant.Slug,
                    Name = existingOwnerTenant.Name
                };
            }
        }

        var createResult = await _tenantService.CreateTenantForOnboardingAsync(
            new CreateTenantRequest
            {
                Name = name,
                Slug = slug,
                ActivateImmediately = true,
                OwnerUserId = user.Id
            },
            user.Id,
            ct);

        if (createResult.IsFailure)
        {
            _logger.LogWarning(
                "Business creation failed for user {UserId}: {Error}", user.Id,
                createResult.Error?.Message);
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = createResult.Error?.Message ?? "tenant_creation_failed"
            };
        }

        var tenantId = createResult.Value.Id;

        // Provision default Access roles (Owner, Manager, Cashier) for the tenant scope.
        await _maintenance.ProvisionScopeAsync(AccessScope.ForTenant(tenantId), ct);

        _logger.LogInformation(
            "User {UserId} created business {TenantId} ({Slug}) with name '{Name}'.",
            user.Id, tenantId, createResult.Value.Slug, createResult.Value.Name);

        return new OnboardingBusinessResult
        {
            IsSuccess = true,
            TenantId = tenantId,
            Slug = createResult.Value.Slug,
            Name = createResult.Value.Name
        };
    }
}
