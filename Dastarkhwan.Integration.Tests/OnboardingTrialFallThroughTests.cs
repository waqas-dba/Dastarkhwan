using CoreKit.Access.Contracts;
using CoreKit.Identity.Common;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Onboarding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// D-175 (owner 2026-12-28) pins, reversing D-146F's merchant
/// selection leg: business creation auto-assigns the platform
/// default plan exactly once, by tenant id, with no plan/cycle/
/// trial/price input anywhere on the request. The merchant never
/// lists or picks a plan here; no auto-trial returns (the
/// assignment service forces trial 0). A missing/failing assigner
/// leaves an honest setup_pending shell — never fake success,
/// never a deleted tenant.
/// </summary>
public sealed class OnboardingTrialFallThroughTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static OnboardingBusinessService ServiceWith(
        FakeDefaultPlanAssigner? assigner)
    {
        var services = new ServiceCollection();
        if (assigner is not null)
            services.AddSingleton<IDefaultPlanAssignmentService>(assigner);
        return new OnboardingBusinessService(
            new FakeTenantService(), new FakeAccessMaintenance(), new FakeAuthService(),
            services.BuildServiceProvider(),
            NullLogger<OnboardingBusinessService>.Instance);
    }

    [Fact]
    public async Task Business_creation_auto_assigns_the_default_plan_once_by_tenant()
    {
        var periodEnd = new DateTime(2027, 1, 27, 0, 0, 0, DateTimeKind.Utc);
        var assigner = new FakeDefaultPlanAssigner
        {
            Result = new DefaultAssignmentDto(
                "assigned", true, "Basic", "Pending", 2500m, "PKR",
                periodEnd, "Your shop is on the Basic plan. Please pay the first bill to start.")
        };

        var result = await ServiceWith(assigner).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.Equal(TenantId, result.TenantId);
        Assert.Equal(new[] { TenantId }, assigner.Calls);
        Assert.Equal("assigned", result.AssignmentState);
        Assert.True(result.SubscriptionStarted);
        Assert.Equal("Basic", result.PlanName);
        Assert.Equal("Pending", result.SubscriptionStatus);
        Assert.Equal(2500m, result.AmountDue);
        Assert.Equal("PKR", result.Currency);
        Assert.Equal(periodEnd, result.PeriodEndsAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task Existing_subscription_wins_and_is_reported_as_existing()
    {
        var assigner = new FakeDefaultPlanAssigner
        {
            Result = new DefaultAssignmentDto(
                "existing", true, "Premium", "Active", 0m, "PKR", null,
                "Your shop already has a plan.")
        };

        var result = await ServiceWith(assigner).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.Equal("existing", result.AssignmentState);
        Assert.True(result.SubscriptionStarted);
        Assert.Equal("Premium", result.PlanName);
    }

    [Fact]
    public async Task Missing_default_is_setup_pending_with_no_fake_subscription()
    {
        var assigner = new FakeDefaultPlanAssigner
        {
            Result = new DefaultAssignmentDto(
                "setup_pending", false, null, null, null, null, null,
                "Your shop is created. We are finishing its plan setup.")
        };

        var result = await ServiceWith(assigner).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.Equal("setup_pending", result.AssignmentState);
        Assert.False(result.SubscriptionStarted);
        Assert.Null(result.PlanName);
        Assert.Null(result.SubscriptionStatus);
        Assert.Null(result.AmountDue);
    }

    [Fact]
    public async Task Unwired_or_throwing_assigner_still_creates_shell_as_setup_pending()
    {
        var unwired = await ServiceWith(null).CreateBusinessAsync("Corner Shop");
        Assert.True(unwired.IsSuccess);
        Assert.Equal("setup_pending", unwired.AssignmentState);
        Assert.False(unwired.SubscriptionStarted);

        var throwing = new FakeDefaultPlanAssigner
        {
            Failure = new InvalidOperationException("boom")
        };
        var result = await ServiceWith(throwing).CreateBusinessAsync("Corner Shop");
        Assert.True(result.IsSuccess);
        Assert.Equal(TenantId, result.TenantId);
        Assert.Equal("setup_pending", result.AssignmentState);
        Assert.False(result.SubscriptionStarted);
        Assert.Null(result.PlanName);
    }

    private sealed class FakeDefaultPlanAssigner : IDefaultPlanAssignmentService
    {
        public DefaultAssignmentDto? Result { get; init; }
        public Exception? Failure { get; init; }
        public List<Guid> Calls { get; } = new();

        public Task<DefaultAssignmentDto> AssignDefaultPlanAsync(
            Guid tenantId, CancellationToken ct = default)
        {
            Calls.Add(tenantId);
            if (Failure is not null) throw Failure;
            return Task.FromResult(Result!);
        }
    }

    private sealed class FakeAuthService : IAuthService
    {
        public Task<IdentityResult<UserDto>> GetCurrentUserAsync(CancellationToken ct = default)
            => Task.FromResult(IdentityResult.Success(new UserDto
            {
                Id = Guid.NewGuid(), Email = "owner@example.test",
                IsActive = true, EmailConfirmed = true
            }));

        public Task<IdentityResult<LoginResponse>> LoginAsync(LoginRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IdentityResult<LoginResponse>> RefreshAsync(RefreshTokenRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IdentityResult> LogoutAsync(RefreshTokenRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IdentityResult> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IdentityResult<UserDto>> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
    }

    private sealed class FakeTenantService : ITenantService
    {
        public Task<TenantResult<OnboardingTenantOutcome>> EnsureOnboardingTenantAsync(
            CreateTenantRequest request, Guid ownerUserId, CancellationToken ct = default)
            => Task.FromResult(TenantResult.Success(new OnboardingTenantOutcome(
                new TenantDto { Id = TenantId, Name = request.Name, Status = TenantStatus.Active },
                AlreadyExisted: false)));

        public Task<TenantResult<TenantPagedResult<TenantDto>>> ListAsync(TenantListQuery query, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> GetAsync(Guid id, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> GetCurrentAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> CreateAsync(CreateTenantRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> UpdateAsync(Guid id, UpdateTenantRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> ActivateAsync(Guid id, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> SuspendAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> ArchiveAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult<TenantDto>> RestoreAsync(Guid id, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<TenantResult> DeleteAsync(Guid id, ChangeTenantStatusRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
    }

    private sealed class FakeAccessMaintenance : IAccessMaintenance
    {
        public Task RevokeTenantMembershipAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task SetSystemRoleAsync(AccessScope scope, Guid userId, string roleName, bool shouldHaveRole, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task SetPlatformUserRolesAsync(Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
