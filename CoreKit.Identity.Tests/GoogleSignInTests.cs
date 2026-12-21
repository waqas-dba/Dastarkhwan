using System.Security.Cryptography;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Models;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Security;
using CoreKit.Identity.Services;
using CoreKit.Identity.Settings;
using CoreKit.Identity.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CoreKit.Identity.Tests;

/// <summary>
/// Google sign-in backend matrix (design §6.4): fake OIDC provider
/// at the IGoogleOidcClient seam, real ID-token validation against
/// a fake JWKS, real service + SQLite. Sandbox evidence only —
/// no live Google, no PostgreSQL RLS (PostgresSecurity pins cover
/// the inventory; owner live test still owed).
/// </summary>
public sealed class GoogleSignInTests
{
    private sealed class FakeGoogleClient : IGoogleOidcClient
    {
        public GoogleIdentity? NextIdentity { get; set; }
        public string? LastState { get; private set; }
        public string? LastNonce { get; private set; }
        public string? LastChallenge { get; private set; }
        public string? LastVerifier { get; private set; }

        public string BuildAuthorizationUrl(string state, string nonce, string codeChallenge)
        {
            LastState = state;
            LastNonce = nonce;
            LastChallenge = codeChallenge;
            return "https://accounts.google.com/o/oauth2/v2/auth?state=" + state;
        }

        public Task<GoogleIdentity?> ExchangeCodeAsync(
            string code, string codeVerifier, string expectedNonceHash,
            CancellationToken ct = default)
        {
            LastVerifier = codeVerifier;
            // The fake provider honours the nonce contract.
            if (LastNonce is null || OpaqueToken.Hash(LastNonce) != expectedNonceHash)
                return Task.FromResult<GoogleIdentity?>(null);
            return Task.FromResult(NextIdentity);
        }
    }

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public bool Enabled { get; set; } = true;
        public Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(Enabled && key == KnownFeatureFlags.IdentityGoogleSignIn);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(
                tenantId, "Development", 0, new Dictionary<string, bool>()));
    }

    private sealed class FakeVerifier : IEmailVerificationService
    {
        public List<Guid> SentTo { get; } = new();
        public Task<Common.IdentityResult> SendToCurrentUserAsync(CancellationToken ct = default)
            => Task.FromResult(Common.IdentityResult.Success());
        public Task<Common.IdentityResult> SendAsync(Guid userId, CancellationToken ct = default)
        {
            SentTo.Add(userId);
            return Task.FromResult(Common.IdentityResult.Success());
        }
        public Task<Common.IdentityResult> ResendByEmailAsync(
            ResendVerificationRequest request, CancellationToken ct = default)
            => Task.FromResult(Common.IdentityResult.Success());
        public Task<Common.IdentityResult> VerifyAsync(
            VerifyEmailRequest request, CancellationToken ct = default)
            => Task.FromResult(Common.IdentityResult.Success());
    }

    private sealed class Harness : IDisposable
    {
        public TestEnv Env { get; } = new();
        public FakeGoogleClient Google { get; } = new();
        public FakeFlags Flags { get; } = new();
        public FakeVerifier Verifier { get; } = new();
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public GoogleSignInService Service { get; }

        /// <summary>Correlation cookie token from the last
        /// start/link-start, as the browser would present it.</summary>
        public string? Correlation { get; private set; }

        /// <summary>Raw dk_refresh session token for link legs.</summary>
        public string? Refresh { get; set; }

        public Harness(bool requireConfirmedEmail = true, bool configured = true)
        {
            Service = new GoogleSignInService(
                Env.Db,
                new UserRepository(Env.Db),
                Google,
                new FakeSessionIssuer(),
                Env.Hasher,
                Env.CurrentUser,
                Options.Create(new GoogleSignInOptions
                {
                    Enabled = configured,
                    ClientId = configured ? "test-client-id" : string.Empty,
                    ClientSecret = configured ? "test-secret" : string.Empty,
                    RedirectUri = configured
                        ? "https://app.example.com/identity/auth/google/callback"
                        : string.Empty,
                }),
                Options.Create(new IdentityEmailVerificationOptions
                {
                    RequireConfirmedEmail = requireConfirmedEmail,
                }),
                Env.LockoutOptions,
                Options.Create(new JwtOptions
                {
                    SigningKey = "test-signing-key-at-least-32-bytes-long!!",
                    Issuer = "test",
                    Audience = "test",
                    PlatformAudience = "test-platform",
                }),
                Env.Time,
                NullLogger<GoogleSignInService>.Instance,
                audit: Env.AuditRecorder,
                flags: Flags,
                verifier: Verifier,
                cache: Cache);
        }

        public async Task<GoogleStartResult?> StartAsync(
            string intent, bool rememberMe = true, string? returnTo = null)
        {
            var result = await Service.StartAsync(intent, rememberMe, returnTo);
            Correlation = result?.CorrelationToken;
            return result;
        }

        public async Task<IdentityResult<GoogleLinkStartOutcome>> StartLinkAsync(
            GoogleLinkRequest request)
        {
            var result = await Service.StartLinkAsync(request);
            if (result.IsSuccess)
                Correlation = result.Value.CorrelationToken;
            return result;
        }

        /// <summary>Seeds a live tenant refresh family and returns
        /// its raw token (the dk_refresh cookie value).</summary>
        public async Task<string> SeedSessionAsync(Guid userId)
        {
            var raw = "raw-session-" + Guid.NewGuid().ToString("N");
            Env.Db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TokenHash = OpaqueToken.Hash(raw),
                FamilyId = Guid.NewGuid(),
                CreatedAt = Env.Time.GetUtcNow().UtcDateTime,
                ExpiresAt = Env.Time.GetUtcNow().UtcDateTime.AddDays(7),
                Purpose = RefreshTokenPurposes.Tenant,
            });
            await Env.Db.SaveChangesAsync();
            Refresh = raw;
            return raw;
        }

        /// <summary>The real link journey: resume via cookie +
        /// session (captures state/nonce at the fake provider),
        /// then the Google callback.</summary>
        public async Task<string?> ResumeLinkAsync(
            string? correlation = null, string? refresh = null)
            => await Service.ResumeLinkAsync(
                correlation ?? Correlation, refresh ?? Refresh);

        public async Task<GoogleCallbackResult> CallbackWith(GoogleIdentity identity)
        {
            Google.NextIdentity = identity;
            return await Service.CallbackAsync(
                "code-1", Google.LastState, null, Correlation, Refresh);
        }

        public void Dispose() => Env.Dispose();
    }

    private static GoogleIdentity Gmail(string sub = "sub-1", string email = "new.user@gmail.com")
        => new(sub, email, EmailVerified: true, HostedDomain: null, Name: "New User");

    // ---- options / rules ----

    [Fact]
    public void Options_partial_config_fails_naming_keys_only()
    {
        var error = GoogleSignInOptions.Validate(new GoogleSignInOptions
        {
            Enabled = true,
            ClientId = "distinctive-client-value",
        });
        Assert.NotNull(error);
        Assert.Contains("Identity:Google:ClientSecret", error);
        Assert.Contains("Identity:Google:RedirectUri", error);
        Assert.DoesNotContain("distinctive-client-value", error);

        Assert.Null(GoogleSignInOptions.Validate(new GoogleSignInOptions()));
        Assert.NotNull(GoogleSignInOptions.Validate(new GoogleSignInOptions
        {
            Enabled = true, ClientId = "id", ClientSecret = "s",
            RedirectUri = "https://shop.example.com/identity/auth/google/callback?x=1",
        }));
        Assert.NotNull(GoogleSignInOptions.Validate(new GoogleSignInOptions
        {
            Enabled = true, ClientId = "id", ClientSecret = "s",
            RedirectUri = "http://app.example.com/identity/auth/google/callback",
        }));
        Assert.Null(GoogleSignInOptions.Validate(new GoogleSignInOptions
        {
            Enabled = true, ClientId = "id", ClientSecret = "s",
            RedirectUri = "http://localhost:5000/identity/auth/google/callback",
        }));
    }

    [Fact]
    public void Email_trust_option_A_matrix()
    {
        Assert.True(GoogleSignInRules.IsEmailAuthoritative(Gmail()));
        Assert.True(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@company.example", true, "company.example", null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@company.example", true, null, null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@gmail.com", false, null, null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@notgmail.com", true, null, null)));
        // Strict parsing (P2-5): hd must equal the email domain,
        // one '@' only, gmail subdomain is not gmail.
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@company.example", true, "other.example", null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@company.example", true, "gmail.com", null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@gmail.com@evil.example", true, "evil.example", null)));
        Assert.False(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@sub.gmail.com", true, null, null)));
        Assert.True(GoogleSignInRules.IsEmailAuthoritative(
            new GoogleIdentity("s", "a@Company.Example", true, "company.example", null)));
    }

    [Fact]
    public void Safe_return_to_allowlist()
    {
        Assert.Equal("/app", GoogleSignInRules.SafeReturnTo("/app"));
        Assert.Equal("/app/orders", GoogleSignInRules.SafeReturnTo("/app/orders"));
        Assert.Equal("/onboarding", GoogleSignInRules.SafeReturnTo("/onboarding"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("https://evil.example/app"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("//evil.example"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/login"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app\\@evil.example"));
        Assert.Null(GoogleSignInRules.SafeReturnTo(null));
        // Dot-segment parity with the FE allowlist (P2-4).
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/../platform"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/%2e%2e/platform"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/%252e%252e/platform"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/./orders"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/%2e%2e%2fplatform"));
        Assert.Null(GoogleSignInRules.SafeReturnTo("/app/%zz"));
        Assert.Equal("/app/orders?x=../y",
            GoogleSignInRules.SafeReturnTo("/app/orders?x=../y"));
    }

    // ---- ID-token validation against a fake JWKS ----

    private static (OpenIdConnectConfiguration Config, SigningCredentials Credentials) FakeJwks(
        string kid = "test-kid-1")
    {
        var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = kid };
        var config = new OpenIdConnectConfiguration
        {
            Issuer = "https://accounts.google.com",
            TokenEndpoint = "https://oauth2.googleapis.com/token",
        };
        config.SigningKeys.Add(key);
        return (config, new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
    }

    private static string MintToken(
        SigningCredentials credentials, string nonce,
        string issuer = "https://accounts.google.com",
        string audience = "test-client-id",
        DateTime? expires = null, string subject = "sub-42")
    {
        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim("sub", subject),
                new System.Security.Claims.Claim("email", "person@gmail.com"),
                new System.Security.Claims.Claim("email_verified", "true"),
                new System.Security.Claims.Claim("name", "Person"),
                new System.Security.Claims.Claim("nonce", nonce),
            }),
            IssuedAt = DateTime.UtcNow.AddMinutes(-1),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = credentials,
        });
    }

    [Fact]
    public async Task Id_token_validation_accepts_valid_and_refuses_forgeries()
    {
        var (config, credentials) = FakeJwks();
        var nonceHash = OpaqueToken.Hash("nonce-1");

        var valid = await GoogleIdTokenValidator.ValidateAsync(
            MintToken(credentials, "nonce-1"), config, "test-client-id", nonceHash);
        Assert.NotNull(valid);
        Assert.Equal("sub-42", valid!.Subject);
        Assert.True(valid.EmailVerified);

        // Wrong audience / issuer / nonce / expiry all refuse.
        Assert.Null(await GoogleIdTokenValidator.ValidateAsync(
            MintToken(credentials, "nonce-1", audience: "other-app"),
            config, "test-client-id", nonceHash));
        Assert.Null(await GoogleIdTokenValidator.ValidateAsync(
            MintToken(credentials, "nonce-1", issuer: "https://evil.example"),
            config, "test-client-id", nonceHash));
        Assert.Null(await GoogleIdTokenValidator.ValidateAsync(
            MintToken(credentials, "nonce-2"), config, "test-client-id", nonceHash));
        Assert.Null(await GoogleIdTokenValidator.ValidateAsync(
            MintToken(credentials, "nonce-1", expires: DateTime.UtcNow.AddMinutes(-10)),
            config, "test-client-id", nonceHash));

        // Unknown kid / wrong signing key refuses (rollover is the
        // ConfigurationManager's job; an unlisted key never passes).
        var (_, otherCredentials) = FakeJwks();
        Assert.Null(await GoogleIdTokenValidator.ValidateAsync(
            MintToken(otherCredentials, "nonce-1"), config, "test-client-id", nonceHash));
    }

    // ---- start / callback / completion ----

    [Fact]
    public async Task Start_is_hidden_when_flag_off_or_unconfigured()
    {
        using var h = new Harness();
        h.Flags.Enabled = false;
        Assert.Null(await h.StartAsync("login", true, "/app"));
        Assert.Equal(GoogleCallbackOutcome.NotAvailable,
            (await h.Service.CallbackAsync("c", "s", null, null, null)).Outcome);

        using var unconfigured = new Harness(configured: false);
        Assert.Null(await unconfigured.StartAsync("login", true, "/app"));
    }

    [Fact]
    public async Task New_gmail_user_completes_with_mobile_and_gets_session()
    {
        using var h = new Harness();
        var url = await h.StartAsync("register", rememberMe: false, "/onboarding");
        Assert.NotNull(url);
        // State/nonce are stored hashed, never raw.
        var pending = await h.Env.Db.PendingExternalRegistrations.SingleAsync();
        Assert.Equal(OpaqueToken.Hash(h.Google.LastState!), pending.StateHash);
        Assert.NotEqual(h.Google.LastState, pending.StateHash);
        // Browser binding: only the correlation hash is stored.
        Assert.Equal(OpaqueToken.Hash(url!.CorrelationToken), pending.BrowserBindingHash);

        var callback = await h.CallbackWith(Gmail());
        Assert.Equal(GoogleCallbackOutcome.NeedsMobile, callback.Outcome);
        Assert.NotNull(callback.CompletionToken);
        // PKCE: the verifier presented hashes to the challenge sent.
        Assert.Equal(h.Google.LastChallenge,
            GoogleSignInRules.CodeChallenge(h.Google.LastVerifier!));

        var dto = await h.Service.GetPendingAsync(callback.CompletionToken);
        Assert.True(dto.IsSuccess);
        Assert.Equal("new.user@gmail.com", dto.Value.Email);
        Assert.True(dto.Value.EmailConfirmedByGoogle);

        var complete = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "0300 1234567".Replace(" ", "") });
        Assert.True(complete.IsSuccess, complete.Error?.Message);
        Assert.False(complete.Value.Response.EmailConfirmationRequired);
        Assert.NotNull(complete.Value.Session);
        Assert.False(complete.Value.Session!.RefreshPersistent); // remember-me honoured
        Assert.Equal("/onboarding", complete.Value.Response.ReturnTo);

        var user = await h.Env.Db.Users.SingleAsync(u => u.Email == "new.user@gmail.com");
        Assert.Null(user.PasswordHash); // Google-only, no forced password
        Assert.True(user.EmailConfirmed); // option A: gmail authoritative
        Assert.Equal("+923001234567", user.NormalizedMobile);
        var link = await h.Env.Db.ExternalLogins.SingleAsync();
        Assert.Equal("sub-1", link.ProviderSubject);
        Assert.Equal(user.Id, link.UserId);

        // Completion token is single-use.
        var replay = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03009998888" });
        Assert.True(replay.IsFailure);

        // Password login refuses cleanly for the Google-only account.
        var login = await h.Env.AuthService.LoginAsync(new LoginRequest
        {
            Email = "new.user@gmail.com",
            Password = "Whatever123!",
        });
        Assert.True(login.IsFailure);
        Assert.Equal("auth.invalid_credentials", login.Error!.Code);
    }

    [Fact]
    public async Task Non_authoritative_email_needs_house_confirmation_before_session()
    {
        using var h = new Harness(requireConfirmedEmail: true);
        await h.StartAsync("register", true, null);
        var callback = await h.CallbackWith(new GoogleIdentity(
            "sub-2", "person@company.example", EmailVerified: true,
            HostedDomain: null, Name: "Person"));
        Assert.Equal(GoogleCallbackOutcome.NeedsMobile, callback.Outcome);

        var complete = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03001112222" });
        Assert.True(complete.IsSuccess, complete.Error?.Message);
        Assert.True(complete.Value.Response.EmailConfirmationRequired);
        Assert.Null(complete.Value.Session);
        var user = await h.Env.Db.Users.SingleAsync(u => u.Email == "person@company.example");
        Assert.False(user.EmailConfirmed);
        Assert.Contains(user.Id, h.Verifier.SentTo);
    }

    [Fact]
    public async Task Completion_mobile_conflict_is_generic_and_retryable()
    {
        using var h = new Harness();
        await h.StartAsync("register", true, null);
        var callback = await h.CallbackWith(Gmail("sub-3", "third@gmail.com"));

        // Owner's seeded mobile collides.
        var conflict = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03001000001" });
        Assert.True(conflict.IsFailure);
        Assert.Equal("auth.google_completion_conflict", conflict.Error!.Code);

        // Pending survives the conflict: a different number works.
        var retry = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03003334444" });
        Assert.True(retry.IsSuccess, retry.Error?.Message);
    }

    [Fact]
    public async Task Existing_email_never_auto_links()
    {
        using var h = new Harness();
        await h.StartAsync("login", true, null);
        var callback = await h.CallbackWith(Gmail("sub-4", "owner@example.com"));
        Assert.Equal(GoogleCallbackOutcome.ExistingAccount, callback.Outcome);
        Assert.Empty(await h.Env.Db.ExternalLogins.ToListAsync());
        Assert.True(await h.Env.Db.IdentityAuditLogs.AnyAsync(
            a => a.EventType == IdentityAuditEventTypes.GoogleLinkConflict));
    }

    [Fact]
    public async Task Returning_linked_user_signs_in_by_sub_even_if_email_changed()
    {
        using var h = new Harness();
        await h.StartAsync("register", true, null);
        var first = await h.CallbackWith(Gmail("sub-5", "five@gmail.com"));
        await h.Service.CompleteAsync(first.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03005556666" });

        await h.StartAsync("login", rememberMe: true, "/app/orders");
        var second = await h.CallbackWith(Gmail("sub-5", "renamed@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.SignedIn, second.Outcome);
        Assert.NotNull(second.Session);
        Assert.Equal("/app/orders", second.ReturnTo);
        // Account email is NOT silently replaced by Google's.
        var user = await h.Env.Db.Users.SingleAsync(u => u.NormalizedMobile == "+923005556666");
        Assert.Equal("five@gmail.com", user.Email);
        var link = await h.Env.Db.ExternalLogins.AsNoTracking().SingleAsync();
        Assert.Equal("renamed@gmail.com", link.EmailAtLink); // snapshot only
        Assert.NotNull(link.LastLoginAtUtc);
    }

    [Fact]
    public async Task State_replay_and_cancellation_are_plain_failures()
    {
        using var h = new Harness();
        await h.StartAsync("login", true, null);
        var state = h.Google.LastState;
        h.Google.NextIdentity = Gmail("sub-6", "six@gmail.com");
        var first = await h.Service.CallbackAsync("code", state, null, h.Correlation, null);
        Assert.Equal(GoogleCallbackOutcome.NeedsMobile, first.Outcome);
        var replay = await h.Service.CallbackAsync("code", state, null, h.Correlation, null);
        Assert.Equal(GoogleCallbackOutcome.Failed, replay.Outcome);

        await h.StartAsync("register", true, null);
        var cancelled = await h.Service.CallbackAsync(
            null, h.Google.LastState, "access_denied", h.Correlation, null);
        Assert.Equal(GoogleCallbackOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal("register", cancelled.Intent);
    }

    // ---- linking / unlinking / set-password ----

    [Fact]
    public async Task Link_requires_password_proof_then_revokes_sessions()
    {
        using var h = new Harness();
        h.Env.SignInOwner();
        var wrong = await h.StartLinkAsync(
            new GoogleLinkRequest { Password = "WrongPass123!" });
        Assert.True(wrong.IsFailure);
        Assert.Equal("auth.wrong_current_password", wrong.Error!.Code);

        // A live refresh family: the same session the link legs
        // must present, and the family linking must revoke.
        await h.SeedSessionAsync(h.Env.OwnerUserId);
        h.Cache.Set(SecurityVersionCacheKeys.For(h.Env.OwnerUserId),
            (SecurityVersion: 0, IsActive: true, MustChangePassword: false));
        var versionBefore = (await h.Env.Db.Users.AsNoTracking()
            .SingleAsync(u => u.Id == h.Env.OwnerUserId)).SecurityVersion;

        var start = await h.StartLinkAsync(
            new GoogleLinkRequest { Password = "OwnerPass123!", ReturnTo = "/app" });
        Assert.True(start.IsSuccess, start.Error?.Message);
        // No authorization URL, no state in the start path (P1-1).
        Assert.Equal("/identity/auth/google/start?intent=link",
            start.Value.Response.StartUrl);
        Assert.NotNull(await h.ResumeLinkAsync());
        var callback = await h.CallbackWith(Gmail("sub-owner", "owner@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.Linked, callback.Outcome);

        var owner = await h.Env.Db.Users.AsNoTracking()
            .SingleAsync(u => u.Id == h.Env.OwnerUserId);
        Assert.Equal(versionBefore + 1, owner.SecurityVersion);
        Assert.False(owner.MustChangePassword); // verified account: no forced review
        var family = await h.Env.Db.RefreshTokens.AsNoTracking().SingleAsync();
        Assert.NotNull(family.RevokedAt);
        Assert.Equal("google_link_changed", family.RevokedReason);
        // Secver cache evicted with the bump (P2-2).
        Assert.False(h.Cache.TryGetValue(
            SecurityVersionCacheKeys.For(h.Env.OwnerUserId), out _));

        // Second link attempt refuses.
        var again = await h.StartLinkAsync(
            new GoogleLinkRequest { Password = "OwnerPass123!" });
        Assert.Equal("auth.google_already_linked", again.Error!.Code);
    }

    [Fact]
    public async Task Link_to_unverified_account_forces_password_review()
    {
        using var h = new Harness();
        // Pre-hijack shape: unverified account registered with a
        // gmail address; the real mailbox owner links Google.
        var squatted = new User
        {
            Id = Guid.NewGuid(),
            Email = "victim@gmail.com",
            NormalizedEmail = IdentityNormalizer.NormalizeEmail("victim@gmail.com"),
            Mobile = "+923007778888",
            NormalizedMobile = "+923007778888",
            PasswordHash = h.Env.Hasher.Hash("AttackerPass123!"),
            DisplayName = "Victim",
            IsActive = true,
            EmailConfirmed = false,
            CreatedAt = h.Env.Time.GetUtcNow().UtcDateTime,
        };
        h.Env.Db.Users.Add(squatted);
        await h.Env.Db.SaveChangesAsync();

        h.Env.SignInWith(squatted.Id, squatted.Email);
        await h.SeedSessionAsync(squatted.Id);
        var start = await h.StartLinkAsync(
            new GoogleLinkRequest { Password = "AttackerPass123!" });
        Assert.True(start.IsSuccess, start.Error?.Message);
        Assert.NotNull(await h.ResumeLinkAsync());
        var callback = await h.CallbackWith(Gmail("sub-victim", "victim@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.Linked, callback.Outcome);

        var after = await h.Env.Db.Users.AsNoTracking().SingleAsync(u => u.Id == squatted.Id);
        Assert.True(after.MustChangePassword); // password review forced
        Assert.True(after.EmailConfirmed); // authoritative Google email confirms
        Assert.Equal(1, after.SecurityVersion); // secver bumped, sessions revoked
    }

    [Fact]
    public async Task Link_sub_already_taken_conflicts()
    {
        using var h = new Harness();
        h.Env.Db.ExternalLogins.Add(new ExternalLogin
        {
            Id = Guid.NewGuid(),
            UserId = h.Env.StaffUserId,
            Provider = ExternalLoginProviders.Google,
            ProviderSubject = "sub-taken",
            LinkedAtUtc = h.Env.Time.GetUtcNow().UtcDateTime,
        });
        await h.Env.Db.SaveChangesAsync();

        h.Env.SignInOwner();
        await h.SeedSessionAsync(h.Env.OwnerUserId);
        await h.StartLinkAsync(new GoogleLinkRequest { Password = "OwnerPass123!" });
        Assert.NotNull(await h.ResumeLinkAsync());
        var callback = await h.CallbackWith(Gmail("sub-taken", "owner@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.LinkConflict, callback.Outcome);
        Assert.Equal(1, await h.Env.Db.ExternalLogins.CountAsync());
    }

    [Fact]
    public async Task Unlink_last_credential_refused_and_password_unlink_works()
    {
        using var h = new Harness();
        // Google-only account.
        await h.StartAsync("register", true, null);
        var callback = await h.CallbackWith(Gmail("sub-7", "seven@gmail.com"));
        var complete = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03007778888" });
        var userId = complete.Value.Response.User!.Id;

        h.Env.SignInWith(userId, "seven@gmail.com");
        var refused = await h.Service.UnlinkAsync(
            new GoogleUnlinkRequest { Password = "anything" });
        Assert.Equal("auth.google_last_credential", refused.Error!.Code);

        // P1-2: a plain session cannot set the first password —
        // empty-current change-password refuses and directs to
        // the verified-email reset flow; nothing changes.
        var setPassword = await h.Env.AuthService.ChangePasswordAsync(
            new ChangePasswordRequest { CurrentPassword = "", NewPassword = "MyNewPass123!" });
        Assert.True(setPassword.IsFailure);
        Assert.Equal("auth.first_password_via_email", setPassword.Error!.Code);
        Assert.Contains("Forgot password", setPassword.Error.Message);
        Assert.Null((await h.Env.Db.Users.AsNoTracking()
            .SingleAsync(u => u.Id == userId)).PasswordHash);
        var stillRefused = await h.Service.UnlinkAsync(
            new GoogleUnlinkRequest { Password = "MyNewPass123!" });
        Assert.Equal("auth.google_last_credential", stillRefused.Error!.Code);

        // The verified-email reset flow sets the first password
        // (represented here by the hash it would store); only
        // then can unlink proceed, with password re-entry.
        await h.Env.Db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(
                u => u.PasswordHash, h.Env.Hasher.Hash("MyNewPass123!")));
        h.Cache.Set(SecurityVersionCacheKeys.For(userId),
            (SecurityVersion: 0, IsActive: true, MustChangePassword: false));

        var wrong = await h.Service.UnlinkAsync(
            new GoogleUnlinkRequest { Password = "WrongPass123!" });
        Assert.Equal("auth.wrong_current_password", wrong.Error!.Code);

        var unlinked = await h.Service.UnlinkAsync(
            new GoogleUnlinkRequest { Password = "MyNewPass123!" });
        Assert.True(unlinked.IsSuccess, unlinked.Error?.Message);
        Assert.Empty(await h.Env.Db.ExternalLogins.ToListAsync());
        Assert.False(h.Cache.TryGetValue(SecurityVersionCacheKeys.For(userId), out _));

        var status = await h.Service.GetStatusAsync();
        Assert.True(status.IsSuccess);
        Assert.False(status.Value.Linked);
        Assert.True(status.Value.HasPassword);
        Assert.True(status.Value.Enabled);
    }

    [Fact]
    public async Task Status_reports_linked_google_account()
    {
        using var h = new Harness();
        h.Env.SignInOwner();
        await h.SeedSessionAsync(h.Env.OwnerUserId);
        await h.StartLinkAsync(new GoogleLinkRequest { Password = "OwnerPass123!" });
        Assert.NotNull(await h.ResumeLinkAsync());
        await h.CallbackWith(Gmail("sub-status", "owner@gmail.com"));
        var status = await h.Service.GetStatusAsync();
        Assert.True(status.Value.Linked);
        Assert.Equal("owner@gmail.com", status.Value.Email);
        Assert.True(status.Value.HasPassword);
    }

    // ---- security review P1-1 / P1-3 / P2-1 ----

    [Fact]
    public async Task Callback_without_the_starting_browsers_cookie_refuses()
    {
        using var h = new Harness();
        await h.StartAsync("login", true, null);
        h.Google.NextIdentity = Gmail("sub-csrf", "csrf@gmail.com");

        // Login CSRF shape: captured code+state replayed into a
        // browser with no / the wrong correlation cookie.
        var noCookie = await h.Service.CallbackAsync(
            "code", h.Google.LastState, null, null, null);
        Assert.Equal(GoogleCallbackOutcome.Failed, noCookie.Outcome);
        var wrongCookie = await h.Service.CallbackAsync(
            "code", h.Google.LastState, null, "attacker-cookie-value", null);
        Assert.Equal(GoogleCallbackOutcome.Failed, wrongCookie.Outcome);
        Assert.Empty(await h.Env.Db.ExternalLogins.ToListAsync());

        // The legitimate browser is not burned by the replays:
        // its own callback still completes.
        var legit = await h.CallbackWith(Gmail("sub-csrf", "csrf@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.NeedsMobile, legit.Outcome);
    }

    [Fact]
    public async Task Link_resume_and_callback_require_cookie_and_same_session()
    {
        using var h = new Harness();
        h.Env.SignInOwner();
        await h.SeedSessionAsync(h.Env.OwnerUserId);
        var start = await h.StartLinkAsync(
            new GoogleLinkRequest { Password = "OwnerPass123!" });
        Assert.True(start.IsSuccess, start.Error?.Message);

        // Resume is never bearer-only: no cookie, wrong cookie,
        // cookie without session, cookie with another user's
        // session all refuse.
        Assert.Null(await h.Service.ResumeLinkAsync(null, h.Refresh));
        Assert.Null(await h.Service.ResumeLinkAsync("wrong-cookie", h.Refresh));
        Assert.Null(await h.Service.ResumeLinkAsync(h.Correlation, null));
        var otherSession = await h.SeedSessionAsync(h.Env.StaffUserId);
        Assert.Null(await h.Service.ResumeLinkAsync(h.Correlation, otherSession));
        h.Refresh = null;
        await h.SeedSessionAsync(h.Env.OwnerUserId);
        Assert.NotNull(await h.ResumeLinkAsync());

        // Callback under a different/no session refuses even with
        // the right correlation cookie, and does not consume.
        h.Google.NextIdentity = Gmail("sub-link-csrf", "owner@gmail.com");
        var noSession = await h.Service.CallbackAsync(
            "code", h.Google.LastState, null, h.Correlation, null);
        Assert.Equal(GoogleCallbackOutcome.Failed, noSession.Outcome);
        var wrongSession = await h.Service.CallbackAsync(
            "code", h.Google.LastState, null, h.Correlation, otherSession);
        Assert.Equal(GoogleCallbackOutcome.Failed, wrongSession.Outcome);
        Assert.Empty(await h.Env.Db.ExternalLogins.ToListAsync());

        // Same browser + same session completes the link.
        var legit = await h.CallbackWith(Gmail("sub-link-csrf", "owner@gmail.com"));
        Assert.Equal(GoogleCallbackOutcome.Linked, legit.Outcome);
    }

    [Fact]
    public async Task Completion_attempts_are_capped_per_pending_record()
    {
        using var h = new Harness();
        await h.StartAsync("register", true, null);
        var callback = await h.CallbackWith(Gmail("sub-cap", "cap@gmail.com"));

        // Three conflict probes (seeded owner mobile) spend the cap.
        for (var i = 0; i < 3; i++)
        {
            var probe = await h.Service.CompleteAsync(callback.CompletionToken,
                new GoogleCompleteRequest { Mobile = "03001000001" });
            Assert.Equal("auth.google_completion_conflict", probe.Error!.Code);
        }

        // The record is consumed: even a free mobile now answers
        // start-again, and the pending view is expired too.
        var fourth = await h.Service.CompleteAsync(callback.CompletionToken,
            new GoogleCompleteRequest { Mobile = "03009990000" });
        Assert.Equal("auth.google_pending_expired", fourth.Error!.Code);
        var pending = await h.Service.GetPendingAsync(callback.CompletionToken);
        Assert.Equal("auth.google_pending_expired", pending.Error!.Code);
        Assert.Empty(await h.Env.Db.Users
            .Where(u => u.Email == "cap@gmail.com").ToListAsync());
    }

    private sealed class StubTokenHandler(string idToken) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id_token\":\"" + idToken + "\"}",
                    System.Text.Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task Unknown_kid_refreshes_jwks_once_then_validates()
    {
        var (oldConfig, _) = FakeJwks();
        var (newConfig, newCredentials) = FakeJwks("test-kid-2");
        var token = MintToken(newCredentials, "nonce-roll");
        var refreshes = 0;
        var client = new GoogleOidcClient(
            new GoogleSignInOptions
            {
                Enabled = true, ClientId = "test-client-id",
                ClientSecret = "test-secret",
                RedirectUri = "https://app.example.com/identity/auth/google/callback",
            },
            () => new HttpClient(new StubTokenHandler(token)),
            NullLogger<GoogleOidcClient>.Instance,
            _ => Task.FromResult(oldConfig),
            _ => { refreshes++; return Task.FromResult(newConfig); });

        var identity = await client.ExchangeCodeAsync(
            "code", "verifier", OpaqueToken.Hash("nonce-roll"));
        Assert.NotNull(identity);
        Assert.Equal("sub-42", identity!.Subject);
        Assert.Equal(1, refreshes);

        // Still unknown after refresh: fail closed, one refresh.
        refreshes = 0;
        var staleClient = new GoogleOidcClient(
            new GoogleSignInOptions
            {
                Enabled = true, ClientId = "test-client-id",
                ClientSecret = "test-secret",
                RedirectUri = "https://app.example.com/identity/auth/google/callback",
            },
            () => new HttpClient(new StubTokenHandler(token)),
            NullLogger<GoogleOidcClient>.Instance,
            _ => Task.FromResult(oldConfig),
            _ => { refreshes++; return Task.FromResult(oldConfig); });
        Assert.Null(await staleClient.ExchangeCodeAsync(
            "code", "verifier", OpaqueToken.Hash("nonce-roll")));
        Assert.Equal(1, refreshes);
    }
}
