using System.Net;
using System.Text.Json;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Billing details over real HTTP (Plan &amp; bills, owner
/// 2027-01-02): GET/PUT /subscription/billing-details. The optional
/// fields live in tenant settings (billing.* keys); ShopName is the
/// tenant's own name, composed read-only. One sequential scenario on
/// the shared collection fixture (tenant A's owner — the template
/// holding both subscription.* and tenants.settings.*) walks
/// empty → save → read back → clear one field → invalid values, so
/// the empty-state assertion cannot race another fact's writes.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class BillingDetailsHttpTests
{
    private readonly WebHttpFixture _fixture;

    public BillingDetailsHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Billing_details_empty_save_clear_and_validation()
    {
        var token = _fixture.TenantAToken;

        // Empty state: shop name present, every optional field null —
        // never an invented value.
        var (status, body) = await Send(HttpMethod.Get, token, null);
        Assert.True(status == HttpStatusCode.OK, $"get empty: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal(WebHttpSeed.TenantABusinessName,
                root.GetProperty("shopName").GetString());
            foreach (var field in new[]
                     { "legalName", "billingEmail", "billingMobile", "address", "taxNumber" })
                Assert.Equal(JsonValueKind.Null, root.GetProperty(field).ValueKind);
        }

        // Save (with padding to prove trimming) and read back.
        (status, body) = await Send(HttpMethod.Put, token, new
        {
            legalName = "  Spice House (Pvt) Ltd  ",
            billingEmail = "billing@spicehouse.example.com",
            billingMobile = "+92 300 1234567",
            address = "12 Main Bazaar, Muzaffarabad",
            taxNumber = "35202-1234567-8",
        });
        Assert.True(status == HttpStatusCode.OK, $"put: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("Spice House (Pvt) Ltd", root.GetProperty("legalName").GetString());
            Assert.Equal(WebHttpSeed.TenantABusinessName,
                root.GetProperty("shopName").GetString());
            Assert.Equal("billing@spicehouse.example.com",
                root.GetProperty("billingEmail").GetString());
            Assert.Equal("+92 300 1234567", root.GetProperty("billingMobile").GetString());
            Assert.Equal("12 Main Bazaar, Muzaffarabad", root.GetProperty("address").GetString());
            Assert.Equal("35202-1234567-8", root.GetProperty("taxNumber").GetString());
        }

        (status, body) = await Send(HttpMethod.Get, token, null);
        Assert.True(status == HttpStatusCode.OK, $"get saved: {(int)status} {body}");
        Assert.Contains("Spice House (Pvt) Ltd", body, StringComparison.Ordinal);
        Assert.Contains("billing@spicehouse.example.com", body, StringComparison.Ordinal);

        // Clearing one field (empty string) removes just that field;
        // clearing a never-set field in the same call is fine too.
        (status, body) = await Send(HttpMethod.Put, token, new
        {
            legalName = "Spice House (Pvt) Ltd",
            billingEmail = "",
            billingMobile = "0300 1234567",
            address = (string?)null,
            taxNumber = "   ",
        });
        Assert.True(status == HttpStatusCode.OK, $"put clear: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("Spice House (Pvt) Ltd", root.GetProperty("legalName").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("billingEmail").ValueKind);
            Assert.Equal("0300 1234567", root.GetProperty("billingMobile").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("address").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("taxNumber").ValueKind);
        }

        // The clear persisted — it is a removal, not a blank value.
        (status, body) = await Send(HttpMethod.Get, token, null);
        Assert.True(status == HttpStatusCode.OK, $"get cleared: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("billingEmail").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("taxNumber").ValueKind);
            Assert.Equal("0300 1234567", root.GetProperty("billingMobile").GetString());
        }

        // Invalid email: 400 with the canonical code and a field error
        // naming billingEmail; nothing from the rejected call is saved.
        (status, body) = await Send(HttpMethod.Put, token, new
        {
            legalName = "Should Not Save",
            billingEmail = "not-an-email",
            billingMobile = (string?)null,
            address = (string?)null,
            taxNumber = (string?)null,
        });
        Assert.True(status == HttpStatusCode.BadRequest, $"bad email: {(int)status} {body}");
        Assert.Contains("subscription.billing_details_invalid", body, StringComparison.Ordinal);
        Assert.Contains("billingEmail", body, StringComparison.Ordinal);

        // Invalid mobile and an over-long legal name are refused the
        // same way; optional empty fields beside them never error.
        (status, body) = await Send(HttpMethod.Put, token, new
        {
            legalName = new string('x', 161),
            billingEmail = (string?)null,
            billingMobile = "12345",
            address = (string?)null,
            taxNumber = (string?)null,
        });
        Assert.True(status == HttpStatusCode.BadRequest, $"bad mobile/name: {(int)status} {body}");
        Assert.Contains("subscription.billing_details_invalid", body, StringComparison.Ordinal);
        Assert.Contains("legalName", body, StringComparison.Ordinal);
        Assert.Contains("billingMobile", body, StringComparison.Ordinal);

        (status, body) = await Send(HttpMethod.Get, token, null);
        Assert.True(status == HttpStatusCode.OK, $"get after rejects: {(int)status} {body}");
        Assert.DoesNotContain("Should Not Save", body, StringComparison.Ordinal);
        Assert.Contains("Spice House (Pvt) Ltd", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_billing_details_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Get, "/subscription/billing-details", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Put_billing_details_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Put, "/subscription/billing-details", null,
            new { legalName = "Nobody" });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    // tenant.write is rate-limited per actor and the shared fixture's
    // other facts write as the same owner; a 429 waits for the window
    // instead of failing the flow under test (the
    // SubscriptionSurfaceHttpTests precedent).
    private async Task<(HttpStatusCode Status, string Body)> Send(
        HttpMethod method, string token, object? body)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await _fixture.SendAsync(
                method, "/subscription/billing-details", token, body);
            if (result.Status != HttpStatusCode.TooManyRequests || attempt >= 15)
                return result;
            await Task.Delay(5000);
        }
    }
}
