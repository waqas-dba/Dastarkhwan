using CoreKit.Identity.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Tests;

/// <summary>
/// N-13: the global fallback authorization policy. Before this, AddAuthorization
/// was bare — every endpoint carried its own auth/permission metadata (audited
/// 2026-12-09: all present), but a future endpoint mapped with neither would
/// have shipped anonymous with no warning. The fallback requires an
/// authenticated user for any endpoint without its own authorization metadata;
/// the audited public surface opts out explicitly with AllowAnonymous.
/// </summary>
public sealed class FallbackAuthorizationPolicyTests
{
    [Fact]
    public void AddIdentity_registers_a_fallback_policy_requiring_an_authenticated_user()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Jwt:SigningKey"] = "fallback-policy-test-signing-key-0123456789abcdef",
                ["Identity:Jwt:Issuer"] = "fallback-tests",
                ["Identity:Jwt:Audience"] = "fallback-tests-api",
                ["Identity:Jwt:PlatformAudience"] = "fallback-tests-platform",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddIdentity(configuration, options => options.UseSqlite("DataSource=:memory:"));
        using var provider = services.BuildServiceProvider();

        var authorization = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value;

        Assert.NotNull(authorization.FallbackPolicy);
        Assert.Contains(authorization.FallbackPolicy!.Requirements,
            requirement => requirement is DenyAnonymousAuthorizationRequirement);
    }
}
