using CoreKit.Notifications.Contracts;

namespace CoreKit.Notifications.Domain;

/// <summary>
/// The closed push-kind catalogue: which real events may buzz a
/// phone, who may receive them, and how long the buzz stays true.
/// Every kind names a real inbox kind or a real transition; kinds
/// not listed here never fan out (the scan cursor still advances
/// past them). Phase-2 kinds (OrderReady, OrderRejected,
/// RiderAssigned, PaymentApproved, PlanActive) are deliberately
/// absent until their prerequisites land (actor snapshot, raise
/// hardening) — the inbox still records them.
///
/// Recipient rule shapes:
/// - AnyPermissions: holding ANY listed permission (tenant-wide, or
///   in the event's exact branch for branch-allowable permissions).
/// - AllPermissions: holding ALL listed permissions under the same
///   branch rule (CodFailed: orders.view AND payments.confirm —
///   stock Waiter holds both and does buzz; Kitchen holds only
///   orders.view and does not).
/// - SubjectOnly: the account holder's own devices (security).
/// </summary>
public sealed record PushKindDefinition(
    string Source,
    string Kind,
    string Category,
    string Scope,
    IReadOnlyList<string> AnyPermissions,
    IReadOnlyList<string> AllPermissions,
    bool SubjectOnly,
    TimeSpan Ttl,
    string Urgency,
    string Title,
    string DeepLinkPath);

public static class PushKindCatalog
{
    public const string SourceOrders = "orders";
    public const string SourceSubscription = "subscription";
    public const string SourceSecurity = "security";
    public const string SourcePlatform = "platform";
    public const string SourceNotifications = "notifications";

    public const string TestKind = "Test";

    private static readonly string[] None = Array.Empty<string>();

    public static IReadOnlyList<PushKindDefinition> All { get; } = new[]
    {
        // ---- Orders (staff inbox kinds, branch rule) ----
        // kitchen.view joins NewOrder only, repairing kitchen-only
        // custom roles that cannot see the Alerts surface. Deep link
        // is the order page, except a kitchen-only recipient
        // (kitchen.view without orders.view) lands on /app/kitchen —
        // resolved per delivery at dispatch, not here.
        new PushKindDefinition(SourceOrders, "NewOrder", NotificationCategories.Orders,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.OrdersView, NotificationPermissionNames.KitchenView },
            None, false, TimeSpan.FromMinutes(10), "high",
            "New order", "/app/orders/{orderId}"),
        new PushKindDefinition(SourceOrders, "OrderCancelled", NotificationCategories.Orders,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.OrdersView },
            None, false, TimeSpan.FromMinutes(30), "high",
            "Order cancelled", "/app/orders/{orderId}"),
        new PushKindDefinition(SourceOrders, "CodFailed", NotificationCategories.Orders,
            NotificationScopes.Tenant,
            None,
            new[] { NotificationPermissionNames.OrdersView, NotificationPermissionNames.PaymentsConfirm },
            false, TimeSpan.FromMinutes(30), "high",
            "Cash collection failed", "/app/orders/{orderId}"),

        // ---- Billing (tenant alert kinds, tenant scope only;
        // subscription.view is not branch-allowable, and a platform
        // grant of it never receives tenant billing — the resolver's
        // scope filter is mandatory). No amount/invoice in payload.
        new PushKindDefinition(SourceSubscription, "PaymentDue", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(24), "high",
            "Payment due", "/app/subscription"),
        new PushKindDefinition(SourceSubscription, "GraceEnding", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(24), "high",
            "Grace period ending", "/app/subscription"),
        new PushKindDefinition(SourceSubscription, "SubscriptionExpired", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(24), "high",
            "Plan expired", "/app/subscription"),
        new PushKindDefinition(SourceSubscription, "SubscriptionSuspended", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(24), "high",
            "Plan suspended", "/app/subscription"),
        new PushKindDefinition(SourceSubscription, "PaymentRejected", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(4), "high",
            "Payment not accepted", "/app/subscription"),
        new PushKindDefinition(SourceSubscription, "TrialEnding", NotificationCategories.Billing,
            NotificationScopes.Tenant,
            new[] { NotificationPermissionNames.SubscriptionView },
            None, false, TimeSpan.FromHours(4), "normal",
            "Trial ending soon", "/app/subscription"),

        // ---- Security (ledger kinds; schema/preference/fan-out now,
        // raise sites Phase 2). Mandatory category: no opt-out
        // toggle, but entitlement + flag still gate delivery per
        // owner ruling. Payload never carries a link, code, IP or
        // identifier.
        new PushKindDefinition(SourceSecurity, "PasswordResetCompleted", NotificationCategories.Security,
            NotificationScopes.Tenant, None, None, true,
            TimeSpan.FromHours(1), "high", "Your password was changed", "/app/settings"),
        new PushKindDefinition(SourceSecurity, "AdminPasswordReset", NotificationCategories.Security,
            NotificationScopes.Tenant, None, None, true,
            TimeSpan.FromHours(1), "high", "Your password was changed", "/app/settings"),
        new PushKindDefinition(SourceSecurity, "LockoutTriggered", NotificationCategories.Security,
            NotificationScopes.Tenant, None, None, true,
            TimeSpan.FromHours(1), "high", "Sign-in locked for safety", "/app/settings"),
        new PushKindDefinition(SourceSecurity, "RefreshTokenReuseDetected", NotificationCategories.Security,
            NotificationScopes.Tenant, None, None, true,
            TimeSpan.FromHours(4), "high", "Signed out everywhere for safety", "/app/settings"),
        // Platform-plane security kinds share the category; the
        // raiser names the scope, the catalogue row is matched by
        // kind for either plane (see TryGetRaised).
        new PushKindDefinition(SourceSecurity, "PlatformMfaReset", NotificationCategories.Security,
            NotificationScopes.Platform, None, None, true,
            TimeSpan.FromHours(4), "high", "Authenticator reset", "/platform"),
        new PushKindDefinition(SourceSecurity, "PlatformMfaEnrollmentConfirmed", NotificationCategories.Security,
            NotificationScopes.Platform, None, None, true,
            TimeSpan.FromHours(4), "high", "Authenticator set up", "/platform"),

        // ---- Platform ops (ledger kinds; raises Phase 3).
        // No entitlement leg ever: flag/config only.
        new PushKindDefinition(SourcePlatform, "ManualPaymentSubmitted", NotificationCategories.PlatformOps,
            NotificationScopes.Platform,
            new[] { NotificationPermissionNames.PlatformSubscriptionsManage },
            None, false, TimeSpan.FromHours(4), "normal",
            "Payment waiting for review", "/platform"),
        new PushKindDefinition(SourcePlatform, "PlatformAttentionDigest", NotificationCategories.PlatformOps,
            NotificationScopes.Platform,
            new[] { NotificationPermissionNames.PlatformSubscriptionsManage },
            None, false, TimeSpan.FromHours(24), "normal",
            "Platform items need attention", "/platform"),
        new PushKindDefinition(SourcePlatform, "FeatureFlagKillSwitchThrown", NotificationCategories.PlatformOps,
            NotificationScopes.Platform,
            new[] { NotificationPermissionNames.PlatformFeatureFlagsManage },
            None, false, TimeSpan.FromHours(4), "high",
            "A feature was switched off", "/platform"),

        // ---- Test (own device only; excluded from any centre/badge
        // by construction — no centre exists and the kind is not an
        // inbox kind).
        new PushKindDefinition(SourceNotifications, TestKind, NotificationCategories.Orders,
            NotificationScopes.Tenant, None, None, true,
            TimeSpan.FromMinutes(5), "high", "Test alert", "/app/settings"),
    };

    private static readonly IReadOnlyDictionary<(string Source, string Kind), PushKindDefinition> BySourceKind =
        All.ToDictionary(x => (x.Source, x.Kind));

    /// <summary>Scan-derived kinds: matched by (source, stored kind
    /// name). Unmapped inbox kinds return false and never fan out.</summary>
    public static bool TryGet(string source, string kind, out PushKindDefinition definition)
    {
        definition = null!;
        return BySourceKind.TryGetValue((source, kind), out definition!);
    }

    /// <summary>Raised kinds (security/platform): matched by kind
    /// name; the caller's scope must equal the definition's scope,
    /// except tenant security kinds may also be raised for a
    /// platform account holder (same copy, platform binding) — the
    /// event row records the raised scope either way.</summary>
    public static bool TryGetRaised(string kind, string scope, out PushKindDefinition definition)
    {
        definition = null!;
        foreach (var candidate in All)
        {
            if (candidate.Kind != kind) continue;
            if (candidate.Source is SourceOrders or SourceSubscription) continue;
            if (candidate.Scope == scope
                || (candidate.Category == NotificationCategories.Security
                    && scope == NotificationScopes.Platform))
            {
                definition = candidate;
                return true;
            }
        }
        return false;
    }

    /// <summary>Plain lock-screen body. Orders carry order number +
    /// branch name snapshot only; billing/security/platform bodies
    /// are generic words — no amount, invoice, reason, tenant
    /// financial detail or secret ever transits the provider.</summary>
    public static string BodyFor(PushKindDefinition definition, NotificationEvent evt)
    {
        if (definition.Source == SourceOrders)
        {
            var order = string.IsNullOrWhiteSpace(evt.OrderNumber)
                ? "Open the app to see the order."
                : $"Order {evt.OrderNumber}";
            return string.IsNullOrWhiteSpace(evt.BranchNameSnapshot)
                ? order + "."
                : $"{order} · {evt.BranchNameSnapshot}";
        }
        return definition.Kind switch
        {
            "PaymentDue" => "Open Plan & bills to see what is due.",
            "GraceEnding" => "Open Plan & bills before the grace period ends.",
            "SubscriptionExpired" => "Open Plan & bills to restart your plan.",
            "SubscriptionSuspended" => "Open Plan & bills to see what happened.",
            "PaymentRejected" => "Open Plan & bills to see the payment.",
            "TrialEnding" => "Open Plan & bills to choose a plan.",
            TestKind => "Phone alerts are working on this device.",
            _ => "Open the app for details.",
        };
    }

    public static string DeepLinkFor(PushKindDefinition definition, NotificationEvent evt)
        => evt.OrderId is { } orderId
            ? definition.DeepLinkPath.Replace("{orderId}", orderId.ToString(), StringComparison.Ordinal)
            : definition.DeepLinkPath.Replace("/{orderId}", "", StringComparison.Ordinal);
}
