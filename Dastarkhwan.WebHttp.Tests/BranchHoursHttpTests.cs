using System.Net;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Branch-hours management read over real HTTP (overhaul 2026-12-10):
/// GET /store/branches/{id}/hours. The service operation
/// (GetBranchHoursAsync) and its guard discipline — store.view read,
/// foreign/unknown branch indistinguishable store.not_found — are covered
/// at the service level in StoreHoursServiceTests; what was missing was
/// the ROUTE, so the hours editor opened blank and its full-replace save
/// could wipe hours it never showed. The happy-path 200 is not asserted
/// here: this harness seeds no subscription entitlements, so no branch
/// can be created through the real surface (the ST-08 HTTP-caveat
/// pattern). These facts pin that the route exists, is authenticated,
/// and answers through the service (the store.not_found problem shape),
/// not the framework's unmapped-route 404.
/// </summary>
[Collection(WebHttpCollection.Name)]
public sealed class BranchHoursHttpTests
{
    private readonly WebHttpFixture _fixture;

    public BranchHoursHttpTests(WebHttpFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Get_hours_for_an_unknown_branch_answers_the_service_not_found()
    {
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Get, $"/store/branches/{Guid.NewGuid()}/hours", _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("store.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_hours_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/store/branches/{Guid.NewGuid()}/hours", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }
}
