using System.Reflection;
using System.Security.Claims;
using CoreKit.Identity.Extensions;
using CoreKit.Identity.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace CoreKit.Identity.Tests;

/// <summary>
/// S6 coverage: the OnTokenValidated security-version cache must not skip the IsActive
/// check on a cache hit. ConfigureJwtBearer is private, so the JwtBearerOptions are built
/// via reflection and the event is invoked directly against a stub user repository.
/// </summary>
public sealed class SecurityVersionCacheTests
{
    private const string TestSigningKey = "test-signing-key-for-secver-cache-tests-0123456789";

    [Fact]
    public async Task TokenValidated_UserDeactivatedWithoutSecverChange_FailsOnCacheHit()
    {
        var user = ActiveUser();
        var (bearer, provider) = BuildBearer(user);

        // First validation populates the cache and passes.
        Assert.Null((await ValidateAsync(bearer, provider, user.Id, tokenSecVer: 0)).Failure);

        // The cache now reflects a deactivation that did NOT change the security version. The
        // cached (SecurityVersion, IsActive, MustChangePassword) triple must be re-checked on the cache hit and fail;
        // caching the version alone would have let this deactivated user keep authenticating.
        provider.GetRequiredService<IMemoryCache>().Set(
            SecurityVersionCacheKeys.For(user.Id), (SecurityVersion: 0, IsActive: false, MustChangePassword: false),
            TimeSpan.FromSeconds(30));

        Assert.NotNull((await ValidateAsync(bearer, provider, user.Id, tokenSecVer: 0)).Failure);
    }

    [Fact]
    public async Task TokenValidated_SecverBump_FailsOnCacheHit_AndActiveUserStillPasses()
    {
        var user = ActiveUser();
        var (bearer, provider) = BuildBearer(user);

        Assert.Null((await ValidateAsync(bearer, provider, user.Id, tokenSecVer: 0)).Failure);
        // Cache hit, still active, version matches: passes.
        Assert.Null((await ValidateAsync(bearer, provider, user.Id, tokenSecVer: 0)).Failure);

        user.SecurityVersion = 1;
        // The cache still holds version 0 in this instance, so a token carrying the NEW
        // version does not match the cached one and fails closed.
        Assert.NotNull((await ValidateAsync(bearer, provider, user.Id, tokenSecVer: 1)).Failure);
    }

    private static User ActiveUser() => new()
    {
        Id = Guid.NewGuid(),
        Email = "cache@example.com",
        NormalizedEmail = "CACHE@EXAMPLE.COM",
        PasswordHash = "unused",
        IsActive = true,
        EmailConfirmed = true,
        SecurityVersion = 0,
        CreatedAt = DateTime.UtcNow
    };

    private static (JwtBearerOptions Bearer, ServiceProvider Provider) BuildBearer(User user)
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddSingleton<IUserRepository>(new StubUserRepository(user));
        var provider = services.BuildServiceProvider();

        var bearer = new JwtBearerOptions();
        var configure = typeof(ServiceCollectionExtensions).GetMethod(
            "ConfigureJwtBearer", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [bearer, new JwtOptions
        {
            SigningKey = TestSigningKey,
            Issuer = "test-issuer",
            Audience = "test-audience",
            SecurityVersionCacheSeconds = 30
        }, "test-audience"]);
        return (bearer, provider);
    }

    private static async Task<AuthenticateResult> ValidateAsync(
        JwtBearerOptions bearer, IServiceProvider provider, Guid userId, int tokenSecVer)
    {
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        var scheme = new AuthenticationScheme("Bearer", "Bearer", typeof(JwtBearerHandler));
        var context = new TokenValidatedContext(httpContext, scheme, bearer)
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("secver", tokenSecVer.ToString()),
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString())
            ], "Bearer"))
        };
        await bearer.Events.TokenValidated(context);
        return context.Result ?? AuthenticateResult.Success(new AuthenticationTicket(context.Principal, "Bearer"));
    }

    private sealed class StubUserRepository(User user) : IUserRepository
    {
        public Task<User?> FindByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult<User?>(id == user.Id ? user : null);

        public Task<User?> FindByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<User?> FindByNormalizedMobileAsync(string normalizedMobile, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<User?> FindForUpdateAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Guid?> FindUnconfirmedActiveIdByEmailAsync(string normalizedEmail, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> EmailExistsAsync(string normalizedEmail, Guid? excludingUserId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> MobileExistsAsync(string normalizedMobile, Guid? excludingUserId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(IReadOnlyList<User> Items, int TotalCount)> ListAsync(string? search, bool? isActive, int page, int pageSize, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> GetActiveUserIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> CreateAsync(User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> UpdateAsync(User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RegisterFailedLoginAttemptAsync(Guid userId, DateTime now, DateTime lockoutEnd, int threshold, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginCompletion> TryCompleteSuccessfulLoginAsync(Guid userId, int expectedSecurityVersion, DateTime now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CredentialUpdateResult> TryChangePasswordAsync(Guid userId, string? expectedCurrentHash, int expectedSecurityVersion, string newHash, DateTime now, bool bumpSecurityVersion, bool revokeSessions, CancellationToken ct = default, bool mustChangePassword = false) => throw new NotSupportedException();
        public Task<int?> TryBeginPasswordResetAsync(Guid userId, DateTime now, int cooldownSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CredentialUpdateResult> TryDeactivateAsync(Guid userId, int expectedSecurityVersion, DateTime now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TryRehashPasswordAsync(Guid userId, string? expectedCurrentHash, int expectedSecurityVersion, string newHash, DateTime now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CredentialUpdateResult> TryDeactivateAndChangePasswordAsync(Guid userId, int expectedSecurityVersion, string? expectedCurrentHash, string newHash, DateTime now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(User user, CancellationToken ct = default) => throw new NotSupportedException();
        public void StageDelete(User user) => throw new NotSupportedException();
    }
}
