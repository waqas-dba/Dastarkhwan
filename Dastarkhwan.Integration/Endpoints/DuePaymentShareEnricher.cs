using System.Globalization;
using CoreKit.Identity.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// Builds the platform owner's manual WhatsApp share for the payments-due list
/// (D-044): each due row gains a wa.me click-to-chat URL with the reminder
/// prefilled, so the owner opens the tenant owner's WhatsApp and presses send
/// personally — no gateway, no Cloud API, no automated sending (automation is
/// deferred by the owner). Resolution lives at this endpoint layer on purpose:
/// the row's TenantId → the tenant's owner (Tenant.Contracts membership query)
/// → the owner's phone (Identity.Contracts contact read). Subscription never
/// sees a phone number — its DuePaymentDto rows arrive with OwnerWhatsAppUrl
/// null and leave enriched. Owners are resolved once per distinct tenant on
/// the page and contacts once per owner, so a page costs at most two indexed
/// reads per tenant, never per row. The URL is null whenever the owner or the
/// owner's phone is unknown (for example a legacy account with no phone).
/// </summary>
public static class DuePaymentShareEnricher
{
    public static async Task<SubscriptionPage<DuePaymentDto>> EnrichAsync(
        SubscriptionPage<DuePaymentDto> page,
        ITenantMembershipQuery membership,
        IUserContactReader contacts,
        CancellationToken ct = default)
    {
        if (page.Items.Count == 0) return page;

        var phones = new Dictionary<Guid, string?>();
        foreach (var tenantId in page.Items.Select(x => x.TenantId).Distinct())
            phones[tenantId] = await ResolveOwnerPhoneAsync(tenantId, membership, contacts, ct);

        var items = page.Items.Select(row => phones[row.TenantId] is { } phone
            ? row with { OwnerWhatsAppUrl = BuildUrl(row, phone) }
            : row).ToList();
        return page with { Items = items };
    }

    private static async Task<string?> ResolveOwnerPhoneAsync(
        Guid tenantId, ITenantMembershipQuery membership, IUserContactReader contacts, CancellationToken ct)
    {
        var members = await membership.ListForTenantAsync(tenantId, ct);
        // The active owner speaks for the business; fall back to any owner
        // membership when none is currently active.
        var ownerId = members.Where(x => x.IsOwner && x.IsActive).Select(x => (Guid?)x.UserId).FirstOrDefault()
            ?? members.Where(x => x.IsOwner).Select(x => (Guid?)x.UserId).FirstOrDefault();
        if (ownerId is null) return null;
        var contact = await contacts.GetContactAsync(ownerId.Value, ct);
        return contact?.PhoneNumber;
    }

    private static string BuildUrl(DuePaymentDto row, string phoneE164)
    {
        // wa.me requires digits only: the international number without '+'.
        var digits = phoneE164.TrimStart('+');
        var dueDate = row.DueAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var timing = row.IsOverdue
            ? $"It was due on {dueDate} and is now {row.DaysOverdue} day(s) overdue."
            : $"It is due by {dueDate}.";
        var message =
            $"Payment reminder from Dastarkhwan: invoice {row.InvoiceNumber} ({row.Purpose}) — " +
            $"{row.AmountDue.ToString("0.00", CultureInfo.InvariantCulture)} {row.Currency} outstanding. " +
            $"{timing} Please arrange payment to keep your subscription active. Thank you.";
        return $"https://wa.me/{digits}?text={Uri.EscapeDataString(message)}";
    }
}
