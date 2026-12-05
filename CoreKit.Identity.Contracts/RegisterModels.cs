namespace CoreKit.Identity.Models;

public sealed class RegisterRequest
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Mobile { get; set; } = string.Empty;
}

public sealed class RegistrationAcceptedResponse
{
    public string Message { get; set; } =
        "If the details are valid, a verification email is on its way. Open the link in it, then sign in.";
}
