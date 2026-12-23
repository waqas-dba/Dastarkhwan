namespace Dastarkhwan.Web.Email;

/// <summary>
    /// Configuration options for email sending in different environments.
    /// </summary>
    public sealed class EmailOptions
    {
        public const string SectionName = "Email";

        /// <summary>
        /// Email provider: "Console" (Development only), "Smtp", "SendGrid", "Mailgun".
        /// </summary>
        public string Provider { get; set; } = "Console";

        /// <summary>
        /// Base URL for verification/reset links — the FRONTEND origin
        /// (the /verify-email and /reset-password pages are SPA routes),
        /// never the API origin. The default is the Vite dev origin so a
        /// Development run without appsettings.Development.json still
        /// prints working links; outside Development startup validation
        /// refuses a localhost/relative value (see
        /// <see cref="IsAcceptableBaseUrl"/>) instead of mailing dead
        /// links that silently strand unconfirmed accounts.
        /// </summary>
        public string BaseUrl { get; set; } = "http://localhost:5173";

        /// <summary>
        /// True only for an absolute URL with no userinfo, query or
        /// fragment, under the scheme/host rules that keep token links
        /// off plaintext and off dead origins (final auth review
        /// 2026-12-23, M1):
        /// - https is required outside Development — a plain-http
        ///   public host would mail verification/reset tokens over
        ///   plaintext if an operator misconfigured it;
        /// - http is Development-loopback only (the Vite dev origin);
        /// - outside Development the host must also not be loopback
        ///   (a copied dev value would mail links nobody can open
        ///   while every other startup check passes).
        /// </summary>
        public static bool IsAcceptableBaseUrl(string? value, bool isDevelopment)
        {
            if (string.IsNullOrWhiteSpace(value)
                || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
                return false;
            var isLoopback = uri.IsLoopback
                || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
            if (uri.Scheme == "http")
                return isDevelopment && isLoopback;
            return isDevelopment || !isLoopback;
        }

        /// <summary>
        /// SMTP settings (used when Provider = "Smtp").
        /// </summary>
        public SmtpOptions Smtp { get; set; } = new();

        /// <summary>
        /// SendGrid settings (used when Provider = "SendGrid").
        /// </summary>
        public SendGridOptions SendGrid { get; set; } = new();

        /// <summary>
        /// Mailgun settings (used when Provider = "Mailgun").
        /// </summary>
        public MailgunOptions Mailgun { get; set; } = new();

        /// <summary>Valid email provider values.</summary>
        public static readonly string[] ValidProviders = { "Console", "Smtp", "SendGrid", "Mailgun" };
    }

/// <summary>SMTP configuration for production email sending.</summary>
public sealed class SmtpOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool EnableSsl { get; set; } = true;
    public string FromEmail { get; set; } = "noreply@example.com";
    public string FromName { get; set; } = "Dastarkhwan";
}

/// <summary>SendGrid configuration for API email sending.</summary>
public sealed class SendGridOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string FromEmail { get; set; } = "noreply@example.com";
    public string FromName { get; set; } = "Dastarkhwan";
}

/// <summary>Mailgun configuration for API email sending.</summary>
public sealed class MailgunOptions
{
    public string Domain { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string FromEmail { get; set; } = "noreply@example.com";
    public string FromName { get; set; } = "Dastarkhwan";
}