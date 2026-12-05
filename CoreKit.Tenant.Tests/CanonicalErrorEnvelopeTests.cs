using System.Text;
using System.Text.Json;
using CoreKit.Tenant.Endpoints;

namespace CoreKit.Tenant.Tests;

/// <summary>
/// Theme F (D-059, API-2 + API-3) — the canonical error envelope, pinned
/// behaviourally on Tenant. Tenant's shape was already canonical except
/// for one field: every problem hard-coded instance: "/" (API-3). These
/// pins assert the full canonical envelope — type
/// urn:corekit:tenant:error:{code}, the generic title for the status
/// (never the code), the machine code in the errorCode extension (never a
/// "code" key), a traceId extension — and, as the API-3 regression pin,
/// that NO instance is emitted at all.
/// </summary>
public sealed class CanonicalErrorEnvelopeTests
{
    private static IServiceProvider EmptyProvider { get; } = new ServiceCollection()
        .AddLogging()
        .AddOptions()
        .BuildServiceProvider();

    private static async Task<JsonDocument> Execute(IResult result, int expectedStatus)
    {
        var http = new DefaultHttpContext { RequestServices = EmptyProvider };
        http.Response.Body = new MemoryStream();

        await result.ExecuteAsync(http);

        Assert.Equal(expectedStatus, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        return JsonDocument.Parse(body);
    }

    [Fact]
    public async Task A_not_found_error_uses_the_canonical_envelope_without_instance()
    {
        using var doc = await Execute(TenantErrors.UnknownTenant.ToHttpResult(), StatusCodes.Status404NotFound);
        var root = doc.RootElement;

        Assert.Equal("urn:corekit:tenant:error:tenant.not_found", root.GetProperty("type").GetString());
        Assert.Equal("Not found", root.GetProperty("title").GetString());
        Assert.Equal(StatusCodes.Status404NotFound, root.GetProperty("status").GetInt32());
        Assert.Equal("The tenant was not found.", root.GetProperty("detail").GetString());
        Assert.Equal("tenant.not_found", root.GetProperty("errorCode").GetString());
        Assert.True(root.TryGetProperty("traceId", out _), "The canonical envelope always carries a traceId extension.");
        Assert.False(root.TryGetProperty("code", out _), "The divergent 'code' key must never appear.");
        // API-3: Tenant used to hard-code instance: "/" on every problem.
        Assert.False(root.TryGetProperty("instance", out _), "API-3: no instance — and never the hard-coded \"/\".");
    }

    [Fact]
    public async Task A_validation_error_uses_the_generic_title_not_the_code()
    {
        using var doc = await Execute(
            TenantErrors.Validation("Name is required.").ToHttpResult(), StatusCodes.Status400BadRequest);
        var root = doc.RootElement;

        Assert.Equal("urn:corekit:tenant:error:validation.failed", root.GetProperty("type").GetString());
        Assert.Equal("Invalid request", root.GetProperty("title").GetString());
        Assert.Equal("validation.failed", root.GetProperty("errorCode").GetString());
        Assert.False(root.TryGetProperty("instance", out _), "API-3: no instance — and never the hard-coded \"/\".");
    }
}
