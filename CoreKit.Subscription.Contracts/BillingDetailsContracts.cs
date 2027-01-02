namespace CoreKit.Subscription.Contracts;

/// <summary>
/// The shop's billing details as shown on Plan &amp; bills (owner
/// 2027-01-02): who the bill is for and where it goes. Every field is
/// optional except <see cref="ShopName"/>, which is the tenant's own
/// name composed at the Integration endpoint (the TenantNameEnricher
/// precedent) — it is never stored as a billing setting and never
/// accepted on update. The optional fields are stored as tenant
/// settings (billing.* keys) by the endpoint; null means "not set",
/// never an invented value.
/// </summary>
public sealed record BillingDetailsDto(
    string? LegalName,
    string ShopName,
    string? BillingEmail,
    string? BillingMobile,
    string? Address,
    string? TaxNumber);

/// <summary>
/// Replace-all update of the optional billing details. Every field is
/// optional: null, empty or whitespace clears that field (clearing is
/// always fine, never an error); a non-empty value is trimmed and
/// stored. There is deliberately no ShopName here — the shop name is
/// the tenant's name and is changed where the shop itself is managed,
/// not on the billing form.
/// </summary>
public sealed record UpdateBillingDetailsRequest(
    string? LegalName = null,
    string? BillingEmail = null,
    string? BillingMobile = null,
    string? Address = null,
    string? TaxNumber = null);
