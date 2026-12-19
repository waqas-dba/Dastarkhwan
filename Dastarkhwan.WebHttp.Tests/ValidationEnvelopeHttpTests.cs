using System.Net;
using System.Text.Json;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// FluentValidation Stage 4 (§F.1): the cross-module HTTP proof that a
/// request-shape failure at the service boundary renders as the ONE
/// canonical D-059 envelope — 400, <c>type</c> =
/// <c>urn:corekit:{module}:error:{code}</c>, generic title, the validator's
/// first message as <c>detail</c>, <c>errorCode</c> and <c>traceId</c>
/// extensions, the OB-09 additive <c>errors: [{field, message}]</c>
/// array, and NO <c>code</c> key, NO <c>instance</c> (the master
/// prompt's field-dictionary shape was NOT adopted; D-059 stands,
/// owner decision 2026-12-09, with OB-09's field array on top).
/// One representative
/// route per module family: Identity registration, a Subscription tenant
/// route and a Store settings route. Each case also proves the valid
/// request proceeds past validation and that a failed request changes no
/// state.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class ValidationEnvelopeHttpTests
{
    private readonly WebHttpFixture _fx;

    public ValidationEnvelopeHttpTests(WebHttpFixture fx) => _fx = fx;

    // -- Identity: POST /identity/auth/register ------------------------------

    [Fact]
    public async Task Register_with_an_invalid_mobile_is_a_canonical_400_and_creates_nothing()
    {
        var email = $"fv.probe.{Guid.NewGuid():N}@example.com";
        const string password = "WebHttp!Fv-2026";

        // Valid email, valid password, valid name — the mobile alone fails
        // RegisterRequestValidator (MobileValidator cannot normalize "123").
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "FV Probe", mobile = "123" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertCanonicalValidationProblem(body,
            "urn:corekit:identity:error:validation.failed", "validation.failed",
            "A valid mobile number is required.", "mobile");

        // No state change: the same email registers cleanly once the shape
        // is fixed — and the verification token that only a real creation
        // issues arrives for it (a duplicate registration is a silent
        // success that issues nothing new, so the token proves the failed
        // attempt created no account).
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "FV Probe", mobile = "03001110077" });
        Assert.Equal(HttpStatusCode.Accepted, status);

        var inbox = _fx.Host.Services.GetRequiredService<DevEmailInbox>();
        string? verificationToken = null;
        for (var attempt = 0; attempt < 300 && verificationToken is null; attempt++)
        {
            verificationToken = inbox.Get(email);
            if (verificationToken is null)
                await Task.Delay(100);
        }
        Assert.NotNull(verificationToken);

        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token = verificationToken });
        Assert.Equal(HttpStatusCode.NoContent, status);
    }

    // -- Subscription: POST /subscription/plans (tenant plan request) --------

    [Fact]
    public async Task Plan_request_with_an_empty_version_is_a_canonical_400()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/subscription/plans", _fx.TenantAToken,
            new { planVersionId = Guid.Empty, billingCycle = 0, startTrial = true });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertCanonicalValidationProblem(body,
            "urn:corekit:subscription:error:subscription.validation", "subscription.validation",
            "Plan version is required.", "planVersionId");
    }

    [Fact]
    public async Task Plan_request_with_a_valid_shape_reaches_the_business_layer()
    {
        // A well-formed but unknown version id passes TenantPlanRequestValidator
        // and is answered by the service's business rule instead
        // (subscription.plan_unavailable, 404) — proof the valid request
        // proceeds past validation and fails nowhere near the envelope's
        // validation code.
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/subscription/plans", _fx.TenantAToken,
            new { planVersionId = Guid.NewGuid(), billingCycle = 0, startTrial = true });
        Assert.Equal(HttpStatusCode.NotFound, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("subscription.plan_unavailable",
            doc.RootElement.GetProperty("errorCode").GetString());
    }

    // -- Store: PUT /store/tax ------------------------------------------------

    [Fact]
    public async Task Tax_update_out_of_range_is_a_canonical_400_and_changes_nothing()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Get, "/store/", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        var originalRate = ReadTaxRate(body);

        (status, body) = await _fx.SendAsync(HttpMethod.Put, "/store/tax", _fx.TenantAToken,
            new { taxRatePercent = 150m });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertCanonicalValidationProblem(body,
            "urn:corekit:store:error:store.validation", "store.validation",
            "The tax rate must be a percentage between 0 and 100 with at most two decimal places.",
            "taxRatePercent");

        // No state change on validation failure: the stored rate is untouched.
        (status, body) = await _fx.SendAsync(HttpMethod.Get, "/store/", _fx.TenantAToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(originalRate, ReadTaxRate(body));

        // The valid request proceeds: the rate is applied and returned.
        (status, body) = await _fx.SendAsync(HttpMethod.Put, "/store/tax", _fx.TenantAToken,
            new { taxRatePercent = 5m });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(5m, ReadTaxRate(body));

        // Restore the fixture's rate so later classes see the seeded store
        // exactly as the fixture left it.
        (status, _) = await _fx.SendAsync(HttpMethod.Put, "/store/tax", _fx.TenantAToken,
            new { taxRatePercent = originalRate });
        Assert.Equal(HttpStatusCode.OK, status);
    }

    private static decimal ReadTaxRate(string storeJson)
    {
        using var doc = JsonDocument.Parse(storeJson);
        return doc.RootElement.GetProperty("taxRatePercent").GetDecimal();
    }

    /// <summary>The D-059 envelope, asserted field by field: the canonical
    /// members are present with the expected values, OB-09's errors array
    /// names exactly the offending field, and the forbidden members (the
    /// old <c>code</c> extension key, <c>instance</c>) are absent.</summary>
    private static void AssertCanonicalValidationProblem(
        string body, string expectedType, string expectedErrorCode, string expectedDetail,
        string expectedField)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(expectedType, root.GetProperty("type").GetString());
        Assert.Equal("Invalid request", root.GetProperty("title").GetString());
        Assert.Equal(expectedDetail, root.GetProperty("detail").GetString());
        Assert.Equal(400, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedErrorCode, root.GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
        var errors = root.GetProperty("errors");
        Assert.Equal(JsonValueKind.Array, errors.ValueKind);
        var error = Assert.Single(errors.EnumerateArray());
        Assert.Equal(expectedField, error.GetProperty("field").GetString());
        Assert.Equal(expectedDetail, error.GetProperty("message").GetString());
        Assert.False(root.TryGetProperty("code", out _),
            "The D-059 envelope carries no code key (errorCode is the extension).");
        Assert.False(root.TryGetProperty("instance", out _),
            "The D-059 envelope carries no instance.");
    }
}
