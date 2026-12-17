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
/// D-146F (owner directive 2026-12-10) pins: business creation starts NO
/// subscription. Plan selection is the owner's explicit onboarding step
/// (POST /subscription/plans), superseding D-026's automatic
/// recommended-plan trial (and the BL-8 fall-through walk it needed).
/// These tests pin that CreateBusinessAsync never lists plans and never
/// assigns one, while still creating the business.
/// </summary>
public sealed class OnboardingTrialFallThroughTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static OnboardingBusinessService ServiceWith(FakeSubscriptionService subscriptions)
    {
        var provider = new ServiceCollection()
            .AddSingleton<ISubscriptionService>(subscriptions)
            .BuildServiceProvider();
        return new OnboardingBusinessService(
            new FakeTenantService(), new FakeAccessMaintenance(), new FakeAuthService(),
            provider, NullLogger<OnboardingBusinessService>.Instance);
    }

    [Fact]
    public async Task Business_creation_starts_no_subscription_and_never_assigns_a_plan()
    {
        var subscriptions = new FakeSubscriptionService();

        var result = await ServiceWith(subscriptions).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.Equal(TenantId, result.TenantId);
        Assert.False(result.SubscriptionStarted);
        Assert.Null(result.PlanName);
        Assert.Equal(0, subscriptions.ListPlansCalls);
        Assert.Empty(subscriptions.AssignAttempts);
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

    private sealed class FakeSubscriptionService : ISubscriptionService
    {
        public IReadOnlyList<PlanDto> Plans { get; init; } = Array.Empty<PlanDto>();
        public IReadOnlyDictionary<Guid, PlanVersionDto?> CurrentVersions { get; init; }
            = new Dictionary<Guid, PlanVersionDto?>();
        public Func<AssignSubscriptionRequest, SubscriptionResult<SubscriptionSummaryDto>> Assign { get; init; }
            = _ => throw new InvalidOperationException("Assign behaviour not configured.");
        public List<Guid> AssignAttempts { get; } = new();
        public int ListPlansCalls { get; private set; }

        public Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, CancellationToken ct = default)
        {
            ListPlansCalls++;
            return Task.FromResult(new SubscriptionPage<PlanDto>(Plans, page, pageSize, Plans.Count));
        }

        public Task<PlanVersionDto?> GetCurrentPlanVersionAsync(Guid planId, CancellationToken ct = default)
            => Task.FromResult(CurrentVersions.TryGetValue(planId, out var version) ? version : null);

        public Task<SubscriptionResult<SubscriptionSummaryDto>> AssignAsync(AssignSubscriptionRequest request, CancellationToken ct = default)
        {
            AssignAttempts.Add(request.PlanVersionId);
            return Task.FromResult(Assign(request));
        }

        public Task<SubscriptionResult<PlanDto>> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<PlanDto>> UpdateDraftAsync(Guid planId, UpdateDraftPlanRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<PlanDto>> CreateNextDraftAsync(Guid planId, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<PlanDto>> PublishAsync(Guid planId, PublishPlanRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<PlanDto>> SetPlanStatusAsync(Guid planId, PlanStatus status, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<FeatureDto>> CreateFeatureAsync(CreateFeatureRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<FeatureDto>> SetFeatureActiveAsync(string key, bool active, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PlanVersionDto>> ListPlanVersionsAsync(Guid planId, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> SetOverridesAsync(Guid tenantId, IReadOnlyList<EntitlementInput> overrides, ChangeSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> SuspendAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> ReactivateAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendTrialAsync(Guid tenantId, int additionalDays, ChangeSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendGracePeriodAsync(Guid tenantId, ExtendGracePeriodRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<InvoiceDto>> ListInvoicesAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<ManualPaymentDto>> VerifyPaymentAsync(Guid paymentId, bool approve, VerifyManualPaymentRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<ManualPaymentDto>> RecordCashPaymentAsync(Guid tenantId, RecordCashPaymentRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<ManualPaymentDto>> ListPendingPaymentsAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<DuePaymentDto>> ListDuePaymentsAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<PaymentInstructionDto>> UpsertPaymentInstructionAsync(UpsertPaymentInstructionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PaymentInstructionDto>> ListPaymentInstructionsAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<bool>> DeletePaymentInstructionAsync(Guid id, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<SubscriptionSummaryDto>> ListSubscriptionsAsync(Guid? tenantId, SubscriptionStatus? status, int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<SubscriptionAuditDto>> ListAuditAsync(Guid? tenantId, int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> GetCurrentAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> RequestPlanAsync(TenantPlanRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> RequestChangeAsync(ChangePlanRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<SubscriptionSummaryDto>> RequestCancellationAsync(CancelSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<InvoiceDto>> RenewAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<InvoiceDto>> ListTenantInvoicesAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<InvoiceDto>> GetTenantInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<ManualPaymentDto>> SubmitPaymentAsync(SubmitManualPaymentRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<ManualPaymentDto>> ListTenantPaymentsAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PaymentInstructionDto>> ListTenantPaymentInstructionsAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<TenantSubscriptionAuditDto>> ListTenantAuditAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<SubscriptionSummaryDto>> ListTenantSubscriptionHistoryAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionPage<TenantAlertDto>> ListTenantAlertsAsync(int page, int pageSize, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<int>> GetUnreadAlertCountAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SubscriptionResult<TenantAlertDto>> MarkAlertReadAsync(Guid alertId, CancellationToken ct = default)
            => throw new NotImplementedException();
    }
}
