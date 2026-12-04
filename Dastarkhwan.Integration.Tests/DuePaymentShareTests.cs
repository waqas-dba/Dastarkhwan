using CoreKit.Identity.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Endpoints;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// D-044 Part C: the platform dues list's manual WhatsApp share. The enricher
/// composes tenant owner (Tenant.Contracts) → owner phone (Identity.Contracts)
/// → a wa.me click-to-chat URL at the Integration endpoint layer; Subscription
/// never sees a phone number. The URL is present only when an owner with a
/// phone resolves, the number is digits-only (the stored E.164 minus '+'), and
/// the prefilled text carries the row's own facts — amount and due date.
/// </summary>
public sealed class DuePaymentShareTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid OwnerId = Guid.NewGuid();

    private static DuePaymentDto DueRow(Guid tenantId, bool overdue = true) => new(
        tenantId, Guid.NewGuid(), "INV-2027-0001", "Renewal",
        new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc),
        new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc),
        "PKR", 1000m, 0m, 1000m, overdue, overdue ? 3 : 0);

    private static SubscriptionPage<DuePaymentDto> Page(params DuePaymentDto[] rows)
        => new(rows, 1, 50, rows.Length);

    [Fact]
    public async Task Row_carries_a_wa_me_url_when_the_owner_has_a_phone()
    {
        var membership = new FakeMembershipQuery(TenantId, new TenantMemberSummary(TenantId, OwnerId, true, true, 1));
        var contacts = new FakeContactReader(new UserContact("owner@example.com", "+923001234567"));

        var page = await DuePaymentShareEnricher.EnrichAsync(Page(DueRow(TenantId)), membership, contacts);

        var url = Assert.Single(page.Items).OwnerWhatsAppUrl;
        Assert.NotNull(url);
        Assert.StartsWith("https://wa.me/923001234567?text=", url);
        Assert.DoesNotContain("+", url.Split('?')[0]);

        var text = Uri.UnescapeDataString(url.Split("?text=", 2)[1]);
        Assert.Contains("INV-2027-0001", text);
        Assert.Contains("1000.00", text);
        Assert.Contains("PKR", text);
        Assert.Contains("2027-01-02", text);
        Assert.Contains("3 day(s) overdue", text);
    }

    [Fact]
    public async Task Url_is_null_when_the_owner_has_no_phone()
    {
        // A legacy account created before phones were collected: contact read
        // resolves, but the phone is null, so there is nothing to message.
        var membership = new FakeMembershipQuery(TenantId, new TenantMemberSummary(TenantId, OwnerId, true, true, 1));
        var contacts = new FakeContactReader(new UserContact("owner@example.com", null));

        var page = await DuePaymentShareEnricher.EnrichAsync(Page(DueRow(TenantId)), membership, contacts);

        Assert.Null(Assert.Single(page.Items).OwnerWhatsAppUrl);
    }

    [Fact]
    public async Task Url_is_null_when_the_tenant_has_no_owner()
    {
        var membership = new FakeMembershipQuery(TenantId,
            new TenantMemberSummary(TenantId, Guid.NewGuid(), false, true, 1)); // a member, not the owner
        var contacts = new FakeContactReader(new UserContact("owner@example.com", "+923001234567"));

        var page = await DuePaymentShareEnricher.EnrichAsync(Page(DueRow(TenantId)), membership, contacts);

        Assert.Null(Assert.Single(page.Items).OwnerWhatsAppUrl);
    }

    [Fact]
    public async Task Owners_resolve_once_per_distinct_tenant_not_per_row()
    {
        var membership = new FakeMembershipQuery(TenantId, new TenantMemberSummary(TenantId, OwnerId, true, true, 1));
        var contacts = new FakeContactReader(new UserContact("owner@example.com", "+923001234567"));

        var page = await DuePaymentShareEnricher.EnrichAsync(
            Page(DueRow(TenantId), DueRow(TenantId), DueRow(TenantId)), membership, contacts);

        Assert.Equal(3, page.Items.Count);
        Assert.All(page.Items, x => Assert.NotNull(x.OwnerWhatsAppUrl));
        Assert.Equal(1, membership.Calls);
        Assert.Equal(1, contacts.Calls);
    }

    [Fact]
    public async Task Not_yet_due_row_uses_the_due_by_wording()
    {
        var membership = new FakeMembershipQuery(TenantId, new TenantMemberSummary(TenantId, OwnerId, true, true, 1));
        var contacts = new FakeContactReader(new UserContact("owner@example.com", "+923001234567"));

        var page = await DuePaymentShareEnricher.EnrichAsync(Page(DueRow(TenantId, overdue: false)), membership, contacts);

        var text = Uri.UnescapeDataString(Assert.Single(page.Items).OwnerWhatsAppUrl!.Split("?text=", 2)[1]);
        Assert.Contains("due by 2027-01-02", text);
    }

    private sealed class FakeMembershipQuery : ITenantMembershipQuery
    {
        private readonly Guid _tenantId;
        private readonly IReadOnlyList<TenantMemberSummary> _members;

        public FakeMembershipQuery(Guid tenantId, params TenantMemberSummary[] members)
        {
            _tenantId = tenantId;
            _members = members;
        }

        public int Calls { get; private set; }

        public Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(tenantId == _tenantId ? _members : Array.Empty<TenantMemberSummary>());
        }

        public Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(Guid userId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeContactReader : IUserContactReader
    {
        private readonly UserContact? _contact;

        public FakeContactReader(UserContact? contact) => _contact = contact;

        public int Calls { get; private set; }

        public Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(_contact);
        }
    }
}
