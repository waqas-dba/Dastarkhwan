using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>Q-02 (L1-11): the downgrade guard covers store.digital_menu
/// and storefront.customization — a plan change that would take the
/// published online menu / published theme away at renewal is blocked
/// while they are in use, exactly like a channel loss. When neither is
/// in use the same change schedules normally.</summary>
public sealed class SubscriptionDowngradeStorefrontTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly FakeUsage _usage = new();
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionDowngradeStorefrontTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true), usage: _usage);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private sealed class FakeUsage : ISubscriptionUsagePort
    {
        public bool HasPublishedMenu;
        public bool HasPublishedTheme;
        public Task<SubscriptionUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(new SubscriptionUsageDto(
                1, false, false, false, false, false, HasPublishedMenu, HasPublishedTheme));
    }

    private async Task<Guid> CreatePublishedPlanAsync(string code, decimal price, bool storefront)
    {
        var entitlements = new List<EntitlementInput>
        {
            new(KnownEntitlementKeys.StoreMaxBranches, NumericValue: 5),
        };
        if (storefront)
        {
            entitlements.Add(new EntitlementInput(KnownEntitlementKeys.StoreDigitalMenu, BooleanValue: true));
            entitlements.Add(new EntitlementInput(KnownEntitlementKeys.StorefrontCustomization, BooleanValue: true));
        }
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, price, price * 10, "PKR", 0, 3,
            PlanFixture.Complete(entitlements)));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task<Guid> SetupAsync()
    {
        foreach (var (key, name, type) in new[]
        {
            (KnownEntitlementKeys.StoreMaxBranches, "Branches", EntitlementType.Numeric),
            (KnownEntitlementKeys.StoreDigitalMenu, "Online menu", EntitlementType.Boolean),
            (KnownEntitlementKeys.StorefrontCustomization, "Shop style", EntitlementType.Boolean),
        })
        {
            Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
                new FeatureInput(key, name, null, type)))).IsSuccess);
        }
        var big = await CreatePublishedPlanAsync("SHOP", 3000m, storefront: true);
        var small = await CreatePublishedPlanAsync("PHONE", 1000m, storefront: false);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, big, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-q02", _time.Now.UtcDateTime, invoice.Total, null, "q02-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Code);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        return small;
    }

    [Fact]
    public async Task Downgrade_losing_published_menu_and_theme_schedules_with_plain_warning()
    {
        var small = await SetupAsync();
        _usage.HasPublishedMenu = true;
        _usage.HasPublishedTheme = true;

        var change = await _service.RequestChangeAsync(new ChangePlanRequest(small, BillingCycle.Monthly));

        // D-175 owner extension: scheduling is not blocked by
        // usage; the loss is warned plainly, nothing is deleted,
        // and the snapshot applies at renewal.
        Assert.True(change.IsSuccess, change.Failure?.Code);
        Assert.Equal(PendingChangeKinds.Downgrade, change.Value!.PendingChangeKind);
        Assert.NotNull(change.Value.PendingChangeAtUtc);
        var warnings = string.Join(" ", change.Value.PlanChangeWarnings ?? Array.Empty<string>());
        Assert.Contains("online menu", warnings);
        Assert.Contains("colours and style", warnings);
    }

    [Fact]
    public async Task Same_downgrade_schedules_when_menu_and_theme_are_not_in_use()
    {
        var small = await SetupAsync();
        _usage.HasPublishedMenu = false;
        _usage.HasPublishedTheme = false;

        var change = await _service.RequestChangeAsync(new ChangePlanRequest(small, BillingCycle.Monthly));

        Assert.True(change.IsSuccess, change.Failure?.Code);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
