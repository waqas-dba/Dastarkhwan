using CoreKit.Access.Endpoints;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Onboarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>Composes Subscription use cases with the host's Access permissions; the module never depends on Access.</summary>
public static class SubscriptionEndpointExtensions
{
    public static IEndpointRouteBuilder MapSubscription(this IEndpointRouteBuilder app, string prefix = "/subscription")
    {
        var group = app.MapGroup(prefix).WithTags("Subscription");
        // API-1 (Deep Independent Review 2026-12-05): the ONE anonymous
        // Subscription route. The catalogue query loads Versions+Entitlements
        // per plan, so an unlimited anonymous route is an unauthenticated
        // DB-backed scrape/DoS surface. It carries the shared public
        // rate-limit policy (StoreEndpointExtensions.StorePublicPolicy — the
        // one reusable public policy, IP-partitioned fixed window; this path
        // is not /qr-scoped, so it lands in the generous 60/min/IP partition,
        // the established public posture of the /s storefront reads).
        group.MapGet("/plans", async (int? page, int? pageSize, string? search, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListPlansAsync(false, page ?? 1, pageSize ?? 20, search, ct)))
            .AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        group.MapGet("/current", async (ISubscriptionService service, ITenantService tenants, CancellationToken ct) =>
            ToHttp(await TenantNameEnricher.EnrichCurrentAsync(await service.GetCurrentAsync(ct), tenants, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/invoices", async (int? page, int? pageSize, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantInvoicesAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/invoices/{invoiceId:guid}", async (Guid invoiceId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetTenantInvoiceAsync(invoiceId, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/payments", async (int? page, int? pageSize, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantPaymentsAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        // Tenant audit + episode history (D-127, B-18): the tenant's own
        // subscription audit (platform projection minus platform-internal
        // fields) and every past subscription episode, on the same
        // subscription.view read gate as the rest of the tenant surface.
        // Scope is enforced in the service from the resolved tenant — the
        // routes take no tenant id at all.
        group.MapGet("/audit", async (int? page, int? pageSize, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantAuditAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/history", async (int? page, int? pageSize, ISubscriptionService service, ITenantService tenants, CancellationToken ct) =>
            Results.Ok(await TenantNameEnricher.EnrichCurrentPageAsync(
                await service.ListTenantSubscriptionHistoryAsync(page ?? 1, pageSize ?? 20, ct), tenants, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/payment-instructions", async (ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantPaymentInstructionsAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/alerts", async (int? page, int? pageSize, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantAlertsAsync(page ?? 1, pageSize ?? 20, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/alerts/unread-count", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetUnreadAlertCountAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapPost("/alerts/{alertId:guid}/read", async (Guid alertId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.MarkAlertReadAsync(alertId, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view").RequireRateLimiting("tenant.write");
        // Read-all (Phase 2): one call, one tenant.write permit, bare-int
        // count — the Orders notifications read-all shape. Literal segment
        // beside {alertId:guid}/read; no route ambiguity (guid constraint).
        group.MapPost("/alerts/read-all", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.MarkAllAlertsReadAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view").RequireRateLimiting("tenant.write");
        // OB-05: plan request / renewal / plan-change / payment submit are
        // onboarding-money writes — verified email required (403
        // auth.email_not_confirmed). Exit paths (cancellation, withdraw)
        // and every platform-provisioned route stay ungated.
        group.MapPost("/plans", async (TenantPlanRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RequestPlanAsync(request, ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/renewals", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RenewAsync(ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/plan-change", async (ChangePlanRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RequestChangeAsync(request, ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        // Plan & Bills escapes (B1/B2, owner-approved 2026-12-11): cancel a
        // scheduled plan change before it applies, and undo a scheduled
        // cancellation while it is still in the future. Neither takes a body
        // or a tenant/subscription id — the resolved tenant's current
        // subscription is the only row either can touch.
        group.MapDelete("/plan-change", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.CancelPendingPlanChangeAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/cancellation", async (CancelSubscriptionRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RequestCancellationAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/cancellation/undo", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.UndoScheduledCancellationAsync(ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        group.MapPost("/payments", async (SubmitManualPaymentRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.SubmitPaymentAsync(request, ct)))
            .RequireAuthorization().RequireVerifiedEmail().RequireAccessPermission("subscription.payments.submit").RequireRateLimiting("tenant.write");
        // B-05: bounded withdraw of a still-pending manual payment.
        group.MapPost("/payments/{paymentId:guid}/withdraw", async (Guid paymentId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.WithdrawPaymentAsync(paymentId, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.payments.submit").RequireRateLimiting("tenant.write");
        // G-08: non-billing operations-entitled surface. Authenticated
        // tenant membership only (the tenant middleware resolves the
        // tenant; the service requires an actor) — deliberately NO
        // subscription.view, so managers can be pre-gated without billing
        // visibility. Returns no billing facts.
        group.MapGet("/operations-entitled", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetOperationsEntitledAsync(ct)))
            .RequireAuthorization();
        return app;
    }

    /// <summary>Must be mapped inside the host-restricted PlatformBearer route group.</summary>
    public static IEndpointRouteBuilder MapPlatformSubscriptions(this IEndpointRouteBuilder app, string prefix = "/subscriptions")
    {
        var group = app.MapGroup(prefix).WithTags("Platform.Subscriptions");
        group.MapGet("/plans", async (int? page, int? pageSize, string? search, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListPlansAsync(true, page ?? 1, pageSize ?? 50, search, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/plans/{planId:guid}/versions", async (Guid planId, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListPlanVersionsAsync(planId, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/plans", async (CreatePlanRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.CreatePlanAsync(request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/plans/{planId:guid}/draft", async (Guid planId, UpdateDraftPlanRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.UpdateDraftAsync(planId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/plans/{planId:guid}/draft", async (Guid planId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.CreateNextDraftAsync(planId, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/plans/{planId:guid}/publish", async (Guid planId, PublishPlanRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.PublishAsync(planId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/plans/{planId:guid}/status/{status}", async (Guid planId, PlanStatus status, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.SetPlanStatusAsync(planId, status, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/features", async (int? page, int? pageSize, string? search, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListFeaturesAsync(page ?? 1, pageSize ?? 100, search, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // The known-entitlement-key registry: exactly the keys application
        // code reads, with required kind + purpose + group, so the plan
        // designer offers real keys instead of free-typed guesses.
        // Feature-flag administration reads the same registry (to pick
        // entitlement dependencies), so its manage permission is an
        // alternative for this read only; the service re-checks any-of.
        group.MapGet("/known-entitlement-keys", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ListKnownEntitlementKeysAsync(ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", FeatureFlagPermissionNames.Manage);
        // MVP-01 / OB-13 launch-data checker: pass/fail list over the
        // seeded catalogue (features, sellable plans and their
        // entitlement values, placeholder prices, payment instructions).
        group.MapGet("/launch-readiness", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetLaunchReadinessAsync(ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // MVP-01 acknowledgement path: platform admin confirms a plan's
        // placeholder-seed prices are the real prices (audited); returns
        // the fresh readiness list.
        group.MapPost("/launch-readiness/plans/{planCode}/acknowledge-prices",
            async (string planCode, ISubscriptionService service, CancellationToken ct) =>
                ToHttp(await service.AcknowledgePlanPricesAsync(planCode, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/features/{key}", async (string key, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetFeatureAsync(key, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/features", async (CreateFeatureRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.CreateFeatureAsync(request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/features/{key}", async (string key, UpdateFeatureRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.UpdateFeatureAsync(key, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/features/{key}/active", async (string key, bool active, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.SetFeatureActiveAsync(key, active, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // Safe delete: only while no plan version / tenant override
        // references the feature (409 subscription.feature_in_use naming
        // the usage otherwise). Deactivation stays the retire path.
        group.MapDelete("/features/{key}", async (string key, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.DeleteFeatureAsync(key, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/assign", async (Guid tenantId, CustomSubscriptionAgreementRequest request,
            ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.AssignAsync(new AssignSubscriptionRequest(tenantId, request.PlanVersionId, request.BillingCycle,
                request.StartsAtUtc, request.TrialDays, request.AgreedPrice, request.Reason, request.Overrides), ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/{tenantId:guid}/overrides", async (Guid tenantId, SetSubscriptionOverridesRequest request,
            ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.SetOverridesAsync(tenantId, request.Overrides, new ChangeSubscriptionRequest(request.Reason, request.ForceDowngrade), ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/suspend", async (Guid tenantId, ChangeSubscriptionRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.SuspendAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/reactivate", async (Guid tenantId, ChangeSubscriptionRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ReactivateAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/extend-trial", async (Guid tenantId, int additionalDays, ChangeSubscriptionRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ExtendTrialAsync(tenantId, additionalDays, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/grace-extension", async (Guid tenantId, ExtendGracePeriodRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ExtendGracePeriodAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/", async (Guid? tenantId, SubscriptionStatus? status, int? page, int? pageSize, string? sort, ISubscriptionService service, ITenantService tenants, CancellationToken ct) =>
            Results.Ok(await TenantNameEnricher.EnrichAsync(
                await service.ListSubscriptionsAsync(tenantId, status, page ?? 1, pageSize ?? 50, sort, ct), tenants, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/{tenantId:guid}/invoices", async (Guid tenantId, int? page, int? pageSize, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListInvoicesAsync(tenantId, page ?? 1, pageSize ?? 50, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/attention", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetPlatformAttentionAsync(ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // MVP-05: business stock counts + invoiced/collected/outstanding
        // by currency (server-side, no MRR). ?days= trailing window.
        group.MapGet("/overview", async (int? days, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetPlatformOverviewAsync(days ?? 30, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/payments/pending", async (int? page, int? pageSize, ISubscriptionService service, ITenantService tenants, CancellationToken ct) =>
            Results.Ok(await TenantNameEnricher.EnrichAsync(
                await service.ListPendingPaymentsAsync(page ?? 1, pageSize ?? 50, ct), tenants, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/payments/due", async (int? page, int? pageSize, ISubscriptionService service,
                ITenantMembershipQuery membership, IUserContactReader contacts, ITenantService tenants, CancellationToken ct) =>
            Results.Ok(await TenantNameEnricher.EnrichAsync(
                await DuePaymentShareEnricher.EnrichAsync(
                    await service.ListDuePaymentsAsync(page ?? 1, pageSize ?? 50, ct), membership, contacts, ct),
                tenants, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/payments/{paymentId:guid}/verify", async (Guid paymentId, VerifyManualPaymentRequest? request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.VerifyPaymentAsync(paymentId, true, request ?? new VerifyManualPaymentRequest(), ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/payments/{paymentId:guid}/reject", async (Guid paymentId, VerifyManualPaymentRequest? request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.VerifyPaymentAsync(paymentId, false, request ?? new VerifyManualPaymentRequest(), ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/payments/record-cash", async (Guid tenantId, RecordCashPaymentRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RecordCashPaymentAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // MVP-05 money corrections (platform admin only, audited):
        // void invoice/payment, credit, refund record, extend paid
        // period, plus the correction + tenant-payment history reads
        // the correction surface needs. No online payment anywhere.
        group.MapPost("/{tenantId:guid}/invoices/{invoiceId:guid}/void", async (Guid tenantId, Guid invoiceId, VoidInvoiceRequest request, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            ToHttp(await service.VoidInvoiceAsync(tenantId, invoiceId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/payments/{paymentId:guid}/void", async (Guid paymentId, VoidPaymentRequest request, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            ToHttp(await service.VoidPaymentAsync(paymentId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/credit", async (Guid tenantId, GrantCreditRequest request, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            ToHttp(await service.GrantCreditAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/payments/{paymentId:guid}/refund", async (Guid paymentId, RecordRefundRequest request, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            ToHttp(await service.RecordRefundAsync(paymentId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/extend-paid-period", async (Guid tenantId, ExtendPaidPeriodRequest request, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            ToHttp(await service.ExtendPaidPeriodAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/{tenantId:guid}/corrections", async (Guid tenantId, int? page, int? pageSize, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            Results.Ok(await service.ListMoneyCorrectionsAsync(tenantId, page ?? 1, pageSize ?? 50, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/{tenantId:guid}/payments", async (Guid tenantId, int? page, int? pageSize, ISubscriptionMoneyCorrectionService service, CancellationToken ct) =>
            Results.Ok(await service.ListTenantPaymentsForPlatformAsync(tenantId, page ?? 1, pageSize ?? 50, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/payment-instructions", async (ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListPaymentInstructionsAsync(ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("/payment-instructions", async (UpsertPaymentInstructionRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.UpsertPaymentInstructionAsync(request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // D-146C: outright deletion (hiding stays the Active=false upsert).
        group.MapDelete("/payment-instructions/{id:guid}", async (Guid id, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.DeletePaymentInstructionAsync(id, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/audit", async (Guid? tenantId, int? page, int? pageSize, string? operation,
                ISubscriptionService service, IUserContactReader contacts, ITenantService tenants,
                CancellationToken ct) =>
            Results.Ok(await EnrichAuditAsync(
                await service.ListAuditAsync(tenantId, page ?? 1, pageSize ?? 100, operation, ct),
                contacts, tenants, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.audit");
        return app;
    }

    /// <summary>B9 (UX-048): stamps plain actor + tenant names onto one
    /// audit page (page-bounded; actor contacts batch in one read,
    /// tenant names resolve per distinct tenant — the TenantNameEnricher
    /// precedent). Unresolvable names stay null; the client shows the
    /// short id instead of inventing a label.</summary>
    private static async Task<SubscriptionPage<SubscriptionAuditDto>> EnrichAuditAsync(
        SubscriptionPage<SubscriptionAuditDto> page, IUserContactReader contacts,
        ITenantService tenants, CancellationToken ct)
    {
        if (page.Items.Count == 0) return page;
        var actorIds = page.Items.Where(x => x.ActorId is not null)
            .Select(x => x.ActorId!.Value).Distinct().ToList();
        var actorContacts = actorIds.Count == 0
            ? new Dictionary<Guid, UserContact>()
            : new Dictionary<Guid, UserContact>(await contacts.GetContactsAsync(actorIds, ct));
        var tenantNames = new Dictionary<Guid, string>();
        foreach (var id in page.Items.Where(x => x.TenantId is not null)
                     .Select(x => x.TenantId!.Value).Distinct())
        {
            var tenant = await tenants.GetAsync(id, ct);
            if (tenant.IsSuccess) tenantNames[id] = tenant.Value!.Name;
        }
        return page with
        {
            Items = page.Items.Select(row => row with
            {
                ActorName = row.ActorId is { } actorId
                    && actorContacts.TryGetValue(actorId, out var contact)
                        ? contact.DisplayName ?? contact.Email
                        : null,
                TenantName = row.TenantId is { } tid && tenantNames.TryGetValue(tid, out var name)
                    ? name
                    : null
            }).ToList()
        };
    }

    private static IResult ToHttp<T>(SubscriptionResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "subscription", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
            CanonicalProblem.ErrorsExtension(
                result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
