using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Dastarkhwan.Web.Configuration;

/// <summary>
/// C-2/C-3 (auth audit 2026-12-22): operator diagnosability for the
/// born-dark Google sign-in gates, plus a startup guard against the
/// visible-but-broken enablement order.
///
/// The button appears only when EVERY gate passes — config complete,
/// flag identity.google_sign_in Released/default-on, request on the
/// RedirectUri host — and hides silently otherwise (correct for end
/// users). The startup log therefore names each gate's state so the
/// operator can tell WHICH gate is closed without reading code.
/// States and the redirect HOST only: never the client id, never the
/// secret, never any config value beyond the host the button is
/// bound to.
///
/// C-3 guard: config enabled while the external-login tables are
/// missing (migration 20261221133219_GoogleSignIn not applied, or
/// tables dropped / grants missing) would show a button whose
/// /start fails with a generic 500. Consistent with the existing
/// posture (non-Development refuses pending migrations; Development
/// auto-applies them), startup refuses plainly naming the migration
/// instead. Disabled config never touches the tables.
/// </summary>
public static class GoogleStartupGuard
{
    /// <summary>The Identity migration that creates the Google tables.</summary>
    public const string GoogleMigrationId = "20261221133219_GoogleSignIn";

    /// <summary>
    /// One startup log line naming the Google gates. <paramref name="flagState"/>
    /// is "enabled", "disabled", "unavailable" (evaluator threw / not
    /// registered) or "not-evaluated".
    /// </summary>
    public static string GateSummary(IConfiguration configuration, string flagState)
    {
        var configEnabled = configuration.GetValue<bool>("Identity:Google:Enabled");
        var redirectHost = "none";
        var redirectUri = configuration["Identity:Google:RedirectUri"];
        if (!string.IsNullOrWhiteSpace(redirectUri)
            && Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out var uri))
            redirectHost = uri.Host;
        return "Google sign-in gates: "
            + $"config={(configEnabled ? "enabled" : "disabled")}, "
            + $"flag identity.google_sign_in={flagState}, "
            + $"redirectHost={redirectHost}. "
            + "The button shows only when config AND flag pass on the redirect host; "
            + "Preview rollout cannot enable sign-in (no tenant before authentication).";
    }

    /// <summary>
    /// When Google config is enabled, prove both external-login tables
    /// are reachable; otherwise refuse startup naming the migration.
    /// A table-existence probe only — row visibility under RLS does
    /// not matter here, a missing table / missing grant throws.
    /// </summary>
    public static async Task EnsureTablesPresentAsync(
        IdentityDbContext db, bool googleConfigEnabled, CancellationToken ct = default)
    {
        if (!googleConfigEnabled)
            return;
        try
        {
            await db.ExternalLogins.AsNoTracking().AnyAsync(ct);
            await db.PendingExternalRegistrations.AsNoTracking().AnyAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Identity:Google:Enabled is true but the Google sign-in tables "
                + "(identity.Identity_ExternalLogins, identity.Identity_PendingExternalRegistrations) "
                + $"are not reachable. Apply Identity migration {GoogleMigrationId} "
                + "(and re-run create-app-role.sql for its grants) before enabling Google sign-in, "
                + "or set Identity:Google:Enabled=false. "
                + $"Probe failure: {ex.GetType().Name}.");
        }
    }
}
