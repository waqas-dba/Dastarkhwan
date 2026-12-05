using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Theme F (D-059, API-2) — source pins for the producers that live in
/// this composition and in the Web host, following the Theme D source-pin
/// precedent in this suite. Before D-059, Subscription and Store emitted
/// a divergent envelope (extension key "code", title = the code itself,
/// no type, no traceId), onboarding carried a constant title with no
/// type/traceId, and the Web exception handler was a fourth shape (an
/// https:// type and a snake_case code vocabulary). These pins fail if
/// any of those shapes returns; the behavioural envelope pins live in
/// CoreKit.Access.Tests / CoreKit.Tenant.Tests
/// (CanonicalErrorEnvelopeTests) and the cross-module scan in
/// CoreKit.Architecture.Tests (ErrorEnvelopeConvergenceTests).
/// </summary>
public sealed class ErrorVocabularyConvergenceTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static string ReadSource(params string[] segments)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot().FullName }.Concat(segments).ToArray()));

    [Fact]
    public void Subscription_errors_use_the_canonical_helper_not_the_code_key_shape()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "SubscriptionEndpointExtensions.cs");

        Assert.Contains("CanonicalProblem.Create(", source, StringComparison.Ordinal);
        Assert.Contains("\"subscription\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"code\"]", source, StringComparison.Ordinal);
        Assert.DoesNotContain("title: result.Failure.Code", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Store_errors_use_the_canonical_helper_and_keep_their_codes()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "StoreEndpointExtensions.cs");

        Assert.Contains("CanonicalProblem.Create(", source, StringComparison.Ordinal);
        Assert.Contains("\"store\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"code\"]", source, StringComparison.Ordinal);
        Assert.DoesNotContain("title: result.Failure.Code", source, StringComparison.Ordinal);
        // The module-prefixed code VALUES are the established vocabulary
        // and stay — only the envelope converged (D-059).
        Assert.Contains("\"store.not_found\"", source, StringComparison.Ordinal);
        Assert.Contains("\"store.qr_invalid\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void The_canonical_helper_itself_carries_the_canonical_keys()
    {
        var source = ReadSource("Dastarkhwan.Integration", "Endpoints", "CanonicalProblem.cs");

        Assert.Contains("[\"errorCode\"]", source, StringComparison.Ordinal);
        Assert.Contains("[\"traceId\"]", source, StringComparison.Ordinal);
        Assert.Contains("urn:corekit:{module}:error:{code}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Onboarding_errors_use_the_canonical_helper_not_a_constant_title()
    {
        var endpoint = ReadSource("Dastarkhwan.Integration", "Endpoints", "OnboardingBusinessEndpointExtensions.cs");
        var filter = ReadSource("Dastarkhwan.Integration", "Onboarding", "RequireVerifiedEmailExtensions.cs");

        Assert.Contains("CanonicalProblem.Create(\"onboarding\"", endpoint, StringComparison.Ordinal);
        Assert.DoesNotContain("Business creation failed", endpoint, StringComparison.Ordinal);
        Assert.Contains("CanonicalProblem.Create(", filter, StringComparison.Ordinal);
        Assert.DoesNotContain("Results.Problem(", filter, StringComparison.Ordinal);

        // The onboarding service's own codes speak the modules' vocabulary:
        // its account-state gate uses Identity's auth.* family (the same
        // family as its auth.not_authenticated / auth.email_not_confirmed
        // codes), not the old bare snake_case account_inactive.
        var service = ReadSource("Dastarkhwan.Integration", "Onboarding", "OnboardingBusinessService.cs");
        Assert.Contains("\"auth.account_inactive\"", service, StringComparison.Ordinal);
        Assert.DoesNotContain("\"account_inactive\"", service, StringComparison.Ordinal);
    }

    [Fact]
    public void The_web_exception_handler_speaks_the_canonical_vocabulary()
    {
        var factory = ReadSource("Dastarkhwan.Web", "ErrorHandling", "ProblemDetailsFactory.cs");
        var codes = ReadSource("Dastarkhwan.Web", "ErrorHandling", "ErrorCodes.cs");
        var handler = ReadSource("Dastarkhwan.Web", "ErrorHandling", "PlatformExceptionHandler.cs");

        // The envelope: urn type, errorCode key, no https:// type, no instance.
        Assert.Contains("urn:corekit:platform:error:", factory, StringComparison.Ordinal);
        Assert.Contains("[\"errorCode\"]", factory, StringComparison.Ordinal);
        Assert.Contains("[\"traceId\"]", factory, StringComparison.Ordinal);
        Assert.DoesNotContain("dastarkhwan.platform/errors", factory, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"instance\"]", factory, StringComparison.Ordinal);

        // The vocabulary: the modules' generic codes for shared meanings,
        // platform.-prefixed dotted codes for platform-only meanings, and
        // none of the old snake_case dialect.
        Assert.Contains("\"validation.failed\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"tenant.required\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"auth.not_authenticated\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"platform.internal_error\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"platform.database_unavailable\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"platform.concurrency_failure\"", codes, StringComparison.Ordinal);
        Assert.Contains("\"platform.request_cancelled\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"validation_failed\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"invalid_request\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"unauthorized\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"internal_error\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"database_unavailable\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"concurrency_failure\"", codes, StringComparison.Ordinal);
        Assert.DoesNotContain("\"request_cancelled\"", codes, StringComparison.Ordinal);

        // The handler consumes the converged codes and passes no instance.
        Assert.Contains("ErrorCodes.ValidationFailed", handler, StringComparison.Ordinal);
        Assert.Contains("ErrorCodes.TenantRequired", handler, StringComparison.Ordinal);
        Assert.Contains("ErrorCodes.NotAuthenticated", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("ErrorCodes.InvalidRequest", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("ErrorCodes.Unauthorized", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("instance:", handler, StringComparison.Ordinal);
    }
}
