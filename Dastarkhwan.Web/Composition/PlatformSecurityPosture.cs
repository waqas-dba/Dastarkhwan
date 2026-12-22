namespace Dastarkhwan.Web.Composition;

/// <summary>
/// AUTH-PL-03 startup guard: outside Development the platform security
/// posture is fail-closed — Identity:PlatformTotp:RequireMfa must be true
/// and Identity:CookieSession:RequireSecure must be true — unless the
/// owner has explicitly acknowledged the weaker posture in configuration
/// (Identity:PlatformSecurity:OwnerAcknowledgedInsecurePosture=true),
/// mirroring the ClientWidgetConfigured / RLS RequireInProduction
/// acknowledgement pattern. A silent config drift (an env var flipping
/// RequireMfa off in production) must stop startup, not quietly downgrade
/// platform sign-in to password-only with non-Secure refresh cookies.
///
/// REV-C-04: the acknowledgement is a single flag covering every
/// shortfall at once — deliberately TEMPORARY (per-shortfall
/// acknowledgement keys are the follow-up if a deployment ever needs to
/// weaken one leg only). Until then, ack=true always logs a loud WARNING
/// at startup, even when the posture is currently strong, so a leftover
/// acknowledgement can never sit silently in configuration waiting to
/// legitimise a future drift.
/// REV-C-06: seeding enabled with Identity:Seed:MustChangePassword=false
/// outside Development is a shortfall too — the bootstrap password must
/// be rotated on first use.
/// B-5 (auth audit 2026-12-22): Identity:CookieSession:CrossSite=true
/// outside Development is a shortfall too — it downgrades both refresh
/// cookies to SameSite=None (split-origin dev shape); copied into
/// production it must need the same explicit owner acknowledgement.
/// </summary>
public static class PlatformSecurityPosture
{
    public const string AcknowledgementKey =
        "Identity:PlatformSecurity:OwnerAcknowledgedInsecurePosture";

    /// <summary>
    /// Validates the posture and returns human-readable posture lines for
    /// the startup log. Throws <see cref="InvalidOperationException"/>
    /// outside Development when a requirement is unmet and unacknowledged.
    /// </summary>
    public static IReadOnlyList<string> Validate(
        bool isDevelopment,
        bool requireMfa,
        bool requireSecureCookie,
        bool ownerAcknowledgedInsecurePosture,
        bool seedEnabled = false,
        bool seedMustChangePassword = true,
        bool crossSiteCookie = false)
    {
        var lines = new List<string>
        {
            $"Platform security posture: RequireMfa={requireMfa}, "
            + $"CookieRequireSecure={requireSecureCookie}, "
            + $"OwnerAcknowledgedInsecurePosture={ownerAcknowledgedInsecurePosture}, "
            + $"SeedEnabled={seedEnabled}, SeedMustChangePassword={seedMustChangePassword}, "
            + $"CookieCrossSite={crossSiteCookie}, "
            + $"Development={isDevelopment}.",
        };

        var shortfalls = new List<string>();
        if (!requireMfa)
            shortfalls.Add("Identity:PlatformTotp:RequireMfa is false");
        if (!requireSecureCookie)
            shortfalls.Add("Identity:CookieSession:RequireSecure is false");
        if (seedEnabled && !seedMustChangePassword)
            shortfalls.Add("Identity:Seed:MustChangePassword is false while Identity:Seed:Enabled is true");
        if (crossSiteCookie)
            shortfalls.Add("Identity:CookieSession:CrossSite is true (refresh cookies are SameSite=None)");

        // REV-C-04: ack=true is ALWAYS loud, strong posture included.
        if (ownerAcknowledgedInsecurePosture && (shortfalls.Count == 0 || isDevelopment))
        {
            lines.Add(
                "WARNING: "
                + AcknowledgementKey
                + "=true is set"
                + (shortfalls.Count == 0
                    ? " although the platform security posture is currently strong. "
                      + "Remove the acknowledgement so a future config drift cannot silently "
                      + "inherit it."
                    : " (Development: posture shortfalls are not enforced here, but this "
                      + "acknowledgement would legitimise them outside Development: "
                      + string.Join("; ", shortfalls) + ")."));
            return lines;
        }

        if (shortfalls.Count == 0 || isDevelopment)
            return lines;

        if (!ownerAcknowledgedInsecurePosture)
        {
            throw new InvalidOperationException(
                "Refusing to start outside Development with a weakened platform security posture: "
                + string.Join("; ", shortfalls)
                + ". Set Identity:PlatformTotp:RequireMfa=true, "
                + "Identity:CookieSession:RequireSecure=true, "
                + "Identity:CookieSession:CrossSite=false and "
                + "Identity:Seed:MustChangePassword=true (or disable seeding), "
                + "or — only by explicit owner decision — "
                + $"set {AcknowledgementKey}=true to acknowledge the weaker posture.");
        }

        lines.Add(
            "WARNING: starting outside Development with a weakened platform security posture ("
            + string.Join("; ", shortfalls)
            + $") under explicit owner acknowledgement ({AcknowledgementKey}=true). "
            + "NOTE: this single acknowledgement covers ALL shortfalls listed above "
            + "(temporary, REV-C-04) — remove it as soon as the posture is restored.");
        return lines;
    }
}
