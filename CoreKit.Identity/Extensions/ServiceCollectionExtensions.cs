using CoreKit.Identity.Constants;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Repositories;
using CoreKit.Identity.Security;
using CoreKit.Identity.Outbox;
using CoreKit.Identity.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using CoreKit.Identity.Validation;
using FluentValidation;

namespace CoreKit.Identity.Extensions;

public static class ServiceCollectionExtensions
{
    public const string ConnectionStringName = "Default";

    /// <summary>
    /// The smallest registration: the Identity database, a clock and the password hasher.
    /// Tools such as the seeder use this and nothing else.
    /// </summary>
    public static IServiceCollection AddIdentityPersistence(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<DbContextOptionsBuilder>? configureDatabase = null)
    {
        services.AddOptions<CoreKit.Shared.DatabaseOptions>()
            .Bind(configuration.GetSection(CoreKit.Shared.DatabaseOptions.SectionName))
            .Validate(o => o.MaxPoolSize is null or (> 0 and <= CoreKit.Shared.DatabasePoolPolicy.MaxPoolSizeCeiling),
                $"Database:MaxPoolSize must be between 1 and {CoreKit.Shared.DatabasePoolPolicy.MaxPoolSizeCeiling} when set.")
            .Validate(o => o.CommandTimeoutSeconds is null or (> 0 and <= CoreKit.Shared.DatabasePoolPolicy.CommandTimeoutSecondsCeiling),
                $"Database:CommandTimeoutSeconds must be between 1 and {CoreKit.Shared.DatabasePoolPolicy.CommandTimeoutSecondsCeiling} when set.")
            .Validate(o => o.MaxRetryAttempts >= 1, "Database:MaxRetryAttempts must be at least 1.")
            .ValidateOnStart();

        services.AddDbContextPool<IdentityDbContext>((sp, options) =>
        {
            if (configureDatabase is not null)
            {
                configureDatabase(options);
                return;
            }

            var connectionString = configuration.GetConnectionString(ConnectionStringName)
                ?? throw new InvalidOperationException(
                    $"Connection string '{ConnectionStringName}' is missing. " +
                    "Set ConnectionStrings:Default (user-secrets or the ConnectionStrings__Default environment variable).");

            var database = sp.GetRequiredService<IOptions<CoreKit.Shared.DatabaseOptions>>().Value;
            IdentityDbContextConfigurator.Configure(options, connectionString, database);

            // RLS interceptors removed per P1A plan (defective PostgreSQL command construction).
        });

        // TryAdd: a host or a test may register its own clock or hasher first.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPasswordHasher>(_ => new PasswordHasher());

        return services;
    }

    /// <summary>
    /// Registers all of Identity for a web app: database, repositories, services, JWT authentication,
    /// permission-based authorization and rate limiting.
    /// Reads "ConnectionStrings:Default", "Identity:Jwt" and "Identity:RateLimit" from configuration.
    /// </summary>
    /// <param name="configureDatabase">
    /// Optional. Replaces the PostgreSQL setup, which is how tests plug in an in-memory database.
    /// </param>
    public static IServiceCollection AddIdentity(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<DbContextOptionsBuilder>? configureDatabase = null)
    {
        services.AddIdentityPersistence(configuration, configureDatabase);

        // FluentValidation (Stage 4): AddIdentity is the registration path for
        // AuthService/UserService/EmailVerificationService/PasswordResetService/
        // PlatformAuthService, which constructor-inject IValidator<T> for their
        // request DTOs. Until now only the opt-in AddIdentityRegistration()
        // extension registered validators (for RegisterRequest), so a host using
        // AddIdentity alone had no validator registrations for these services.
        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>();

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.SigningKey) && Encoding.UTF8.GetByteCount(o.SigningKey) >= 32,
                "Identity:Jwt:SigningKey must be set and at least 32 bytes long.")
            .Validate(
                o => !IsPlaceholderSigningKey(o.SigningKey),
                "Identity:Jwt:SigningKey cannot be a known placeholder or weak default. Generate a cryptographically random key (32+ bytes).")
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.Issuer) && !string.IsNullOrWhiteSpace(o.Audience),
                "Identity:Jwt:Issuer and Identity:Jwt:Audience must be set.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.PlatformAudience) && o.PlatformAudience != o.Audience,
                "Identity:Jwt:PlatformAudience must be set and differ from the public audience.")
            .Validate(o => o.PlatformAccessTokenMinutes is >= 1 and <= 30,
                "Identity:Jwt:PlatformAccessTokenMinutes must be 1 to 30.")
            .Validate(o => o.AccessTokenMinutes is >= 1 and <= 120, "Identity:Jwt:AccessTokenMinutes must be 1 to 120.")
            .Validate(o => o.RefreshTokenDays is >= 1 and <= 365, "Identity:Jwt:RefreshTokenDays must be 1 to 365.")
            .Validate(o => o.RefreshTokenAbsoluteDays >= 0, "Identity:Jwt:RefreshTokenAbsoluteDays must be 0 or greater.")
            .Validate(o => o.RefreshReuseGraceSeconds >= 0, "Identity:Jwt:RefreshReuseGraceSeconds must be 0 or greater.")
            .Validate(o => o.SecurityVersionCacheSeconds >= 0, "Identity:Jwt:SecurityVersionCacheSeconds must be 0 or greater.")
            .ValidateOnStart(); // a missing secret stops the app at startup, not on the first login

        static bool IsPlaceholderSigningKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return true;

            var trimmed = key.Trim();

            // Reject unexpanded environment-variable placeholders such as "${JWT_SIGNING_KEY}" or "%(KEY)s".
            // These indicate a misconfigured deployment where the secret was never injected.
            if (trimmed.StartsWith("${", StringComparison.Ordinal) ||
                trimmed.StartsWith("%(", StringComparison.Ordinal) ||
                trimmed.StartsWith("%{", StringComparison.Ordinal))
                return true;

            var normalized = trimmed.ToLowerInvariant();
            var placeholders = new[]
            {
                // All previous known weak/placeholder patterns
                "your-super-secret-signing-key-at-least-32-chars-long",
                "your-secret-key-here",
                "secret",
                "changeme",
                "changeme123",
                "supersecret",
                "supersecretkey",
                "development-secret-key-do-not-use-in-production",
                "test-secret-key",
                "placeholder",
                "default",
                "insecure",
                "weak",
                "example",
                "sample",
                // Patterns introduced by this project's own appsettings history
                "dev-only",
                "dev-signing-key",
                "audit-signing-key",
                "1234567890"
            };

            // Short words ("weak", "default", "secret", ...) only count when they ARE the whole key.
            // Matching them anywhere rejected perfectly good random keys that happened to contain such a word.
            // Long phrases still count when they appear anywhere in the key.
            return placeholders.Any(p => normalized == p
                             || (p.Length >= 12 && normalized.Contains(p, StringComparison.OrdinalIgnoreCase)))
                || normalized.Length < 32
                || normalized.Distinct().Count() < 10; // catches "aaaa...", "changemechangeme..." style keys
        }

        services.AddOptions<IdentityRateLimitOptions>()
            .Bind(configuration.GetSection(IdentityRateLimitOptions.SectionName))
            .Validate(o => o.PermitLimit >= 1 && o.RefreshPermitLimit >= 1 && o.WindowSeconds >= 1, "Identity:RateLimit values must be positive.")
            .ValidateOnStart();

        services.AddOptions<IdentityEmailVerificationOptions>()
            .Bind(configuration.GetSection(IdentityEmailVerificationOptions.SectionName))
            .Validate(o => o.TokenHours is >= 1 and <= 168 && o.ResendCooldownSeconds >= 0,
                "Identity:EmailVerification values are out of range.")
            .ValidateOnStart();

        services.AddOptions<PlatformTotpOptions>()
            .Bind(configuration.GetSection(PlatformTotpOptions.SectionName))
            .Validate(o => o.FailedAttemptThreshold is >= 1 and <= 100 && o.LockoutMinutes is >= 1 and <= 1440,
                "Identity:PlatformTotp:FailedAttemptThreshold must be 1 to 100 and Identity:PlatformTotp:LockoutMinutes must be 1 to 1440.")
            .Validate(o => string.IsNullOrWhiteSpace(o.EncryptionKey) || IsValidTotpEncryptionKey(o.EncryptionKey),
                "Identity:PlatformTotp:EncryptionKey must be a base64-encoded 32-byte key when set.")
            .ValidateOnStart();

        static bool IsValidTotpEncryptionKey(string value)
        {
            try { return Convert.FromBase64String(value).Length == 32; }
            catch (FormatException) { return false; }
        }

        services.AddOptions<IdentityCookieSessionOptions>()
            .Bind(configuration.GetSection(IdentityCookieSessionOptions.SectionName))
            // CrossSite cookies are SameSite=None, which browsers only
            // accept with Secure; the combination without it would
            // silently never persist.
            .Validate(o => !o.CrossSite || o.RequireSecure,
                "Identity:CookieSession:CrossSite requires Identity:CookieSession:RequireSecure=true.")
            .ValidateOnStart();

        services.AddOptions<IdentityLockoutOptions>()
            .Bind(configuration.GetSection(IdentityLockoutOptions.SectionName))
            .Validate(o => o.Threshold is >= 1 and <= 100 && o.DurationMinutes is >= 1 and <= 1440,
                "Identity:Lockout:Threshold must be 1 to 100 and Identity:Lockout:DurationMinutes must be 1 to 1440.")
            .ValidateOnStart();

        services.AddOptions<IdentityPasswordResetOptions>()
            .Bind(configuration.GetSection(IdentityPasswordResetOptions.SectionName))
            .Validate(o => o.TokenMinutes is >= 5 and <= 1440,
                "Identity:PasswordReset:TokenMinutes must be 5 to 1440.")
            .ValidateOnStart();

        services.AddOptions<IdentityCaptchaOptions>()
            .Bind(configuration.GetSection(IdentityCaptchaOptions.SectionName))
            .Validate(o => o.EmailFailureThreshold >= 1 && o.IpFailureThreshold >= 1 && o.WindowMinutes >= 1
                           && o.VerifyTimeoutSeconds is >= 1 and <= 30,
                "Identity:Captcha thresholds / window must be >= 1 and VerifyTimeoutSeconds 1 to 30.")
            .Validate(o => o.Mode == CaptchaMode.Off
                           || (!string.IsNullOrWhiteSpace(o.SecretKey)
                               && !string.IsNullOrWhiteSpace(o.SiteKey)
                               && o.Provider?.Trim().ToLowerInvariant() is "turnstile" or "hcaptcha" or "recaptcha"
                               && Uri.TryCreate(o.VerifyUrl, UriKind.Absolute, out var verifyUri)
                               && verifyUri.Scheme == Uri.UriSchemeHttps),
                "Identity:Captcha needs SecretKey, the public SiteKey, a Provider of turnstile/hcaptcha/recaptcha "
                + "and an https VerifyUrl when Mode is not Off (B4: without the site key the client widget "
                + "cannot render and the challenge is unanswerable).")
            // D-146A: the widget ships in the frontend (captcha-config
            // driven), but enabling Mode before that client is deployed
            // locks every login out (auth.captcha_required with no way
            // to answer). Require the operator to assert the widget
            // client is deployed before startup accepts a non-Off mode;
            // incomplete captcha config refuses startup, never Off.
            .Validate(o => o.Mode == CaptchaMode.Off || o.ClientWidgetConfigured,
                "Identity:Captcha Mode is not Off but ClientWidgetConfigured is false. "
                + "Do not enable captcha until the client renders a captcha widget and sends captchaToken on login; "
                + "then set Identity:Captcha:ClientWidgetConfigured=true.")
            .ValidateOnStart();
        // Google sign-in (business accounts only, owner 2026-12-21):
        // disabled by default; enabled-but-partial refuses startup
        // naming keys only. The born-dark identity.google_sign_in
        // flag is the second server-side gate.
        services.AddOptions<GoogleSignInOptions>()
            .Bind(configuration.GetSection(GoogleSignInOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<GoogleSignInOptions>, GoogleSignInOptionsValidator>();
        services.AddHttpClient(nameof(GoogleOidcClient), client =>
            client.Timeout = TimeSpan.FromSeconds(10));
        services.TryAddSingleton<IGoogleOidcClient, GoogleOidcClient>();
        services.AddScoped<IGoogleSignInService, GoogleSignInService>();

        services.AddHttpClient();
        services.TryAddSingleton<ICaptchaVerifier, HttpCaptchaVerifier>();
        services.TryAddScoped<ILoginRiskGate, LoginRiskGate>();
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        services.AddSingleton<PlatformTokenRevocation>();

        // CTO-06: identity email (verification, password reset, registration
        // notices) is queued durably in the database and delivered by a
        // leased background dispatcher with bounded retry/dead-letter,
        // replacing the in-process channel that lost mail on shutdown and
        // dropped it when full. Enqueue is a fast DB write, so request
        // timing still does not wait on a mail provider.
        services.AddIdentityEmailQueue(configuration);

        // Persistence: the only code that touches the DbContext.
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUserLockoutRepository, UserLockoutRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IEmailVerificationTokenRepository, EmailVerificationTokenRepository>();
        services.AddScoped<IIdentityAuditRecorder, IdentityAuditRecorder>();

        // Focused collaborators.
        services.AddScoped<IAdministratorGuard>(sp => new AdministratorGuard(
            sp.GetRequiredService<IPlatformAdministratorProvider>(),
            sp.GetRequiredService<IUserRepository>(),
            sp.GetRequiredService<IdentityDbContext>(),
            // REV-R2-02: RequireMfa joins the sign-in-capable predicate.
            sp.GetService<IOptions<PlatformTotpOptions>>()));
        services.AddScoped<ISessionIssuer, SessionIssuer>();
        services.AddSingleton<ITokenService, TokenService>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();

        // Password-reset tokens are signed with a key derived from the JWT signing key and a purpose label.
        services.AddSingleton(sp =>
            new PasswordResetTokenProtector(sp.GetRequiredService<IOptions<JwtOptions>>().Value.SigningKey));

        // Business services.
        services.AddScoped<IAuthService, AuthService>();
        // Bilingual tutorials Phase B: per-account state beside /me.
        services.AddScoped<IUserTutorialService, UserTutorialService>();
        services.TryAddScoped<IUserAccessTokenIssuer, UserAccessTokenIssuer>();
        services.AddScoped<IPasswordResetService, PasswordResetService>();
        services.AddScoped<IUserService, UserService>();
        // B-21(b), D-128: the self-service deactivation→deletion pipeline.
        services.AddScoped<IAccountDeletionService, AccountDeletionService>();
        services.TryAddScoped<IUserStatusReader, UserStatusReader>();
        // T4-05/T4-03: identity audit read + platform staff summaries.
        services.TryAddScoped<IdentityAdminQueries>();
        services.TryAddScoped<IIdentityAuditLog>(sp => sp.GetRequiredService<IdentityAdminQueries>());
        services.TryAddScoped<IPlatformStaffDirectory>(sp => sp.GetRequiredService<IdentityAdminQueries>());
        services.TryAddScoped<IUserContactReader, UserContactReader>();
        services.TryAddScoped<IUserLookupReader, UserLookupReader>();
        services.TryAddScoped<IEmployeeAccountProvisioner, EmployeeAccountProvisioner>();

        // Standalone fail-closed / neutral defaults (Integration overrides these when composed).
        services.TryAddScoped<IPlatformAdministratorProvider, EmptyPlatformAdministratorProvider>();
        services.TryAddScoped<IUserDeletionGuard, AllowUserDeletionGuard>();
        services.TryAddScoped<IIdentityAdminAuthorizer, DenyAllIdentityAdminAuthorizer>();

        services.TryAddSingleton<IIdentityEmailSender, NullIdentityEmailSender>();

        // Outbox for durable integration events (account deletion, etc.)
        services.AddIdentityOutbox(configuration);

        services.AddScoped<IEmailVerificationService, EmailVerificationService>();
        services.AddSingleton<PlatformTotpAuthenticator>();
        services.AddScoped<IPlatformAuthService, PlatformAuthService>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddJwtBearer("PlatformBearer");

        // Read the settings lazily, so they come from the same validated options the token service uses.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((bearer, jwtOptions) =>
                ConfigureJwtBearer(bearer, jwtOptions.Value, jwtOptions.Value.Audience));

        services.AddOptions<JwtBearerOptions>("PlatformBearer")
            .Configure<IOptions<JwtOptions>>((bearer, jwtOptions) =>
                ConfigureJwtBearer(bearer, jwtOptions.Value, jwtOptions.Value.PlatformAudience));

        // Fallback policy (N-13): every endpoint requires an authenticated user
        // unless it carries its own authorization metadata or an explicit
        // AllowAnonymous. The endpoint audit (2026-12-09) found every current
        // endpoint individually protected — the fallback exists so the NEXT
        // forgotten endpoint ships authenticated instead of anonymous. The
        // audited anonymous surface is: the auth endpoints (login, register,
        // refresh, logout-by-token, verify/resend email, forgot/reset
        // password, platform login/MFA enrolment), the Store public API
        // (/s/{slug}…, /qr/table/validate), the public order placement/status
        // endpoints, the public plan catalogue, and the health probes — each
        // carries AllowAnonymous explicitly.
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            limiter.AddPolicy(IdentityRateLimiting.AuthPolicy, httpContext =>
            {
                var settings = httpContext.RequestServices.GetRequiredService<IOptions<IdentityRateLimitOptions>>().Value;

                if (!settings.Enabled)
                    return RateLimitPartition.GetNoLimiter("identity-unlimited");

                // Behind a reverse proxy this is the proxy's address unless forwarded headers are configured.
                var normalizedPath = (httpContext.Request.Path.Value ?? string.Empty).TrimEnd('/').ToLowerInvariant();
                var client = (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown") + ":" + normalizedPath;

                return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.PermitLimit,
                    Window = TimeSpan.FromSeconds(settings.WindowSeconds),
                    QueueLimit = 0
                });
            });

            // AUTH-BE-04: refresh has its own higher per-IP limit (cookie
            // possession, not credential guessing). Partitioned by IP +
            // path like AuthPolicy so tenant and platform refresh do not
            // share one bucket.
            limiter.AddPolicy(IdentityRateLimiting.RefreshPolicy, httpContext =>
            {
                var settings = httpContext.RequestServices.GetRequiredService<IOptions<IdentityRateLimitOptions>>().Value;

                if (!settings.Enabled)
                    return RateLimitPartition.GetNoLimiter("identity-refresh-unlimited");

                var normalizedPath = (httpContext.Request.Path.Value ?? string.Empty).TrimEnd('/').ToLowerInvariant();
                var client = (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown") + ":" + normalizedPath;

                return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.RefreshPermitLimit,
                    Window = TimeSpan.FromSeconds(settings.WindowSeconds),
                    QueueLimit = 0
                });
            });

            limiter.AddPolicy(IdentityRateLimiting.AdminWritePolicy, httpContext =>
            {
                var settings = httpContext.RequestServices.GetRequiredService<IOptions<IdentityRateLimitOptions>>().Value;

                if (!settings.Enabled)
                    return RateLimitPartition.GetNoLimiter("identity-admin-unlimited");

                var userId = httpContext.User?.FindFirst("sub")?.Value;
                var key = !string.IsNullOrEmpty(userId)
                    ? $"user:{userId}"
                    : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.PermitLimit,
                    Window = TimeSpan.FromSeconds(settings.WindowSeconds),
                    QueueLimit = 0
                });
            });
        });

        return services;
    }

    private static void ConfigureJwtBearer(JwtBearerOptions bearer, JwtOptions jwt, string audience)
    {
        bearer.MapInboundClaims = false;
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ValidateLifetime = true,
            // SEC-4 (MVP-08): pin the accepted algorithm to the one
            // TokenService signs with (HS256). Defence in depth against
            // alg-confusion if keys/algorithms ever change.
            ValidAlgorithms = new[] { Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256 },
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "name",
            RoleClaimType = "role"
            // Key rotation: ExtraSigningKeys not available in this IdentityModel version.
            // For key rotation, upgrade the SigningKey and re-issue tokens. The dedicated
            // TOTP encryption key (PlatformTotp:EncryptionKey) is already configured for
            // separate TOTP key rotation with AAD-protected ciphertext.
        };
        bearer.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var secVerClaim = context.Principal?.FindFirst("secver");
                if (secVerClaim is null || !int.TryParse(secVerClaim.Value, out var tokenSecVer))
                {
                    context.Fail("Missing or invalid SecurityVersion claim.");
                    return;
                }
                var subClaim = context.Principal?.FindFirst(JwtRegisteredClaimNames.Sub);
                if (subClaim is null || !Guid.TryParse(subClaim.Value, out var userId))
                {
                    context.Fail("Missing or invalid subject claim.");
                    return;
                }

                var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
                var cacheKey = SecurityVersionCacheKeys.For(userId);
                var cacheSeconds = jwt.SecurityVersionCacheSeconds;
                // Cache the (SecurityVersion, IsActive) pair and check BOTH on every validation:
                // caching the version alone let a deactivated user whose version had not changed
                // keep authenticating until the cache entry expired.
                if (cacheSeconds <= 0 || !cache.TryGetValue<(int SecurityVersion, bool IsActive, bool MustChangePassword)>(cacheKey, out var cached))
                {
                    var userRepository = context.HttpContext.RequestServices.GetRequiredService<IUserRepository>();
                    var user = await userRepository.FindByIdAsync(userId, context.HttpContext.RequestAborted);
                    if (user is null)
                    {
                        context.Fail("User not found or inactive.");
                        return;
                    }
                    cached = (user.SecurityVersion, user.IsActive, user.MustChangePassword);
                    if (cacheSeconds > 0)
                        cache.Set(cacheKey, cached, TimeSpan.FromSeconds(cacheSeconds));
                }
                if (!cached.IsActive)
                {
                    context.Fail("User not found or inactive.");
                    return;
                }
                if (cached.SecurityVersion != tokenSecVer)
                    context.Fail("Token SecurityVersion does not match current user SecurityVersion.");

                // Audit A-12: an administrator-set password is one-time.
                // Until it is changed, the token admits only the
                // change-password and me paths.
                if (cached.MustChangePassword)
                {
                    var path = context.HttpContext.Request.Path.Value ?? string.Empty;
                    if (!path.EndsWith("/identity/auth/change-password", StringComparison.OrdinalIgnoreCase)
                        && !path.EndsWith("/identity/auth/me", StringComparison.OrdinalIgnoreCase)
                        && !path.EndsWith("/platform/auth/logout", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Fail("Password change required.");
                        return;
                    }
                }

                // Platform token revocation (A-3): a logged-out platform token's JTI is
                // blocklisted for the remainder of its lifetime. Regular access tokens
                // rely on refresh-token rotation + secver instead.
                if (audience == jwt.PlatformAudience)
                {
                    var jtiClaim = context.Principal?.FindFirst(JwtRegisteredClaimNames.Jti);
                    if (jtiClaim is not null)
                    {
                        var revocation = context.HttpContext.RequestServices.GetRequiredService<PlatformTokenRevocation>();
                        var identityDb = context.HttpContext.RequestServices
                            .GetRequiredService<IdentityDbContext>();
                        if (await revocation.IsRevokedAsync(identityDb, jtiClaim.Value,
                                DateTime.UtcNow, context.HttpContext.RequestAborted))
                        {
                            context.Fail("Platform token has been revoked.");
                            return;
                        }
                    }
                }
            }
        };
    }
}

internal sealed class NullIdentityEventPublisher : IIdentityEventPublisher
{
    public Task PublishAsync<TEvent>(TEvent integrationEvent, CancellationToken ct = default)
        where TEvent : IIdentityIntegrationEvent
        => Task.CompletedTask;
}

internal sealed class EmptyPlatformAdministratorProvider : IPlatformAdministratorProvider
{
    public Task<IReadOnlyList<Guid>> GetPlatformAdministratorUserIdsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());

    public Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(false);
}

internal sealed class AllowUserDeletionGuard : IUserDeletionGuard
{
    public Task<bool> CanDeleteUserAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(true);
}

internal sealed class DenyAllIdentityAdminAuthorizer : IIdentityAdminAuthorizer
{
    public Task<bool> IsAllowedAsync(IdentityAdminOperation operation, CancellationToken ct = default)
        => Task.FromResult(false);
}
