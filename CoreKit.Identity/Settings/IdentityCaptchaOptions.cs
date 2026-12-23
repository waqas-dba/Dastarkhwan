namespace CoreKit.Identity.Settings;

public enum CaptchaMode
{
    /// <summary>Never ask for a captcha (default).</summary>
    Off = 0,
    /// <summary>Ask only after repeated failures for an e-mail / from an IP, or when a risk signal fires.</summary>
    OnSuspicious = 1,
    /// <summary>Ask on every login.</summary>
    Always = 2
}

public sealed class IdentityCaptchaOptions
{
    public const string SectionName = "Identity:Captcha";

    public CaptchaMode Mode { get; set; } = CaptchaMode.Off;

    /// <summary>siteverify endpoint (Turnstile by default; hCaptcha / reCAPTCHA use the same protocol).</summary>
    public string VerifyUrl { get; set; } = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    public string SecretKey { get; set; } = string.Empty;

    /// <summary>
    /// Which siteverify provider the client widget must render (B4):
    /// "turnstile" (default, matching the default VerifyUrl), "hcaptcha"
    /// or "recaptcha" — all three share the secret+response siteverify
    /// protocol HttpCaptchaVerifier speaks, so the seam stays
    /// provider-agnostic and no provider is baked in. The value is
    /// public-safe and is exposed to the client via the captcha-config
    /// endpoint; choosing/changing provider remains an operator decision.
    /// </summary>
    public string Provider { get; set; } = "turnstile";

    /// <summary>
    /// The provider's PUBLIC site key the client widget renders with
    /// (B4). Public-safe by design (it ships in page markup); the
    /// matching SecretKey never leaves the server. Required when Mode
    /// is not Off — without it the widget cannot render and the
    /// challenge would be unanswerable — and exposed via the
    /// captcha-config endpoint only while captcha is enabled.
    /// </summary>
    public string SiteKey { get; set; } = string.Empty;

    /// <summary>
    /// Operator acknowledgement that the deployed client renders the
    /// captcha widget and sends CaptchaToken on login (D-146A). The
    /// widget ships in the frontend and renders from the captcha-config
    /// endpoint, but an older cached client would still lock every user
    /// out with auth.captcha_required and no way to answer it. Startup
    /// validation therefore refuses Mode != Off unless this is explicitly
    /// true alongside the secret key — flipping captcha on stays a
    /// deliberate two-sided change (widget + site key in the client,
    /// secret + this flag on the server), never a config-only accident.
    /// A config failure refuses startup; it never silently means Off.
    /// </summary>
    public bool ClientWidgetConfigured { get; set; }

    /// <summary>Failed logins for one e-mail inside the window before a challenge is required.</summary>
    public int EmailFailureThreshold { get; set; } = 3;

    /// <summary>Failed logins from one IP inside the window before a challenge is required.</summary>
    public int IpFailureThreshold { get; set; } = 10;

    public int WindowMinutes { get; set; } = 15;

    public int VerifyTimeoutSeconds { get; set; } = 5;
}
