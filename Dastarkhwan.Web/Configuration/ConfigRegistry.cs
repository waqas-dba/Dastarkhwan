namespace Dastarkhwan.Web.Configuration;

/// <summary>Classification of a configuration value (centralized
/// configuration &amp; secrets program, proposal §2/§4). Public values may
/// be committed and, where listed, served to browsers; Secret values
/// live only in User Secrets (Development), the protected operator
/// .env, or a mounted secret file — never git, frontend, or logs.</summary>
public enum ConfigClass { Public, Secret }

/// <summary>One registry row: the canonical app key, its class, when it
/// is required, the operator (compose .env) name, and the container
/// (Section__Key) name compose forwards. Empty operator/container names
/// mean the key is not operator-forwarded (code default / appsettings).
/// scripts/check-config-parity.sh parses these rows and asserts every
/// operator name is in docker-compose.env.example and every container
/// name is forwarded by docker-compose.yml, so the registry, compose
/// and the env example cannot drift apart silently again.</summary>
public sealed record ConfigEntry(
    string Key, ConfigClass Class, string Required, string OperatorName, string ContainerName);

/// <summary>
/// The single config registry (proposal §4.7). Every operator-facing
/// setting is listed once here (bound sections with no operator knob
/// keep code/appsettings defaults and have no row); startup validation, placeholder
/// rejection, secret-file loading and the parity script all read this
/// list instead of re-deriving it. Tenant/store/branch settings and
/// feature-flag rollout are database-owned and deliberately absent.
/// </summary>
public static class ConfigRegistry
{
    private static ConfigEntry P(string key, string required, string op = "", string container = "")
        => new(key, ConfigClass.Public, required, op, container);
    private static ConfigEntry S(string key, string required, string op = "", string container = "")
        => new(key, ConfigClass.Secret, required, op, container);

    public static readonly IReadOnlyList<ConfigEntry> Entries = new[]
    {
        // Deployment-only operator values (consumed by compose/Caddy,
        // not bound by the app; listed so parity covers them).
        P("Deployment:AppHost", "required in production", "APP_HOST"),
        P("Deployment:AcmeEmail", "required in production", "ACME_EMAIL"),
        P("Deployment:FeDistPath", "optional", "FE_DIST_PATH"),
        P("Deployment:ReleaseTag", "optional", "DK_RELEASE_TAG"),
        P("Deployment:BuildSha", "optional", "DK_BUILD_SHA"),
        P("Deployment:BuildDate", "optional", "DK_BUILD_DATE"),
        S("Deployment:PostgresPassword", "required in production", "POSTGRES_PASSWORD"),
        S("Deployment:PostgresAppPassword", "required at RLS activation", "POSTGRES_APP_PASSWORD"),
        P("Deployment:PgMaxConnections", "optional", "PG_MAX_CONNECTIONS"),
        P("Deployment:PgLogMinDurationMs", "optional", "PG_LOG_MIN_DURATION_MS"),
        P("Deployment:SecretsDir", "optional host secret-file directory", "SECRETS_DIR"),

        // Database: one shared credential for all module contexts.
        // Crown jewel: may come from a mounted file instead of env
        // (ConnectionStrings:DefaultFile / CONNECTION_STRING_FILE).
        S("ConnectionStrings:Default", "required always", "DB_RUNTIME_PASSWORD", "ConnectionStrings__Default"),
        P("Deployment:DbRuntimeUser", "optional", "DB_RUNTIME_USER"),
        S("ConnectionStrings:DefaultFile", "alternative to env credential", "CONNECTION_STRING_FILE", "ConnectionStrings__DefaultFile"),
        P("Database:MaxPoolSize", "optional", "DATABASE_MAX_POOL_SIZE", "Database__MaxPoolSize"),
        P("Database:CommandTimeoutSeconds", "optional", "DATABASE_COMMAND_TIMEOUT_SECONDS", "Database__CommandTimeoutSeconds"),
        P("Database:EnableRetryOnFailure", "optional", "DATABASE_ENABLE_RETRY_ON_FAILURE", "Database__EnableRetryOnFailure"),
        P("Database:MaxRetryAttempts", "optional", "DATABASE_MAX_RETRY_ATTEMPTS", "Database__MaxRetryAttempts"),

        // Identity secrets (crown jewels support <Key>File companions).
        S("Identity:Jwt:SigningKey", "required always", "JWT_SIGNING_KEY", "Identity__Jwt__SigningKey"),
        S("Identity:Jwt:SigningKeyFile", "alternative to env secret", "JWT_SIGNING_KEY_FILE", "Identity__Jwt__SigningKeyFile"),
        S("Identity:PlatformTotp:EncryptionKey", "required outside Development", "TOTP_ENCRYPTION_KEY", "Identity__PlatformTotp__EncryptionKey"),
        S("Identity:PlatformTotp:EncryptionKeyFile", "alternative to env secret", "TOTP_ENCRYPTION_KEY_FILE", "Identity__PlatformTotp__EncryptionKeyFile"),
        P("Identity:PlatformTotp:RequireMfa", "required true outside Development", "PLATFORM_REQUIRE_MFA", "Identity__PlatformTotp__RequireMfa"),
        P("Identity:CookieSession:RequireSecure", "required true outside Development", "", "Identity__CookieSession__RequireSecure"),
        P("Identity:Seed:Enabled", "seed ceremony only", "SEED_ENABLED", "Identity__Seed__Enabled"),
        P("Identity:Seed:AdminEmail", "seed ceremony only", "SEED_ADMIN_EMAIL", "Identity__Seed__AdminEmail"),
        P("Identity:Seed:AdminMobile", "seed ceremony only", "SEED_ADMIN_MOBILE", "Identity__Seed__AdminMobile"),
        S("Identity:Seed:AdminPassword", "seed ceremony only, blank after", "SEED_ADMIN_PASSWORD", "Identity__Seed__AdminPassword"),
        S("Identity:Seed:AdminPasswordFile", "alternative to env secret", "SEED_ADMIN_PASSWORD_FILE", "Identity__Seed__AdminPasswordFile"),
        S("Identity:Seed:MfaEnrollmentToken", "seed ceremony only, blank after", "SEED_MFA_ENROLLMENT_TOKEN", "Identity__Seed__MfaEnrollmentToken"),
        S("Identity:Seed:MfaEnrollmentTokenFile", "alternative to env secret", "SEED_MFA_ENROLLMENT_TOKEN_FILE", "Identity__Seed__MfaEnrollmentTokenFile"),
        P("Identity:Seed:AdminDisplayName", "seed ceremony only", "SEED_ADMIN_DISPLAY_NAME", "Identity__Seed__AdminDisplayName"),
        P("Identity:Seed:MustChangePassword", "seed ceremony only, default true", "SEED_MUST_CHANGE_PASSWORD", "Identity__Seed__MustChangePassword"),
        P("FeatureFlags:InternalTenantIds", "optional Preview tenants", "FEATURE_FLAGS_INTERNAL_TENANT_IDS", "FeatureFlags__InternalTenantIds__0"),
        P("Identity:Captcha:Mode", "optional", "CAPTCHA_MODE", "Identity__Captcha__Mode"),
        P("Identity:Captcha:Provider", "when captcha enabled", "CAPTCHA_PROVIDER", "Identity__Captcha__Provider"),
        P("Identity:Captcha:SiteKey", "when captcha enabled (public)", "CAPTCHA_SITE_KEY", "Identity__Captcha__SiteKey"),
        S("Identity:Captcha:SecretKey", "when captcha enabled", "CAPTCHA_SECRET_KEY", "Identity__Captcha__SecretKey"),
        S("Identity:Captcha:SecretKeyFile", "alternative to env secret", "CAPTCHA_SECRET_KEY_FILE", "Identity__Captcha__SecretKeyFile"),
        P("Identity:Captcha:ClientWidgetConfigured", "when captcha enabled", "CAPTCHA_CLIENT_WIDGET_CONFIGURED", "Identity__Captcha__ClientWidgetConfigured"),
        // Google sign-in (business accounts, central domain only):
        // client id public via runtime-config, secret crown-jewel.
        P("Identity:Google:Enabled", "optional, default off", "GOOGLE_SIGN_IN_ENABLED", "Identity__Google__Enabled"),
        P("Identity:Google:ClientId", "when Google sign-in enabled (public)", "GOOGLE_CLIENT_ID", "Identity__Google__ClientId"),
        S("Identity:Google:ClientSecret", "when Google sign-in enabled", "GOOGLE_CLIENT_SECRET", "Identity__Google__ClientSecret"),
        S("Identity:Google:ClientSecretFile", "alternative to env secret", "GOOGLE_CLIENT_SECRET_FILE", "Identity__Google__ClientSecretFile"),
        P("Identity:Google:RedirectUri", "when Google sign-in enabled", "GOOGLE_REDIRECT_URI", "Identity__Google__RedirectUri"),

        // Platform / host / proxy / CORS (public, security-critical).
        P("Platform:Host", "required outside Development", "PLATFORM_HOST", "Platform__Host"),
        P("Platform:Hosts", "optional extra platform hosts", "PLATFORM_HOSTS", "Platform__Hosts__0"),
        P("ForwardedHeaders:KnownProxies", "required outside Development", "", "ForwardedHeaders__KnownProxies__0"),
        P("Cors:AllowedOrigins", "optional same-origin", "", "Cors__AllowedOrigins__0"),
        P("PublicStorefront:BaseUrl", "required in production", "PUBLIC_STOREFRONT_BASE_URL", "PublicStorefront__BaseUrl"),
        // Stable table-QR derivation key (2027-01-02): secret; unset =
        // QR print/issue/replace fail closed 503, legacy validation
        // unaffected. Never rotate casually (see DEVELOPMENT_SETUP.md).
        S("Store:TableQr:DerivationKey", "for stable table QR print/issue/replace (32+ bytes)", "TABLE_QR_DERIVATION_KEY", "Store__TableQr__DerivationKey"),

        // Public runtime config served at GET /runtime-config.
        P("Map:TileUrl", "optional (OSM default in client)", "MAP_TILE_URL", "Map__TileUrl"),
        P("Map:TileAttribution", "optional", "MAP_TILE_ATTRIBUTION", "Map__TileAttribution"),
        P("Map:GeocodingUrl", "optional (Nominatim default in client)", "MAP_GEOCODING_URL", "Map__GeocodingUrl"),

        // Email: provider-conditional secrets fail fast at startup.
        P("Email:Provider", "required outside Development (Console is Development-only)", "EMAIL_PROVIDER", "Email__Provider"),
        P("Email:BaseUrl", "required always", "EMAIL_BASE_URL", "Email__BaseUrl"),
        P("Email:Smtp:Host", "when Provider=Smtp", "SMTP_HOST", "Email__Smtp__Host"),
        P("Email:Smtp:Port", "when Provider=Smtp", "SMTP_PORT", "Email__Smtp__Port"),
        P("Email:Smtp:Username", "when Provider=Smtp", "SMTP_USERNAME", "Email__Smtp__Username"),
        S("Email:Smtp:Password", "when Provider=Smtp", "SMTP_PASSWORD", "Email__Smtp__Password"),
        S("Email:Smtp:PasswordFile", "alternative to env secret", "SMTP_PASSWORD_FILE", "Email__Smtp__PasswordFile"),
        P("Email:Smtp:EnableSsl", "when Provider=Smtp", "SMTP_ENABLE_SSL", "Email__Smtp__EnableSsl"),
        P("Email:Smtp:FromEmail", "when Provider=Smtp", "SMTP_FROM_EMAIL", "Email__Smtp__FromEmail"),
        P("Email:Smtp:FromName", "when Provider=Smtp", "SMTP_FROM_NAME", "Email__Smtp__FromName"),
        S("Email:SendGrid:ApiKey", "when Provider=SendGrid", "SENDGRID_API_KEY", "Email__SendGrid__ApiKey"),
        S("Email:SendGrid:ApiKeyFile", "alternative to env secret", "SENDGRID_API_KEY_FILE", "Email__SendGrid__ApiKeyFile"),
        P("Email:SendGrid:FromEmail", "when Provider=SendGrid", "SENDGRID_FROM_EMAIL", "Email__SendGrid__FromEmail"),
        P("Email:SendGrid:FromName", "when Provider=SendGrid", "SENDGRID_FROM_NAME", "Email__SendGrid__FromName"),
        P("Email:Mailgun:Domain", "when Provider=Mailgun", "MAILGUN_DOMAIN", "Email__Mailgun__Domain"),
        S("Email:Mailgun:ApiKey", "when Provider=Mailgun", "MAILGUN_API_KEY", "Email__Mailgun__ApiKey"),
        S("Email:Mailgun:ApiKeyFile", "alternative to env secret", "MAILGUN_API_KEY_FILE", "Email__Mailgun__ApiKeyFile"),
        P("Email:Mailgun:FromEmail", "when Provider=Mailgun", "MAILGUN_FROM_EMAIL", "Email__Mailgun__FromEmail"),
        P("Email:Mailgun:FromName", "when Provider=Mailgun", "MAILGUN_FROM_NAME", "Email__Mailgun__FromName"),

        // Notifications / FCM: public web config + crown-jewel
        // service-account FILE (inline JSON removed).
        P("Notifications:Push:Enabled", "optional, default off", "FCM_PUSH_ENABLED", "Notifications__Push__Enabled"),
        P("Notifications:Push:ApiKey", "when push enabled (public)", "FIREBASE_API_KEY", "Notifications__Push__ApiKey"),
        P("Notifications:Push:AuthDomain", "when push enabled (public)", "FIREBASE_AUTH_DOMAIN", "Notifications__Push__AuthDomain"),
        P("Notifications:Push:ProjectId", "when push enabled (public)", "FIREBASE_PROJECT_ID", "Notifications__Push__ProjectId"),
        P("Notifications:Push:MessagingSenderId", "when push enabled (public)", "FIREBASE_MESSAGING_SENDER_ID", "Notifications__Push__MessagingSenderId"),
        P("Notifications:Push:AppId", "when push enabled (public)", "FIREBASE_APP_ID", "Notifications__Push__AppId"),
        P("Notifications:Push:VapidKey", "when push enabled (public)", "FIREBASE_VAPID_KEY", "Notifications__Push__VapidKey"),
        S("Notifications:Push:ServiceAccountPath", "when push enabled (path to secret file)", "FIREBASE_SERVICE_ACCOUNT_PATH", "Notifications__Push__ServiceAccountPath"),
        P("Notifications:Push:AppBaseUrl", "optional https origin", "FCM_APP_BASE_URL", "Notifications__Push__AppBaseUrl"),

        // Media / RLS / monitoring / logging.
        P("Media:StoragePath", "optional", "", "Media__StoragePath"),
        P("Media:MaxBytes", "optional", "MEDIA_MAX_BYTES", "Media__MaxBytes"),
        P("Media:TenantQuotaBytes", "optional", "MEDIA_TENANT_QUOTA_BYTES", "Media__TenantQuotaBytes"),
        P("Media:GlobalQuotaBytes", "optional, 0 = not configured", "MEDIA_GLOBAL_QUOTA_BYTES", "Media__GlobalQuotaBytes"),
        P("Access:Rls:Enabled", "owner activation act", "RLS_ENABLED", "Access__Rls__Enabled"),
        P("Access:Rls:RequireInProduction", "default true", "RLS_REQUIRE_IN_PRODUCTION", "Access__Rls__RequireInProduction"),
        P("Monitoring:IngestUrl", "optional pair with key", "MONITORING_INGEST_URL", "Monitoring__IngestUrl"),
        S("Monitoring:IngestKey", "optional pair with URL", "MONITORING_INGEST_KEY", "Monitoring__IngestKey"),
        S("Monitoring:IngestKeyFile", "alternative to env secret", "MONITORING_INGEST_KEY_FILE", "Monitoring__IngestKeyFile"),
        P("Monitoring:Environment", "optional", "MONITORING_ENVIRONMENT", "Monitoring__Environment"),
        P("Monitoring:Service", "optional", "MONITORING_SERVICE", "Monitoring__Service"),
        P("Logging:LogLevel:Default", "optional", "LOG_LEVEL", "Logging__LogLevel__Default"),
    };

    /// <summary>Secret keys that may be supplied from a mounted file via
    /// the companion "&lt;Key&gt;File" setting (crown jewels first).
    /// Every entry MUST have a forwarded "&lt;Key&gt;File" registry row
    /// above (compose + env example); check-config-parity.sh asserts
    /// this so no entry is code-only/unreachable (review P2-5).
    /// The FCM service account is already a file path and is excluded.</summary>
    public static readonly IReadOnlyList<string> SecretFileKeys = new[]
    {
        "ConnectionStrings:Default",
        "Identity:Jwt:SigningKey",
        "Identity:PlatformTotp:EncryptionKey",
        "Email:Smtp:Password",
        "Email:SendGrid:ApiKey",
        "Email:Mailgun:ApiKey",
        "Identity:Captcha:SecretKey",
        "Identity:Google:ClientSecret",
        "Monitoring:IngestKey",
        "Identity:Seed:AdminPassword",
        "Identity:Seed:MfaEnrollmentToken",
    };

    public static bool IsSecretKey(string key) =>
        Entries.Any(e => e.Class == ConfigClass.Secret
            && string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
}
