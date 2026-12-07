namespace Dastarkhwan.EmailTemplates;

/// <summary>Values rendered into the account email-verification message.</summary>
public sealed record EmailVerificationTemplateModel(
    string DisplayName,
    string VerificationUrl,
    DateTime ExpiresAtUtc);

/// <summary>Values rendered into the password-reset message.</summary>
public sealed record PasswordResetTemplateModel(
    string DisplayName,
    string ResetUrl,
    DateTime ExpiresAtUtc);

/// <summary>Renders the server-owned transactional email views as HTML.</summary>
public interface IEmailTemplateRenderer
{
    /// <summary>Renders an email asking the account owner to verify their address.</summary>
    Task<string> RenderVerificationAsync(
        EmailVerificationTemplateModel model,
        CancellationToken cancellationToken = default);

    /// <summary>Renders an email containing a password-reset link.</summary>
    Task<string> RenderPasswordResetAsync(
        PasswordResetTemplateModel model,
        CancellationToken cancellationToken = default);
}
