using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Identity.Common;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Entities;
using Dastarkhwan.Integration.Onboarding;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// OB-03: derived readiness on GET /onboarding/status. The §G scenario
/// matrix (business-no-store through setup-complete), permission shaping
/// (billing only behind subscription.view; branch-partial scope),
/// membership-validated tenant selection, and freshness (a flipped fact
/// flips the next read — nothing is cached or persisted).
/// </summary>
public sealed class OnboardingReadinessTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid BranchId = Guid.NewGuid();
    private static readonly Guid OtherBranchId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private sealed class Harness
    {
        public bool EmailConfirmed = true;
        public bool IsOwner = true;
        public TenantStatus TenantStatus = TenantStatus.Active;
        public bool HasMembership = true;
        public StoreReadinessDto? Store;
        public SubscriptionStateSummaryDto Subscription = new(
            SubscriptionStates.None, false, null, false, false);
        public CatalogMenuSummaryDto Menu = CatalogMenuSummaryDto.None;
        public HashSet<string> Permissions = new();
        public List<BranchAccessDto> BranchAccess = new();

        public OnboardingStatusService Service() => new(
            new FakeAuth(EmailConfirmed), new FakeMemberships(this), new FakeTenantInfos(this),
            storeReadiness: new FakeStoreReader(this),
            subscriptionState: new FakeSubscriptionReader(this),
            menuSummary: new FakeMenuReader(this),
            access: new FakeAccess(this));

        public async Task<OnboardingReadiness> ReadinessAsync(Guid? tenantId = null)
        {
            var outcome = await Service().GetAsync(tenantId);
            Assert.False(outcome.TenantNotFound);
            Assert.NotNull(outcome.Status);
            Assert.NotNull(outcome.Status!.Readiness);
            return outcome.Status.Readiness!;
        }
    }

    private static StoreBranchReadinessDto Branch(
        Guid id, bool isMain, StoreBranchStatus status, params string[] missingCodes)
        => new(id, isMain ? "Main" : "Second", isMain ? "main" : "second", isMain, status,
            missingCodes.Select(c => new StoreMissingItem(c, c)).ToArray(),
            DineInEnabled: false, TakeawayEnabled: true, WhatsAppOrderingEnabled: false,
            DeliveryEnabled: false, CashAtCounterEnabled: true, CashOnDeliveryEnabled: true);

    private static StoreReadinessDto Store(
        StoreStatus status = StoreStatus.Active, bool isPublic = true,
        StoreBranchReadinessDto? main = null, params StoreBranchReadinessDto[] others)
    {
        main ??= Branch(BranchId, true, StoreBranchStatus.Active);
        var branches = new[] { main }.Concat(others).ToArray();
        return new StoreReadinessDto(
            Guid.NewGuid(), TenantId, "shop", status, isPublic, HasLogo: true,
            Array.Empty<StoreMissingItem>(), branches, main.BranchId,
            new BranchAvailabilityDto(main.BranchId, true,
                Array.Empty<BranchHoursIntervalDto>(), null, null),
            new[]
            {
                new BranchChannelEligibilityDto(main.BranchId, BranchChannel.Takeaway,
                    true, true, true, true),
                new BranchChannelEligibilityDto(main.BranchId, BranchChannel.Delivery,
                    true, false, true, false),
            });
    }

    private static SubscriptionStateSummaryDto Entitled() => new(
        SubscriptionStates.Active, true, SubscriptionStatus.Active, false, false);

    private static CatalogMenuSummaryDto PublishedMenu() => new(
        true, Guid.NewGuid(), true, 1, false, 3, true,
        Array.Empty<string>(), null);

    private static OnboardingRequirement Req(OnboardingReadiness r, string key)
        => r.Requirements.Single(x => x.Key == key);

    // --- §G scenarios -------------------------------------------------------

    [Fact]
    public async Task Scenario1_BusinessNoStore_NextStepStore_NotReady()
    {
        var h = new Harness { Store = null };
        var r = await h.ReadinessAsync();
        Assert.Equal("store.created", r.NextStep);
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "store.created").State);
        Assert.Equal(OnboardingRequirementStates.Blocked, Req(r, "branch.exists").State);
        Assert.False(r.SetupComplete);
        Assert.False(r.TradingNow);
    }

    [Fact]
    public async Task Scenario2_StoreNoPlan_NextStepPlan()
    {
        var h = new Harness { Store = Store() };
        var r = await h.ReadinessAsync();
        Assert.Equal("plan.entitled", r.NextStep);
        Assert.False(r.SetupComplete);
    }

    [Fact]
    public async Task Scenario3_PlanNoBranch_NextStepBranch()
    {
        var store = Store() with
        {
            Branches = Array.Empty<StoreBranchReadinessDto>(),
            MainBranchId = null, MainBranchAvailability = null,
            MainBranchChannels = Array.Empty<BranchChannelEligibilityDto>(),
        };
        var h = new Harness { Store = store, Subscription = Entitled(), Menu = PublishedMenu() };
        var r = await h.ReadinessAsync();
        Assert.Equal("branch.exists", r.NextStep);
        Assert.False(r.SetupComplete);
        Assert.False(r.TradingNow);
    }

    [Fact]
    public async Task Scenario4_BranchHoursIncomplete_NextStepHours_WithCode()
    {
        var h = new Harness
        {
            Store = Store(main: Branch(BranchId, true, StoreBranchStatus.Draft,
                StoreMissingCodes.BranchHours)),
            Subscription = Entitled(), Menu = PublishedMenu(),
        };
        var r = await h.ReadinessAsync();
        Assert.Equal("branch.hours", r.NextStep);
        Assert.Contains(StoreMissingCodes.BranchHours, Req(r, "branch.hours").MissingCodes);
        Assert.False(r.SetupComplete);
    }

    [Fact]
    public async Task Scenario5_DeliveryEnabledNoCoverage_ConditionalLeg()
    {
        var main = Branch(BranchId, true, StoreBranchStatus.Draft,
            StoreMissingCodes.BranchDeliveryCoverage) with
        { DeliveryEnabled = true, TakeawayEnabled = false };
        var h = new Harness { Store = Store(main: main), Subscription = Entitled(), Menu = PublishedMenu() };
        var r = await h.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "branch.delivery_coverage").State);
        Assert.Equal("branch.delivery_coverage", r.NextStep);
        Assert.False(r.SetupComplete);

        // Delivery off: the leg is not applicable and never blocks.
        var off = new Harness { Store = Store(), Subscription = Entitled(), Menu = PublishedMenu() };
        var r2 = await off.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.NotApplicable,
            Req(r2, "branch.delivery_coverage").State);
        Assert.True(r2.SetupComplete);
    }

    [Fact]
    public async Task Scenario5b_ActiveBranchDeliveryCoverageBroken_WarningNotBlocker()
    {
        var main = Branch(BranchId, true, StoreBranchStatus.Active,
            StoreMissingCodes.BranchDeliveryCoverage) with { DeliveryEnabled = true };
        var store = Store(main: main) with
        {
            MainBranchChannels = new[]
            {
                new BranchChannelEligibilityDto(BranchId, BranchChannel.Takeaway, true, true, true, true),
                new BranchChannelEligibilityDto(BranchId, BranchChannel.Delivery, true, true, true, true),
            },
        };
        var h = new Harness { Store = store, Subscription = Entitled(), Menu = PublishedMenu() };
        var r = await h.ReadinessAsync();
        Assert.True(r.SetupComplete);
        Assert.True(r.TradingNow); // takeaway still trades
        Assert.Contains(r.Warnings, w => w.Code == "branch.delivery_coverage");
        var delivery = Assert.Single(r.Branches).Channels!
            .Single(c => c.Channel == nameof(BranchChannel.Delivery));
        Assert.False(delivery.IsEligible); // coverage folded in
    }

    [Fact]
    public async Task Scenario6_CategoryNoProduct_MenuSellableMissing()
    {
        var menu = new CatalogMenuSummaryDto(true, Guid.NewGuid(), false, 0, false, 0, true,
            new[] { "catalog.publish_no_sellable_items" }, null);
        var h = new Harness { Store = Store(), Subscription = Entitled(), Menu = menu };
        var r = await h.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.Satisfied, Req(r, "menu.category").State);
        Assert.Equal("menu.sellable_item", r.NextStep);
        Assert.False(r.SetupComplete);
    }

    [Fact]
    public async Task Scenario7_ProductUnpublished_MenuPublishedMissing()
    {
        var menu = new CatalogMenuSummaryDto(true, Guid.NewGuid(), false, 0, false, 0, true,
            Array.Empty<string>(), null);
        var h = new Harness { Store = Store(), Subscription = Entitled(), Menu = menu };
        var r = await h.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.Satisfied, Req(r, "menu.sellable_item").State);
        Assert.Equal("menu.published", r.NextStep);
        Assert.False(r.SetupComplete);
        Assert.False(r.TradingNow);
    }

    [Fact]
    public async Task Scenario8_PaymentPendingReview_OwnerSeesPendingReview()
    {
        var h = new Harness
        {
            Store = Store(),
            Subscription = new SubscriptionStateSummaryDto(
                SubscriptionStates.PendingReview, false, SubscriptionStatus.Pending, true, true),
        };
        var r = await h.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.PendingReview, Req(r, "plan.entitled").State);
        Assert.Equal("plan.entitled", r.NextStep);
        Assert.Equal(SubscriptionStates.PendingReview, r.Plan!.State);
        Assert.True(r.Plan.PaymentPendingReview);
    }

    [Fact]
    public async Task Scenario9_PaymentVerified_NextReadFlips()
    {
        var h = new Harness
        {
            Store = Store(), Menu = PublishedMenu(),
            Subscription = new SubscriptionStateSummaryDto(
                SubscriptionStates.PendingReview, false, SubscriptionStatus.Pending, true, true),
        };
        var before = await h.ReadinessAsync();
        Assert.False(before.SetupComplete);

        h.Subscription = Entitled(); // platform verifies the payment
        var after = await h.ReadinessAsync();
        Assert.Equal(OnboardingRequirementStates.Satisfied, Req(after, "plan.entitled").State);
        Assert.True(after.SetupComplete);
        Assert.True(after.TradingNow);
        Assert.Null(after.NextStep);
    }

    [Fact]
    public async Task Scenario10_SetupComplete_TradingNowSeparateFromClosedHours()
    {
        var store = Store() with
        {
            MainBranchChannels = new[]
            {
                new BranchChannelEligibilityDto(BranchId, BranchChannel.Takeaway,
                    true, true, false, false),
            },
        };
        var h = new Harness { Store = store, Subscription = Entitled(), Menu = PublishedMenu() };
        var r = await h.ReadinessAsync();
        Assert.True(r.SetupComplete);   // closed at night ≠ incomplete
        Assert.False(r.TradingNow);
        Assert.Null(r.NextStep);
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "ordering.eligible").State);
    }

    [Fact]
    public async Task Scenario10c_SetupCompleteButInactive_NextStepIsActivation()
    {
        // Everything configured (entitled, main branch complete, menu
        // live) but neither shop nor branch opened yet: setup-complete
        // is true, trading is false, and nextStep names the activation
        // leg — it is NOT null just because setup is complete.
        var h = new Harness
        {
            Store = Store(status: StoreStatus.Draft, isPublic: false,
                main: Branch(BranchId, true, StoreBranchStatus.Draft)),
            Subscription = Entitled(), Menu = PublishedMenu(),
        };
        var r = await h.ReadinessAsync();
        Assert.True(r.SetupComplete);
        Assert.False(r.TradingNow);
        Assert.Equal("store.active", r.NextStep);
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "store.active").State);
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "branch.active").State);
        Assert.Equal(OnboardingRequirementStates.Blocked, Req(r, "storefront.visible").State);
    }

    [Fact]
    public async Task Scenario10b_LapsedPlan_BlockerNotWizardReopen()
    {
        var h = new Harness
        {
            Store = Store(), Menu = PublishedMenu(),
            Subscription = new SubscriptionStateSummaryDto(
                SubscriptionStates.Expired, false, SubscriptionStatus.Expired, true, false),
        };
        var r = await h.ReadinessAsync();
        Assert.False(r.SetupComplete);
        Assert.False(r.TradingNow);
        Assert.Equal("plan.entitled", r.NextStep);
        // Configuration legs stay satisfied — only the plan leg regressed.
        Assert.Equal(OnboardingRequirementStates.Satisfied, Req(r, "branch.hours").State);
        Assert.Equal(OnboardingRequirementStates.Satisfied, Req(r, "menu.published").State);
    }

    [Fact]
    public async Task UnpublishedChangesWhileLive_WarningNeverBlocks()
    {
        var menu = PublishedMenu() with { HasUnpublishedChanges = true };
        var h = new Harness { Store = Store(), Subscription = Entitled(), Menu = menu };
        var r = await h.ReadinessAsync();
        Assert.True(r.SetupComplete);
        Assert.Contains(r.Warnings, w => w.Code == "menu.unpublished_changes");
    }

    [Fact]
    public async Task SuspendedTenant_Blocker_NoNextStep()
    {
        var h = new Harness
        {
            TenantStatus = TenantStatus.Suspended,
            Store = Store(), Subscription = Entitled(), Menu = PublishedMenu(),
        };
        var r = await h.ReadinessAsync();
        Assert.False(r.SetupComplete);
        Assert.False(r.TradingNow);
        Assert.Null(r.NextStep);
        Assert.Equal(OnboardingRequirementStates.Blocked, Req(r, "business.created").State);
        Assert.Contains(r.Warnings, w => w.Code == "tenant.suspended");
    }

    [Fact]
    public async Task VerifyEmailStage_ReadinessNamesAccountLeg()
    {
        var h = new Harness { EmailConfirmed = false };
        var outcome = await h.Service().GetAsync();
        Assert.Equal(OnboardingStages.VerifyEmail, outcome.Status!.Stage);
        var r = outcome.Status.Readiness!;
        Assert.Equal("account.verified", r.NextStep);
        Assert.False(r.SetupComplete);
    }

    // --- Shaping ------------------------------------------------------------

    [Fact]
    public async Task NonBillingMember_SeesEntitledOnly_NoPaymentDetail()
    {
        var h = new Harness
        {
            IsOwner = false,
            Permissions = new HashSet<string> { StorePermissionNames.View },
            Store = Store(),
            Subscription = new SubscriptionStateSummaryDto(
                SubscriptionStates.PendingReview, false, SubscriptionStatus.Pending, true, true),
        };
        var r = await h.ReadinessAsync();
        // Pending-review collapses to plain missing; no billing fields.
        Assert.Equal(OnboardingRequirementStates.Missing, Req(r, "plan.entitled").State);
        Assert.False(r.Plan!.Entitled);
        Assert.Null(r.Plan.State);
        Assert.Null(r.Plan.InvoiceOutstanding);
        Assert.Null(r.Plan.PaymentPendingReview);
        Assert.Equal(OnboardingReadinessScopes.Tenant, r.Scope);
    }

    [Fact]
    public async Task BranchScopedMember_SeesOnlyAuthorizedBranches_VerdictsNull()
    {
        // Main branch itself is incomplete — its missing codes must not
        // leak to a caller authorized only for the other branch.
        var store = Store(
            main: Branch(BranchId, true, StoreBranchStatus.Draft,
                StoreMissingCodes.BranchHours, StoreMissingCodes.BranchAddress,
                StoreMissingCodes.BranchPaymentMethod),
            others: Branch(OtherBranchId, false, StoreBranchStatus.Draft,
                StoreMissingCodes.BranchHours));
        var h = new Harness
        {
            IsOwner = false,
            Store = store, Subscription = Entitled(), Menu = PublishedMenu(),
            BranchAccess = new List<BranchAccessDto>
            {
                new(OtherBranchId, new[] { "Branch Manager" },
                    new[] { StorePermissionNames.View }),
            },
        };
        var r = await h.ReadinessAsync();
        Assert.Equal(OnboardingReadinessScopes.BranchPartial, r.Scope);
        Assert.Null(r.SetupComplete);
        Assert.Null(r.TradingNow);
        var branch = Assert.Single(r.Branches);
        Assert.Equal(OtherBranchId, branch.BranchId);
        // Main branch not in view: branch legs blocked, no branch nextStep,
        // and no main-branch missing codes on any requirement.
        Assert.Equal(OnboardingRequirementStates.Blocked, Req(r, "branch.hours").State);
        Assert.Null(r.NextStep);
        Assert.All(
            r.Requirements.Where(x => x.Key.StartsWith("branch.", StringComparison.Ordinal)),
            x => Assert.Empty(x.MissingCodes));
    }

    // --- Tenant selection ---------------------------------------------------

    [Fact]
    public async Task ExplicitTenant_NonMemberRefusedLikeMissing()
    {
        var h = new Harness { Store = Store() };
        var outcome = await h.Service().GetAsync(Guid.NewGuid());
        Assert.True(outcome.TenantNotFound);
        Assert.Null(outcome.Status);
    }

    [Fact]
    public async Task ExplicitTenant_MemberSelected()
    {
        var h = new Harness { Store = Store(), Subscription = Entitled(), Menu = PublishedMenu() };
        var r = await h.ReadinessAsync(TenantId);
        Assert.Equal(TenantId, r.TenantId);
        Assert.True(r.SetupComplete);
    }

    // --- Fakes --------------------------------------------------------------

    private sealed class FakeAuth(bool confirmed) : IAuthService
    {
        public Task<IdentityResult<UserDto>> GetCurrentUserAsync(CancellationToken ct = default)
            => Task.FromResult(IdentityResult.Success(new UserDto
            {
                Id = UserId, Email = "owner@example.test",
                IsActive = true, EmailConfirmed = confirmed,
            }));
        public Task<IdentityResult<LoginResponse>> LoginAsync(LoginRequest r, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdentityResult<LoginResponse>> RefreshAsync(RefreshTokenRequest r, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdentityResult> LogoutAsync(RefreshTokenRequest r, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdentityResult> ChangePasswordAsync(ChangePasswordRequest r, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdentityResult<UserDto>> UpdateProfileAsync(UpdateProfileRequest r, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeMemberships(Harness h) : ITenantMembershipQuery
    {
        public Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TenantMemberSummary>>(h.HasMembership
                ? new[] { new TenantMemberSummary(TenantId, userId, h.IsOwner, true, 1) }
                : Array.Empty<TenantMemberSummary>());
        public Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<Guid?>(h.HasMembership ? TenantId : null);
        public Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(Guid tenantId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeTenantInfos(Harness h) : ITenantInfoProvider
    {
        public Task<TenantInfo?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult<TenantInfo?>(id == TenantId
                ? new TenantInfo(TenantId, "Shop", h.TenantStatus) : null);
        public Task<IReadOnlyDictionary<Guid, TenantInfo>> GetByIdsAsync(
            IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<Guid, TenantInfo>>(
                ids.Where(id => id == TenantId)
                    .ToDictionary(id => id, id => new TenantInfo(id, "Shop", h.TenantStatus)));
    }

    private sealed class FakeStoreReader(Harness h) : IStoreReadinessReader
    {
        public Task<StoreReadinessDto?> GetReadinessAsync(Guid tenantId, DateTime utcInstant, CancellationToken ct = default)
            => Task.FromResult(tenantId == TenantId ? h.Store : null);
    }

    private sealed class FakeSubscriptionReader(Harness h) : ISubscriptionStateReader
    {
        public Task<SubscriptionStateSummaryDto> GetStateSummaryAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(h.Subscription);
    }

    private sealed class FakeMenuReader(Harness h) : ICatalogMenuSummaryReader
    {
        public Task<CatalogMenuSummaryDto> GetMenuSummaryAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(h.Menu);
    }

    private sealed class FakeAccess(Harness h) : IAccessService
    {
        public Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => Task.FromResult(new EffectiveAccess(
                true, false, h.Permissions, Array.Empty<string>()));
        public Task<IReadOnlyList<BranchAccessDto>> GetBranchAccessAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<BranchAccessDto>>(h.BranchAccess);
        public Task<bool> HasPermissionAsync(Guid userId, AccessScope scope, string permission, CancellationToken ct = default)
            => Task.FromResult(h.Permissions.Contains(permission));
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(h.Permissions.Contains(permission));
        public Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> UserHasRoleAsync(AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => GetAccessAsync(userId, scope, ct);
    }
}
