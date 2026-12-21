using CoreKit.Notifications.Contracts;

namespace CoreKit.Notifications.Push;

/// <summary>
/// Provider configuration, bound from "Notifications:Push".
/// Default OFF: until the owner creates the Firebase project and
/// sets these values (service-account credential as a VPS secret,
/// never in git), the provider stays config-gated off, status
/// answers configured=false with firebase=null, and no real delivery
/// is claimed anywhere. The public web config (ApiKey etc. + VAPID
/// public key) is public by design and is served to authenticated
/// clients through push status; the service-account credential is
/// the crown jewel and never leaves the server.
/// </summary>
public sealed class PushOptions
{
    public const string SectionName = "Notifications:Push";

    /// <summary>Bootstrap switch. False (default) = provider off:
    /// the worker does not scan or send, test answers
    /// suppressed/not_configured, registration still works.</summary>
    public bool Enabled { get; set; }

    // Public Firebase web config (served to clients when complete).
    public string? ApiKey { get; set; }
    public string? AuthDomain { get; set; }
    public string? ProjectId { get; set; }
    public string? MessagingSenderId { get; set; }
    public string? AppId { get; set; }
    public string? VapidKey { get; set; }

    /// <summary>Path to the service-account JSON on the VPS secret
    /// store. Preferred over inline JSON.</summary>
    public string? ServiceAccountPath { get; set; }

    /// <summary>Inline service-account JSON (environment secret).
    /// Used only when no path is set.</summary>
    public string? ServiceAccountJson { get; set; }

    /// <summary>Public app origin (https://…) used to compose the
    /// absolute FCM webpush link. When unset the link is omitted and
    /// the service worker navigates from the data path instead.</summary>
    public string? AppBaseUrl { get; set; }

    public bool HasPublicConfig =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(AuthDomain)
        && !string.IsNullOrWhiteSpace(ProjectId)
        && !string.IsNullOrWhiteSpace(MessagingSenderId)
        && !string.IsNullOrWhiteSpace(AppId)
        && !string.IsNullOrWhiteSpace(VapidKey);

    public bool HasSenderCredential =>
        !string.IsNullOrWhiteSpace(ProjectId)
        && (!string.IsNullOrWhiteSpace(ServiceAccountPath)
            || !string.IsNullOrWhiteSpace(ServiceAccountJson));

    /// <summary>The one "configured" verdict status and eligibility
    /// share: bootstrap on AND public config AND sender credential.
    /// Anything less is honestly not configured.</summary>
    public bool IsConfigured => Enabled && HasPublicConfig && HasSenderCredential;

    public FirebaseWebConfigDto? PublicConfig => HasPublicConfig
        ? new FirebaseWebConfigDto(ApiKey!, AuthDomain!, ProjectId!,
            MessagingSenderId!, AppId!, VapidKey!)
        : null;
}
