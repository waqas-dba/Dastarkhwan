using System.Security.Cryptography;
using System.Text.Json;

namespace CoreKit.Notifications.Push;

/// <summary>
/// FCM fail-fast validation (centralized configuration program):
/// Enabled=false is cleanly off (any partial values are inert).
/// Enabled=true must be FULLY configured or startup refuses naming
/// the missing/invalid keys — public web config complete and not
/// placeholder-shaped, AppBaseUrl https when set, and the
/// service-account FILE readable, parseable, typed service_account
/// with a parseable PEM private_key, whose project_id matches
/// Notifications:Push:ProjectId and whose token_uri is pinned to
/// Google's OAuth endpoint (a swapped token_uri would send the signed
/// JWT to an attacker endpoint). Error text names keys only, never
/// credential contents.
/// </summary>
public static class PushOptionsValidator
{
    public const string PinnedTokenUri = "https://oauth2.googleapis.com/token";

    /// <returns>Null when valid; otherwise the failure message.</returns>
    public static string? Validate(PushOptions o)
    {
        if (!o.Enabled)
            return null;

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Notifications:Push:ApiKey");
        if (string.IsNullOrWhiteSpace(o.AuthDomain)) missing.Add("Notifications:Push:AuthDomain");
        if (string.IsNullOrWhiteSpace(o.ProjectId)) missing.Add("Notifications:Push:ProjectId");
        if (string.IsNullOrWhiteSpace(o.MessagingSenderId)) missing.Add("Notifications:Push:MessagingSenderId");
        if (string.IsNullOrWhiteSpace(o.AppId)) missing.Add("Notifications:Push:AppId");
        if (string.IsNullOrWhiteSpace(o.VapidKey)) missing.Add("Notifications:Push:VapidKey");
        if (string.IsNullOrWhiteSpace(o.ServiceAccountPath)) missing.Add("Notifications:Push:ServiceAccountPath");
        if (missing.Count > 0)
            return "Notifications:Push:Enabled is true but push is not fully configured; missing: "
                + string.Join(", ", missing)
                + ". Supply the Firebase public config and the service-account file path "
                + "(operator FIREBASE_* / FIREBASE_SERVICE_ACCOUNT_PATH), or set FCM_PUSH_ENABLED=false.";

        // Public values are presence-checked by the registry's
        // placeholder rejection only for Secret keys, so a copied
        // example/placeholder public config would otherwise report
        // "configured" and fail in the browser (review P3-2).
        var placeholders = new[]
            {
                ("Notifications:Push:ApiKey", o.ApiKey),
                ("Notifications:Push:AuthDomain", o.AuthDomain),
                ("Notifications:Push:ProjectId", o.ProjectId),
                ("Notifications:Push:MessagingSenderId", o.MessagingSenderId),
                ("Notifications:Push:AppId", o.AppId),
                ("Notifications:Push:VapidKey", o.VapidKey),
            }
            .Where(p => IsPlaceholderShaped(p.Item2!))
            .Select(p => p.Item1)
            .ToArray();
        if (placeholders.Length > 0)
            return "Notifications:Push public config contains placeholder values for: "
                + string.Join(", ", placeholders)
                + ". Supply the real Firebase web config values.";

        if (!string.IsNullOrWhiteSpace(o.AppBaseUrl)
            && (!Uri.TryCreate(o.AppBaseUrl.Trim(), UriKind.Absolute, out var appUri)
                || appUri.Scheme != Uri.UriSchemeHttps))
            return "Notifications:Push:AppBaseUrl must be an absolute https URL when set.";

        string json;
        try
        {
            json = File.ReadAllText(o.ServiceAccountPath!.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Notifications:Push:ServiceAccountPath points at a service-account file that cannot be read. "
                + "Mount it read-only for the container user (see docs/deployment/DEPLOYMENT.md).";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "The FCM service-account file is not a JSON object.";
            // type must be present AND service_account: an absent type
            // (e.g. a web-config or OAuth-client JSON dropped in the
            // secrets dir) previously passed (review P3-2).
            if (Get(root, "type") != "service_account")
                return "The FCM service-account file is not a service_account credential.";
            var projectId = Get(root, "project_id");
            if (string.IsNullOrWhiteSpace(projectId))
                return "The FCM service-account file has no project_id.";
            if (!string.Equals(projectId, o.ProjectId!.Trim(), StringComparison.Ordinal))
                return "The FCM service-account file project_id does not match Notifications:Push:ProjectId. "
                    + "Use the service account from the same Firebase project as the public web config.";
            if (string.IsNullOrWhiteSpace(Get(root, "client_email"))
                || string.IsNullOrWhiteSpace(Get(root, "private_key")))
                return "The FCM service-account file is missing client_email/private_key.";
            // Parse the PEM at startup: a garbage/truncated key must
            // refuse here, not report configured until first mint
            // (review P3-2). Contents never enter the error text.
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(Get(root, "private_key")!);
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                // ImportFromPem throws ArgumentException for
                // non-PEM/garbage input, CryptographicException for
                // well-formed PEM with a bad key.
                return "The FCM service-account file private_key is not a parseable PEM private key.";
            }
            var tokenUri = Get(root, "token_uri");
            if (!string.IsNullOrWhiteSpace(tokenUri)
                && !string.Equals(tokenUri.Trim(), PinnedTokenUri, StringComparison.OrdinalIgnoreCase))
                return "The FCM service-account file token_uri is not the pinned Google OAuth endpoint "
                    + $"({PinnedTokenUri}); refusing to mint tokens against an unpinned endpoint.";
        }
        catch (JsonException)
        {
            return "The FCM service-account file is not parseable JSON.";
        }
        return null;
    }

    private static bool IsPlaceholderShaped(string value)
    {
        var v = value.Trim();
        return v.Contains("${", StringComparison.Ordinal)
            || v.Contains("your-", StringComparison.OrdinalIgnoreCase)
            || v.Contains("example", StringComparison.OrdinalIgnoreCase)
            || v.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || v.Contains("changeme", StringComparison.OrdinalIgnoreCase)
            || v.Contains("change-me", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Get(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
