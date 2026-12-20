using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Branch print settings over real HTTP (D-173 Printing
/// module): GET/PUT /printing/branches/{id}/settings. The
/// service discipline — any-of store.view | orders.view |
/// kitchen.view branch-guarded read, store.manage | branches.manage
/// own-branch write, footer validation, defaults — is covered at the
/// service level in CoreKit.Printing.Tests; the happy-path 200 is
/// not asserted here because this harness seeds no subscription
/// entitlements, so no branch can be created through the real
/// surface (the BranchHoursHttpTests caveat). These facts pin that
/// both routes exist, are authenticated, and answer through the
/// service (the printing.not_found problem shape), not the framework's
/// unmapped-route 404.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class BranchPrintSettingsHttpTests
{
    private readonly WebHttpFixture _fixture;

    public BranchPrintSettingsHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Get_print_settings_for_an_unknown_branch_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/branches/{Guid.NewGuid()}/settings",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("printing.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Put_print_settings_for_an_unknown_branch_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Put, $"/printing/branches/{Guid.NewGuid()}/settings",
            _fixture.TenantAToken, new
            {
                receiptPrintingEnabled = true,
                kitchenPrintingEnabled = false,
                showLogoOnReceipt = true,
                receiptFooterText = "Visit again soon!"
            });

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("printing.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_print_settings_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/branches/{Guid.NewGuid()}/settings", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Put_print_settings_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Put, $"/printing/branches/{Guid.NewGuid()}/settings", null, new
            {
                receiptPrintingEnabled = true,
                kitchenPrintingEnabled = true,
                showLogoOnReceipt = true
            });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Receipt_document_for_an_unknown_order_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/orders/{Guid.NewGuid()}/receipt-document",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("printing.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kitchen_document_for_an_unknown_order_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/orders/{Guid.NewGuid()}/kitchen-document",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("printing.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Documents_without_a_token_are_unauthorized()
    {
        var (receiptStatus, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/orders/{Guid.NewGuid()}/receipt-document", null);
        Assert.Equal(HttpStatusCode.Unauthorized, receiptStatus);

        var (kitchenStatus, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/printing/orders/{Guid.NewGuid()}/kitchen-document", null);
        Assert.Equal(HttpStatusCode.Unauthorized, kitchenStatus);
    }
}
