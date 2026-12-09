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
/// Theme H pins for BL-8 (D-058) — Deep Independent Review 2026-12-05. Signup's
/// trial auto-start walks the candidate plans Recommended first, then
/// DisplayOrder (D-026); a failed AssignAsync used to abandon the trial
/// outright, so one misconfigured recommended plan silently denied the trial
/// to every new signup. These tests pin the fall-through at the level the
/// Integration suite supports: the real OnboardingBusinessService composed
/// over fakes for its module ports (the trial path is best-effort by design,
/// so every scenario still expects the business creation itself to succeed).
/// </summary>
public sealed class OnboardingTrialFallThroughTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static PlanDto Plan(string name, bool recommended, int displayOrder, Guid versionId)
        => new(Guid.NewGuid(), name.ToUpperInvariant(), name, null, "Standard", PlanVisibility.Public,
            PlanStatus.Published, displayOrder, recommended, versionId, 1,
            1000m, 10000m, "PKR", 14, 3, Array.Empty<EntitlementInput>());

    private static PlanVersionDto Version(Guid id)
        => new(id, 1, "Version 1", PlanStatus.Published, 1000m, 10000m, "PKR", 14, 3,
            DateTime.UtcNow.AddDays(-1), Array.Empty<EntitlementInput>());

    private static SubscriptionSummaryDto Summary(Guid tenantId, Guid planVersionId)
        => new(Guid.NewGuid(), tenantId, Guid.NewGuid(), planVersionId, "Plan", 1,
            SubscriptionStatus.Trialing, BillingCycle.Monthly, 0m, "PKR",
            DateTime.UtcNow, null, DateTime.UtcNow.AddDays(14), null, 0, null,
            Array.Empty<EntitlementInput>());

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
    public async Task Failed_assignment_falls_through_to_the_next_candidate_plan()
    {
        // Recommended plan first (despite its higher DisplayOrder), then the rest.
        var recommendedVersion = Guid.NewGuid();
        var fallbackVersion = Guid.NewGuid();
        var recommended = Plan("Recommended", recommended: true, displayOrder: 9, recommendedVersion);
        var fallback = Plan("Fallback", recommended: false, displayOrder: 1, fallbackVersion);
        var subscriptions = new FakeSubscriptionService
        {
            Plans = new[] { fallback, recommended },
            CurrentVersions = new Dictionary<Guid, PlanVersionDto?>
            {
                [recommended.Id] = Version(recommendedVersion),
                [fallback.Id] = Version(fallbackVersion)
            },
            Assign = request => request.PlanVersionId == recommendedVersion
                ? SubscriptionResult<SubscriptionSummaryDto>.Fail("subscription.validation", "Misconfigured plan.")
                : SubscriptionResult<SubscriptionSummaryDto>.Success(Summary(request.TenantId, request.PlanVersionId))
        };

        var result = await ServiceWith(subscriptions).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.True(result.SubscriptionStarted);
        Assert.Equal("Fallback", result.PlanName);
        // Both candidates were tried, recommended first.
        Assert.Equal(new[] { recommendedVersion, fallbackVersion }, subscriptions.AssignAttempts);
    }

    [Fact]
    public async Task When_every_candidate_fails_the_business_is_still_created_without_a_trial()
    {
        var firstVersion = Guid.NewGuid();
        var secondVersion = Guid.NewGuid();
        var first = Plan("First", recommended: true, displayOrder: 1, firstVersion);
        var second = Plan("Second", recommended: false, displayOrder: 2, secondVersion);
        var subscriptions = new FakeSubscriptionService
        {
            Plans = new[] { first, second },
            CurrentVersions = new Dictionary<Guid, PlanVersionDto?>
            {
                [first.Id] = Version(firstVersion),
                [second.Id] = Version(secondVersion)
            },
            Assign = _ => SubscriptionResult<SubscriptionSummaryDto>.Fail("subscription.validation", "No good.")
        };

        var result = await ServiceWith(subscriptions).CreateBusinessAsync("Corner Shop");

        // Best effort by design (D-026): creation succeeds, no trial started,
        // and only after BOTH candidates were attempted.
        Assert.True(result.IsSuccess);
        Assert.Equal(TenantId, result.TenantId);
        Assert.False(result.SubscriptionStarted);
        Assert.Null(result.PlanName);
        Assert.Equal(new[] { firstVersion, secondVersion }, subscriptions.AssignAttempts);
    }

    [Fact]
    public async Task Plan_without_a_current_version_is_skipped_without_an_assignment_attempt()
    {
        var skippedVersion = Guid.NewGuid();
        var usableVersion = Guid.NewGuid();
        var skipped = Plan("FutureOnly", recommended: true, displayOrder: 1, skippedVersion);
        var usable = Plan("Usable", recommended: false, displayOrder: 2, usableVersion);
        var subscriptions = new FakeSubscriptionService
        {
            Plans = new[] { skipped, usable },
            CurrentVersions = new Dictionary<Guid, PlanVersionDto?>
            {
                // Subscription's contract resolves no current version for the
                // recommended plan (e.g. its newest version is future-dated).
                [skipped.Id] = null,
                [usable.Id] = Version(usableVersion)
            },
            Assign = request => SubscriptionResult<SubscriptionSummaryDto>.Success(Summary(request.TenantId, request.PlanVersionId))
        };

        var result = await ServiceWith(subscriptions).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.True(result.SubscriptionStarted);
        Assert.Equal("Usable", result.PlanName);
        Assert.Equal(new[] { usableVersion }, subscriptions.AssignAttempts);
    }

    [Fact]
    public async Task Existing_subscription_stops_the_walk_and_counts_as_started()
    {
        var firstVersion = Guid.NewGuid();
        var secondVersion = Guid.NewGuid();
        var first = Plan("First", recommended: true, displayOrder: 1, firstVersion);
        var second = Plan("Second", recommended: false, displayOrder: 2, secondVersion);
        var subscriptions = new FakeSubscriptionService
        {
            Plans = new[] { first, second },
            CurrentVersions = new Dictionary<Guid, PlanVersionDto?>
            {
                [first.Id] = Version(firstVersion),
                [second.Id] = Version(secondVersion)
            },
            Assign = _ => SubscriptionResult<SubscriptionSummaryDto>.Fail("subscription.exists", "Already subscribed.", 409)
        };

        var result = await ServiceWith(subscriptions).CreateBusinessAsync("Corner Shop");

        Assert.True(result.IsSuccess);
        Assert.True(result.SubscriptionStarted);
        Assert.Null(result.PlanName);
        // The walk stops: the second candidate is never attempted.
        Assert.Equal(new[] { firstVersion }, subscriptions.AssignAttempts);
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
        public Task<TenantResult> DeleteAsync(Guid id, CancellationToken ct = default)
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

        public Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, CancellationToken ct = default)
            => Task.FromResult(new SubscriptionPage<PlanDto>(Plans, page, pageSize, Plans.Count));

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
