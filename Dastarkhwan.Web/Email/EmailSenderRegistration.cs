using CoreKit.Identity.Interfaces;
using Dastarkhwan.EmailTemplates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Email;

/// <summary>
/// Extension methods for registering the appropriate email sender based on environment and configuration.
/// </summary>
public static class EmailSenderRegistration
{
    /// <summary>
    /// Registers the email sender based on the configured provider and environment.
    /// Development: Console (logs tokens to output)
    /// Outside Development: explicit provider (Smtp, SendGrid, Mailgun)
    /// with its credentials present — provider-conditional fail-fast at
    /// startup (ValidateOnStart), never silent-until-first-send. Console
    /// is invalid outside Development.
    /// </summary>
    public static IServiceCollection AddEmailSender(this IServiceCollection services, bool isDevelopment)
    {
        services.AddEmailTemplates();
        services.AddOptions<EmailOptions>()
            .BindConfiguration(EmailOptions.SectionName)
            .Validate(o => EmailOptions.IsAcceptableBaseUrl(o.BaseUrl, isDevelopment),
                "Email:BaseUrl must be an absolute frontend origin: https outside "
                + "Development (plain http would mail verification/reset token links "
                + "over plaintext), http only for a Development loopback origin, and "
                + "never localhost outside Development (links would be dead on arrival).")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Provider), "Email:Provider must be configured.")
            .Validate(o => EmailOptions.ValidProviders.Contains(o.Provider, StringComparer.OrdinalIgnoreCase),
                $"Email:Provider must be one of: {string.Join(", ", EmailOptions.ValidProviders)}")
            .Validate(o => !IsPlaceholder(o), "Email configuration contains placeholder/example values.")
            .Validate(o => isDevelopment
                    || !string.Equals(o.Provider, "Console", StringComparison.OrdinalIgnoreCase),
                "Email:Provider=Console is Development-only; outside Development set Email:Provider to Smtp, SendGrid or Mailgun (operator EMAIL_PROVIDER).")
            .Validate(o => isDevelopment || ProviderCredentialsPresent(o),
                "Email provider credentials are incomplete for the selected Email:Provider: "
                + "Smtp needs Email:Smtp:Host/Username/Password/FromEmail, SendGrid needs "
                + "Email:SendGrid:ApiKey/FromEmail, Mailgun needs Email:Mailgun:Domain/ApiKey/FromEmail. "
                + "Supply them via the operator .env (SMTP_*/SENDGRID_*/MAILGUN_*) or secret files.")
            .ValidateOnStart();

        services.AddScoped<IIdentityEmailSender>(sp =>
        {
            var env = sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>();
            var options = sp.GetRequiredService<IOptions<EmailOptions>>().Value;
            var loggerFactory = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();

            return (env.IsDevelopment(), options.Provider.ToLowerInvariant()) switch
            {
                // Development: an explicit Smtp provider is the local Mailpit
                // sink (127.0.0.1:1025, no auth, no TLS) so real emails can be
                // inspected in the Mailpit web inbox. Anything else keeps the
                // Console sender (logs tokens for easy testing) as the default.
                (true, "smtp") => CreateDevelopmentSmtpSender(sp),
                (true, _) => new ConsoleEmailSender(
                    loggerFactory.CreateLogger<ConsoleEmailSender>(),
                    sp.GetRequiredService<DevEmailInbox>(),
                    sp.GetRequiredService<IOptions<EmailOptions>>()),

                // Production: require explicit provider configuration
                (false, "smtp") => CreateSmtpSender(sp),
                (false, "sendgrid") => CreateSendGridSender(sp),
                (false, "mailgun") => CreateMailgunSender(sp),

                // Outside Development with Console/invalid provider:
                // ValidateOnStart already refused; this is defence in depth.
                (false, _) => throw new InvalidOperationException(
                    $"Outside Development Email:Provider must be 'Smtp', 'SendGrid', or 'Mailgun' " +
                    $"(Console is Development-only). Current value: '{options.Provider}'")
            };
        });

        return services;
    }

    /// <summary>
    /// Development-only SMTP transport for the local Mailpit sink.
    /// Unlike production SMTP it needs no credentials: Mailpit accepts
    /// unauthenticated mail on loopback. Reachable only from the
    /// Development branch above, so production credential requirements
    /// (<see cref="CreateSmtpSender"/>) are unchanged.
    /// </summary>
    private static IIdentityEmailSender CreateDevelopmentSmtpSender(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<EmailOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.Smtp.Host) ||
            string.IsNullOrWhiteSpace(options.Smtp.FromEmail))
        {
            throw new InvalidOperationException(
                "Email:Smtp in Development requires Host and FromEmail (the local Mailpit sink needs no credentials).");
        }
        return ActivatorUtilities.CreateInstance<SmtpEmailSender>(sp);
    }

    private static IIdentityEmailSender CreateSmtpSender(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<EmailOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.Smtp.Host) ||
            string.IsNullOrWhiteSpace(options.Smtp.FromEmail) ||
            string.IsNullOrWhiteSpace(options.Smtp.Username) ||
            string.IsNullOrWhiteSpace(options.Smtp.Password))
        {
            throw new InvalidOperationException(
                "Email:Smtp requires Host, FromEmail, Username, and Password to be configured.");
        }
        return ActivatorUtilities.CreateInstance<SmtpEmailSender>(sp);
    }

    private static IIdentityEmailSender CreateSendGridSender(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<EmailOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.SendGrid.ApiKey) ||
            string.IsNullOrWhiteSpace(options.SendGrid.FromEmail))
        {
            throw new InvalidOperationException(
                "Email:SendGrid requires ApiKey and FromEmail to be configured.");
        }
        // Use IHttpClientFactory instead of raw HttpClient to avoid socket exhaustion.
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var httpClient = factory.CreateClient(nameof(SendGridEmailSender));
        return new SendGridEmailSender(
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SendGridEmailSender>>(),
            sp.GetRequiredService<IOptions<EmailOptions>>(),
            httpClient,
            sp.GetRequiredService<IEmailTemplateRenderer>());
    }

    private static IIdentityEmailSender CreateMailgunSender(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<EmailOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.Mailgun.Domain) ||
            string.IsNullOrWhiteSpace(options.Mailgun.ApiKey) ||
            string.IsNullOrWhiteSpace(options.Mailgun.FromEmail))
        {
            throw new InvalidOperationException(
                "Email:Mailgun requires Domain, ApiKey, and FromEmail to be configured.");
        }
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var httpClient = factory.CreateClient(nameof(MailgunEmailSender));
        return new MailgunEmailSender(
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MailgunEmailSender>>(),
            sp.GetRequiredService<IOptions<EmailOptions>>(),
            httpClient,
            sp.GetRequiredService<IEmailTemplateRenderer>());
    }

    /// <summary>Provider-conditional requiredness: the selected
    /// provider's credentials must be present and non-placeholder.
    /// Unselected providers may stay empty (compose no longer forces
    /// SMTP values for API providers).</summary>
    internal static bool ProviderCredentialsPresent(EmailOptions o) =>
        (o.Provider?.Trim().ToLowerInvariant()) switch
        {
            "smtp" => Present(o.Smtp.Host) && Present(o.Smtp.Username)
                      && Present(o.Smtp.Password) && Present(o.Smtp.FromEmail)
                      && o.Smtp.Port is > 0 and <= 65535,
            "sendgrid" => Present(o.SendGrid.ApiKey) && Present(o.SendGrid.FromEmail),
            "mailgun" => Present(o.Mailgun.Domain) && Present(o.Mailgun.ApiKey)
                         && Present(o.Mailgun.FromEmail),
            _ => false,
        };

    private static bool Present(string? v) =>
        !string.IsNullOrWhiteSpace(v) && !IsPlaceholderValue(v);

    private static bool IsPlaceholder(EmailOptions o)
    {
        var provider = o.Provider?.ToLowerInvariant() ?? string.Empty;
        return IsPlaceholderValue(o.BaseUrl) || (provider switch
        {
            "smtp" => IsPlaceholderValue(o.Smtp.Host) || IsPlaceholderValue(o.Smtp.FromEmail) ||
                      IsPlaceholderValue(o.Smtp.Username) || IsPlaceholderValue(o.Smtp.Password),
            "sendgrid" => IsPlaceholderValue(o.SendGrid.ApiKey) || IsPlaceholderValue(o.SendGrid.FromEmail),
            "mailgun" => IsPlaceholderValue(o.Mailgun.ApiKey) || IsPlaceholderValue(o.Mailgun.FromEmail) || IsPlaceholderValue(o.Mailgun.Domain),
            _ => false
        });
    }

    private static bool IsPlaceholderValue(string? v)
    {
        if (string.IsNullOrWhiteSpace(v))
            return false;

        var trimmed = v.Trim();
        return trimmed.StartsWith("${", StringComparison.Ordinal)
            || trimmed.StartsWith("%(", StringComparison.Ordinal)
            || trimmed.StartsWith("%{", StringComparison.Ordinal)
            || trimmed.Contains("your-", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("example", StringComparison.OrdinalIgnoreCase);
    }
}
