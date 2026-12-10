using CoreKit.Identity.Interfaces;
using Dastarkhwan.EmailTemplates;

namespace Dastarkhwan.Web.Email;

internal static class EmailTemplateModelFactory
{
    public static EmailVerificationTemplateModel ForVerification(string baseUrl, EmailVerificationMessage message)
        => new(message.DisplayName ?? message.Email,
            $"{baseUrl.TrimEnd('/')}/verify-email?token={Uri.EscapeDataString(message.Token)}", message.ExpiresAt);

    public static PasswordResetTemplateModel ForPasswordReset(string baseUrl, PasswordResetMessage message)
        => new(message.DisplayName ?? message.Email,
            $"{baseUrl.TrimEnd('/')}/reset-password?token={Uri.EscapeDataString(message.Token)}"
                + (message.ReturnTo == "platform" ? "&return=platform" : string.Empty), message.ExpiresAt);
}
