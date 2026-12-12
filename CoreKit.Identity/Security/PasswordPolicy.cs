
namespace CoreKit.Identity.Security;

/// <summary>
/// One place that decides what an acceptable password is. Length matters more than special-character
/// rules (this is also what NIST recommends), so the policy is length plus a few obvious checks.
/// </summary>
public static class PasswordPolicy
{
    public const int MinLength = 10;

    // Long enough for any passphrase, short enough that hashing it cannot be abused to slow the server.
    public const int MaxLength = 256;

    private static readonly HashSet<string> CommonPasswords = new(StringComparer.Ordinal)
    {
        "password123", "password1234", "password12345", "1234567890", "12345678901",
        "123456789012", "qwerty12345", "qwertyuiop", "letmein123", "welcome123",
        "admin12345", "administrator", "iloveyou123", "football123", "baseball123",
        "sunshine123", "princess123", "dragon1234", "monkey1234", "shadow1234",
        "master1234", "superman123", "batman1234", "login12345", "passw0rd123",
        "p@ssw0rd123", "changeme123", "secret1234", "pakistan123", "karachi123",
        "lahore1234", "islamabad1", "dastarkhwan", "restaurant1", "business123",
        "computer123", "internet123", "samsung123", "iphone1234", "mobile1234",
        "cricket123", "allah12345", "muhammad123", "ahmed12345", "ali1234567",
        "qwerty123456", "1q2w3e4r5t", "qazwsx1234", "zxcvbnm123", "abcd123456",
        "aa12345678", "abc1234567", "1231231234", "1111111111", "0000000000",
        "9876543210", "0123456789", "0987654321", "password1!", "Password123",
        "P@ssword123", "starwars123", "pokemon123", "naruto1234", "lol1234567",
    };

    /// <summary>Returns a message for the user, or null when the password is acceptable.</summary>
    public static string? Validate(string? password, string? email = null)
    {
        if (string.IsNullOrEmpty(password))
            return "A password is required.";

        if (password.Length < MinLength)
            return $"The password must be at least {MinLength} characters long.";

        if (password.Length > MaxLength)
            return $"The password must be at most {MaxLength} characters long.";

        if (email is not null && string.Equals(password.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
            return "The password must not be the same as the email address.";

        // Audit A-19: offline common/breached-password denylist (no network
        // call, no dependency). Long-but-predictable passwords are the
        // credential-stuffing staple; length alone does not stop them.
        if (CommonPasswords.Contains(password.Trim().ToLowerInvariant()))
            return "That password is too common. Choose a less predictable password.";

        return null;
    }
}