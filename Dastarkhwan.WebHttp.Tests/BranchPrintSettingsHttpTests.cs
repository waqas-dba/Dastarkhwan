using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Branch print settings over real HTTP (printer module MVP,
/// 2026-12-19): GET/PUT /store/branches/{id}/print-settings. The
/// service discipline — any-of store.view | orders.view |
/// kitchen.view branch-guarded read, store.manage | branches.manage
/// own-branch write, footer validation, defaults — is covered at the
/// service level in StorePrintSettingsTests; the happy-path 200 is
/// not asserted here because this harness seeds no subscription
/// entitlements, so no branch can be created through the real
/// surface (the BranchHoursHttpTests caveat). These facts pin that
/// both routes exist, are authenticated, and answer through the
/// service (the store.not_found problem shape), not the framework's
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
            HttpMethod.Get, $"/store/branches/{Guid.NewGuid()}/print-settings",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("store.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Put_print_settings_for_an_unknown_branch_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Put, $"/store/branches/{Guid.NewGuid()}/print-settings",
            _fixture.TenantAToken, new
            {
                receiptPrintingEnabled = true,
                kitchenPrintingEnabled = false,
                showLogoOnReceipt = true,
                receiptFooterText = "Visit again soon!"
            });

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("store.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_print_settings_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/store/branches/{Guid.NewGuid()}/print-settings", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Put_print_settings_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Put, $"/store/branches/{Guid.NewGuid()}/print-settings", null, new
            {
                receiptPrintingEnabled = true,
                kitchenPrintingEnabled = true,
                showLogoOnReceipt = true
            });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }
}
