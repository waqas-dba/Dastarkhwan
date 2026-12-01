using CoreKit.Access.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Models;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Integration.Onboarding;
using Microsoft.EntityFrameworkCore;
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
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly ITenantService _tenantService;
    private readonly ITenantMembershipService _membershipService;
    private readonly IAccessMaintenance _maintenance;
    private readonly IAuthService _auth;
    private readonly ILogger<OnboardingBusinessService> _logger;
    private readonly TenantDbContext? _tenantDb;

    public OnboardingBusinessService(
        ITenantService tenantService,
        ITenantMembershipService membershipService,
        IAccessMaintenance maintenance,
        IAuthService auth,
        ILogger<OnboardingBusinessService> logger,
        TenantDbContext? tenantDb = null)
    {
        _tenantService = tenantService;
        _membershipService = membershipService;
        _maintenance = maintenance;
        _auth = auth;
        _logger = logger;
        _tenantDb = tenantDb;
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

        if (_tenantDb is not null && _tenantDb.Database.ProviderName == NpgsqlProviderName && _tenantDb.Database.CurrentTransaction is null)
        {
            var strategy = _tenantDb.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _tenantDb.Database.BeginTransactionAsync(ct);
                var lockKey = $"onboarding.business:{user.Id:N}";
                await _tenantDb.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

                var res = await CreateOrReturnExistingAsync(user.Id, name, slug, ct);
                if (res.IsSuccess)
                    await tx.CommitAsync(ct);
                else
                    await tx.RollbackAsync(ct);
                return res;
            });
        }

        var result = await CreateOrReturnExistingAsync(user.Id, name, slug, ct);

        // The tenant transaction has committed by now. Idempotent: does nothing if the roles already exist.
        if (result.IsSuccess && result.TenantId is { } createdTenantId)
            await _maintenance.ProvisionScopeAsync(AccessScope.ForTenant(createdTenantId), ct);

        return result;
    }

    private async Task<OnboardingBusinessResult> CreateOrReturnExistingAsync(
        Guid userId, string name, string? slug, CancellationToken ct)
    {
        // Idempotent: if the caller already owns an active tenant, return it instead of creating a duplicate.
        var memberships = await _membershipService.ListForUserAsync(userId, ct);
        if (memberships.IsSuccess)
        {
            var existingOwnerTenant = memberships.Value
                .FirstOrDefault(m => m.IsOwner && m.Status == TenantStatus.Active);
            if (existingOwnerTenant is not null)
            {
                _logger.LogInformation(
                    "User {UserId} already owns tenant {TenantId} ({Slug}); returning existing.", userId,
                    existingOwnerTenant.TenantId, existingOwnerTenant.Slug);
                return new OnboardingBusinessResult
                {
                    IsSuccess = true,
                    AlreadyExisted = true,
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
                OwnerUserId = userId
            },
            userId,
            ct);

        if (createResult.IsFailure)
        {
            var err = createResult.Error!;
            _logger.LogWarning(
                "Business creation failed for user {UserId}: {Error}", userId, err.Message);
            return new OnboardingBusinessResult
            {
                IsSuccess = false,
                Error = err.Message,
                ErrorCode = err.Code,
                StatusCode = MapStatusCode(err.Kind)
            };
        }

        var tenantId = createResult.Value.Id;

        // Ensure default Access roles (Owner, Manager, Cashier) exist for the tenant scope.
        await _maintenance.ProvisionScopeAsync(AccessScope.ForTenant(tenantId), ct);

        _logger.LogInformation(
            "User {UserId} created business {TenantId} ({Slug}) with name '{Name}'.",
            userId, tenantId, createResult.Value.Slug, createResult.Value.Name);

        return new OnboardingBusinessResult
        {
            IsSuccess = true,
            TenantId = tenantId,
            Slug = createResult.Value.Slug,
            Name = createResult.Value.Name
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
