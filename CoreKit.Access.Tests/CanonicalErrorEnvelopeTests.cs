using System.Text;
using System.Text.Json;
using CoreKit.Access.Endpoints;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Tests;

/// <summary>
/// Theme F (D-059, API-2) — the canonical error envelope, pinned
/// behaviourally on Access, one of the three modules whose shape became
/// the canonical contract. Every error this module emits is an RFC 9457
/// ProblemDetails with: type urn:corekit:access:error:{code}; a generic
/// human title for the status (never the code); the machine code in the
/// errorCode extension (never a "code" key); a traceId extension; and no
/// instance. If a future change reintroduces a divergent key or a
/// code-as-title, these pins fail.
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

    private static void AssertCanonicalEnvelope(JsonDocument doc, string expectedType, string expectedTitle, string expectedCode, int expectedStatus)
    {
        var root = doc.RootElement;
        Assert.Equal(expectedType, root.GetProperty("type").GetString());
        Assert.Equal(expectedTitle, root.GetProperty("title").GetString());
        Assert.NotEqual(expectedCode, root.GetProperty("title").GetString());
        Assert.Equal(expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedCode, root.GetProperty("errorCode").GetString());
        Assert.True(root.TryGetProperty("traceId", out _), "The canonical envelope always carries a traceId extension.");
        Assert.False(root.TryGetProperty("code", out _), "The divergent Subscription/Store 'code' key must never reappear.");
        Assert.False(root.TryGetProperty("instance", out _), "The canonical envelope omits instance.");
    }

    [Fact]
    public async Task A_forbidden_error_uses_the_canonical_envelope()
    {
        using var doc = await Execute(AccessErrors.Denied.ToHttpResult(), StatusCodes.Status403Forbidden);

        AssertCanonicalEnvelope(doc,
            "urn:corekit:access:error:access.denied", "Forbidden", "access.denied",
            StatusCodes.Status403Forbidden);
        Assert.Equal("You do not have permission to do this.", doc.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_validation_error_uses_the_canonical_envelope_and_the_generic_title()
    {
        using var doc = await Execute(
            AccessErrors.Validation("Name is required.").ToHttpResult(), StatusCodes.Status400BadRequest);

        AssertCanonicalEnvelope(doc,
            "urn:corekit:access:error:validation.failed", "Invalid request", "validation.failed",
            StatusCodes.Status400BadRequest);
    }
}
