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
    public async Task Delete_special_hours_for_an_unknown_branch_answers_the_service_not_found()
    {
        // 01 §4.7 route: DELETE one special date. Same caveat as the
        // GET above — no branch can be created in this harness, so the
        // pin is route-exists + authenticated + service problem shape;
        // removal/idempotency/window/gate are service-tested in
        // StoreHoursServiceTests.
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Delete,
            $"/store/branches/{Guid.NewGuid()}/special-hours/2026-12-25",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("store.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_special_hours_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Delete,
            $"/store/branches/{Guid.NewGuid()}/special-hours/2026-12-25", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Table_qr_image_for_an_unknown_table_answers_a_problem_not_a_png()
    {
        // 01 §4.8 route: POST table QR image (issue-or-rotate + PNG).
        // Unknown branch/table must answer the service problem, never
        // a rendered image; the PNG happy path mirrors the store image
        // test but needs a branch this harness cannot create.
        var (status, body) = await _fixture.SendAsync(
            HttpMethod.Post,
            $"/store/branches/{Guid.NewGuid()}/tables/{Guid.NewGuid()}/qr/image",
            _fixture.TenantAToken);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("store.not_found", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Table_qr_image_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Post,
            $"/store/branches/{Guid.NewGuid()}/tables/{Guid.NewGuid()}/qr/image", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Get_hours_without_a_token_is_unauthorized()
    {
        var (status, _) = await _fixture.SendAsync(
            HttpMethod.Get, $"/store/branches/{Guid.NewGuid()}/hours", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }
}
