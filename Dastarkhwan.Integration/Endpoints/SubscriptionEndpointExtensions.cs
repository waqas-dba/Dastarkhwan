using CoreKit.Access.Endpoints;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Models;
using Dastarkhwan.Integration.Authorization;
using Dastarkhwan.Integration.Onboarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
        // one reusable public policy, fixed window; this storeless path
        // lands in the generous IP-only partition, 300/min/IP since
        // FQA-018, the established public posture of the /s storefront reads).
        group.MapGet("/plans", async (int? page, int? pageSize, string? search, ISubscriptionService service, CancellationToken ct) =>
            Results.Ok(await service.ListPlansAsync(false, page ?? 1, pageSize ?? 20, search, ct)))
            .AllowAnonymous().RequireRateLimiting(StoreEndpointExtensions.StorePublicPolicy);
        group.MapGet("/current", async (ISubscriptionService service, ITenantService tenants, CancellationToken ct) =>
            ToHttp(await TenantNameEnricher.EnrichCurrentAsync(await service.GetCurrentAsync(ct), tenants, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        // Billing details (Plan & bills, owner 2027-01-02): who the
        // bill is for and where it goes. The optional fields live in
        // the existing tenant-settings store under billing.* keys —
        // no new table — composed here because Subscription owns no
        // tenant-settings fact; ShopName is the tenant's own name
        // (the TenantNameEnricher precedent), read-only here. Own
        // tenant only (no tenant id in route): the resolved tenant
        // is the only shop either route can touch. The settings
        // service re-checks tenants.settings.read/update in-layer,
        // so the effective holder is the owner (the one template
        // carrying both subscription.* and tenants.settings.*).
        group.MapGet("/billing-details", GetBillingDetailsAsync)
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapPut("/billing-details", UpdateBillingDetailsAsync)
            .RequireAuthorization().RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        // J-09: the tenant's own active agreement (no tenant id in route).
        group.MapGet("/agreement", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetMyAgreementAsync(ct)))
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
        // BILL-08 tenant commission reads (§9.2 five endpoints):
        // own tenant only (routes carry no tenant id),
        // subscription.view — branch-manager templates do not hold
        // it, so they have no commission surface (§10.3); the
        // service re-checks. Branch names are composed here from
        // Store facts (the TenantNameEnricher precedent); the
        // Subscription DTOs carry ids only.
        group.MapGet("/commission/summary", async (ICommissionTenantService service, IStoreBranchFactsReader branchFacts, ICurrentTenant tenant, CancellationToken ct) =>
            ToHttp(await CommissionBranchNameEnricher.EnrichTenantSummaryAsync(
                await service.GetSummaryAsync(ct), branchFacts, tenant, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/commission/effective-rate", async (Guid? branchId, ICommissionTenantService service, CancellationToken ct) =>
            ToHttp(await service.GetEffectiveRateAsync(branchId, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        // Commission billing tab: server pagination + search /
        // status / year filters; the response is a superset of
        // the old page shape (items/page/pageSize/totalCount)
        // plus filtered net + facet counts.
        group.MapGet("/commission/statements", async (int? page, int? pageSize, string? search, string? status, int? year, ICommissionTenantService service, CancellationToken ct) =>
            ToHttp(await service.ListStatementsPageAsync(
                new TenantCommissionStatementQuery(
                    search, status, year, page ?? 1, pageSize ?? 20), ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapGet("/commission/statements/{statementId:guid}", async (Guid statementId, ICommissionTenantService service, IStoreBranchFactsReader branchFacts, ICurrentTenant tenant, CancellationToken ct) =>
            ToHttp(await CommissionBranchNameEnricher.EnrichTenantStatementDetailAsync(
                await service.GetStatementAsync(statementId, ct),
                branchFacts, tenant, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        // Commission billing tab: server pagination + search /
        // order-type / branch / time filters + sort; superset
        // page shape plus filtered subtotals + facet counts.
        group.MapGet("/commission/accruals", async (Guid? statementId, Guid? branchId, int? page, int? pageSize, string? search, string? orderType, DateTime? fromUtc, DateTime? toUtc, string? sort, ICommissionTenantService service, IStoreBranchFactsReader branchFacts, ICurrentTenant tenant, CancellationToken ct) =>
            ToHttp(await CommissionBranchNameEnricher.EnrichTenantAccrualPageAsync(
                await service.ListAccrualsPageAsync(
                    new TenantCommissionAccrualQuery(
                        statementId, branchId, search, orderType,
                        fromUtc, toUtc, sort, page ?? 1, pageSize ?? 20),
                    ct),
                branchFacts, tenant, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        // CT-03 (D-176): effective-rate disclosure + consent record.
        // Rate/source/text are server-derived; the client sends only
        // the kind. Own tenant only, subscription.view.
        group.MapGet("/commission/disclosure", async (ICommissionTenantService service, IStoreBranchFactsReader branchFacts, ICurrentTenant tenant, CancellationToken ct) =>
            ToHttp(await CommissionBranchNameEnricher.EnrichDisclosureAsync(
                await service.GetDisclosureAsync(ct), branchFacts, tenant, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view");
        group.MapPost("/commission/disclosure", async (RecordCommissionDisclosureRequest request, ICommissionTenantService service, CancellationToken ct) =>
            ToHttp(await service.RecordDisclosureAsync(request, ct)))
            .RequireAuthorization().RequireAccessPermission("subscription.view").RequireRateLimiting("tenant.write");
        // G-08: non-billing operations-entitled surface. Authenticated
        // tenant membership only (the tenant middleware resolves the
        // tenant; the service requires an actor) — deliberately NO
        // subscription.view, so managers can be pre-gated without billing
        // visibility. Returns no billing facts.
        group.MapGet("/operations-entitled", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetOperationsEntitledAsync(ct)))
            .RequireAuthorization();
        // D-175 heal/rejoin: assign the platform default to the
        // caller's own shop when it has no current subscription.
        // No body, no plan input — forged plan/cycle/trial/price
        // fields have nowhere to land. Owner-grade permission,
        // verified email, tenant.write rate limit (money write).
        group.MapPost("/default-assignment/retry", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RetryDefaultAssignmentAsync(ct)))
            .RequireAuthorization().RequireVerifiedEmail()
            .RequireAccessPermission("subscription.manage").RequireRateLimiting("tenant.write");
        // D-175 kitchen-board verdict: authenticated tenant
        // membership only, deliberately NO subscription.view (the
        // operations-entitled shape), no billing facts.
        group.MapGet("/kitchen-board-access", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetKitchenBoardAccessAsync(ct)))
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
        // J-07: how many current shops are pinned to each published
        // version (they move at renewal/override, not on publish).
        group.MapGet("/plans/{planId:guid}/pinned-counts", async (Guid planId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ListPlanPinnedCountsAsync(planId, ct)))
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
                request.StartsAtUtc, request.TrialDays, request.AgreedPrice, request.Reason, request.Overrides,
                request.AgreementTerms, request.AgreementValidUntilUtc, request.AgreementRenewalBehaviour), ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // J-09 Commercial Terms: explicit agreement record per tenant.
        group.MapGet("/{tenantId:guid}/agreement", async (Guid tenantId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetAgreementAsync(tenantId, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapGet("/{tenantId:guid}/agreement/history", async (Guid tenantId, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.ListAgreementHistoryAsync(tenantId, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/agreement", async (Guid tenantId, RecordAgreementRequest request,
            ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RecordAgreementAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/agreement/end", async (Guid tenantId, EndAgreementRequest request,
            ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.EndAgreementAsync(tenantId, request, ct)))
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
        // BILL-11 P1-1 least-privilege shaping: attention/overview
        // are platform.subscriptions.manage only (a commission-only
        // operator must not read subscription aggregates; D7 role
        // split). Their commission-derived count fields populate
        // only when the caller also holds
        // platform.commission.manage — the service re-checks both.
        group.MapGet("/attention", async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetPlatformAttentionAsync(ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // MVP-05: business stock counts + invoiced/collected/outstanding
        // by currency (server-side, no MRR). ?days= trailing window.
        group.MapGet("/overview", async (int? days, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetPlatformOverviewAsync(days ?? 30, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // BILL-11 P1-1: the commission queue counts (open
        // exceptions §5.1 shadow-included, pending finals §2.2 by
        // derivation) as their own either-key platform commission
        // read (§10.2), so a commission operator sees the queue
        // without the subscriptions key and without subscription
        // aggregates. Counts only; the service re-checks any-of.
        group.MapGet("/commission/queue-counts",
            async (ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.GetCommissionQueueCountsAsync(ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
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
        group.MapPost("/payments/{paymentId:guid}/verify", async (Guid paymentId, VerifyManualPaymentRequest? request, ISubscriptionService service, IUserContactReader contacts, CancellationToken ct) =>
            ToHttp(await EnrichVerifierAsync(
                await service.VerifyPaymentAsync(paymentId, true, request ?? new VerifyManualPaymentRequest(), ct),
                contacts, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/payments/{paymentId:guid}/reject", async (Guid paymentId, VerifyManualPaymentRequest? request, ISubscriptionService service, IUserContactReader contacts, CancellationToken ct) =>
            ToHttp(await EnrichVerifierAsync(
                await service.VerifyPaymentAsync(paymentId, false, request ?? new VerifyManualPaymentRequest(), ct),
                contacts, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPost("/{tenantId:guid}/payments/record-cash", async (Guid tenantId, RecordCashPaymentRequest request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.RecordCashPaymentAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        // Plan-change policy 2027-01-01: accept a pending upgrade
        // with nothing outstanding (zero-due prorated difference).
        // Acceptance never substitutes for verified payment — the
        // service refuses while any amount is still owed.
        group.MapPost("/{tenantId:guid}/plan-change/accept", async (Guid tenantId, AcceptPlanChangeRequest? request, ISubscriptionService service, CancellationToken ct) =>
            ToHttp(await service.AcceptPendingPlanChangeAsync(tenantId, request ?? new AcceptPlanChangeRequest(), ct)))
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
        group.MapGet("/{tenantId:guid}/payments", async (Guid tenantId, int? page, int? pageSize, ISubscriptionMoneyCorrectionService service, IUserContactReader contacts, CancellationToken ct) =>
            Results.Ok(await EnrichVerifiersAsync(
                await service.ListTenantPaymentsForPlatformAsync(tenantId, page ?? 1, pageSize ?? 50, ct),
                contacts, ct)))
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
        // BILL-03 commission rates (#1-#9, D-174): reads either platform
        // key, writes platform.commission.manage only; the service
        // re-checks in-layer and proves tenant/branch scope through
        // ICommissionScopeDirectory (unknown scope = 404, no row, no
        // audit). ?history=true returns the paginated rate history
        // (ended + cancelled rows included) instead of current+scheduled.
        group.MapGet("/commission/default-rate", async (bool? history, int? page, int? pageSize,
                ICommissionRateService service, CancellationToken ct) =>
            history == true
                ? ToHttp(await service.GetDefaultRateHistoryAsync(page ?? 1, pageSize ?? 20, ct))
                : ToHttp(await service.GetDefaultRateAsync(ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapPut("/commission/default-rate", async (SetCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.SetDefaultRateAsync(request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapDelete("/commission/default-rate", async ([FromBody] ClearCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.ClearDefaultRateAsync(request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission-rate", async (Guid tenantId, bool? history, int? page, int? pageSize,
                ICommissionRateService service, CancellationToken ct) =>
            history == true
                ? ToHttp(await service.GetTenantRateHistoryAsync(tenantId, page ?? 1, pageSize ?? 20, ct))
                : ToHttp(await service.GetTenantRateAsync(tenantId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapPut("/{tenantId:guid}/commission-rate", async (Guid tenantId, SetCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.SetTenantRateAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapDelete("/{tenantId:guid}/commission-rate", async (Guid tenantId, [FromBody] ClearCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.ClearTenantRateAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        // BILL-11 branch directory for branch-by-branch rates:
        // id + name only for one tenant, either platform money
        // key (a commission-only operator must be able to list
        // branches without subscriptions/support reads). The
        // service re-checks the key and proves tenant scope.
        group.MapGet("/{tenantId:guid}/commission/branches",
            async (Guid tenantId, ICommissionRateService service,
                CancellationToken ct) =>
            ToHttp(await service.GetTenantBranchesAsync(tenantId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/{tenantId:guid}/branches/{branchId:guid}/commission-rate",
            async (Guid tenantId, Guid branchId, bool? history, int? page, int? pageSize,
                ICommissionRateService service, CancellationToken ct) =>
            history == true
                ? ToHttp(await service.GetBranchRateHistoryAsync(tenantId, branchId, page ?? 1, pageSize ?? 20, ct))
                : ToHttp(await service.GetBranchRateAsync(tenantId, branchId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapPut("/{tenantId:guid}/branches/{branchId:guid}/commission-rate",
            async (Guid tenantId, Guid branchId, SetCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.SetBranchRateAsync(tenantId, branchId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapDelete("/{tenantId:guid}/branches/{branchId:guid}/commission-rate",
            async (Guid tenantId, Guid branchId, [FromBody] ClearCommissionRateRequest request,
                ICommissionRateService service, CancellationToken ct) =>
            ToHttp(await service.ClearBranchRateAsync(tenantId, branchId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        // BILL-04 commission enablement/accrual/exceptions
        // (#10-#12, #16-#18, #21 + accrual detail, D-174): reads
        // either platform key, writes platform.commission.manage
        // only; the service re-checks in-layer and proves
        // tenant/branch scope through ICommissionScopeDirectory.
        // Born dark: the subscription.commission flag gates accrual
        // creation and Live enablement server-side. Tenant-facing
        // commission surfaces are BILL-08/10 and do not exist yet.
        group.MapGet("/commission/effective-rate",
            async (Guid tenantId, Guid? branchId, DateTime? atUtc, Guid? planVersionId,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.GetEffectiveRateAsync(tenantId, branchId, atUtc, planVersionId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapPost("/{tenantId:guid}/commission/enable",
            async (Guid tenantId, EnableCommissionRequest request,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.EnableAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapPost("/{tenantId:guid}/commission/disable",
            async (Guid tenantId, DisableCommissionRequest request,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.DisableAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapGet("/commission/exceptions",
            async (Guid? tenantId, string? status, int? page, int? pageSize,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.ListExceptionsAsync(
                tenantId, status, page ?? 1, pageSize ?? 20, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapPost("/commission/exceptions/{exceptionId:guid}/recover",
            async (Guid exceptionId, RecoverCommissionExceptionRequest request,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.RecoverExceptionAsync(exceptionId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapPost("/commission/exceptions/{exceptionId:guid}/waive",
            async (Guid exceptionId, WaiveCommissionExceptionRequest request,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.WaiveExceptionAsync(exceptionId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission/accruals",
            async (Guid tenantId, Guid? statementId, Guid? branchId, bool? shadow,
                int? page, int? pageSize,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.ListAccrualsAsync(
                tenantId, statementId, branchId, shadow, page ?? 1, pageSize ?? 20, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission/accruals/{accrualId:guid}",
            async (Guid tenantId, Guid accrualId,
                ICommissionBillingService service, CancellationToken ct) =>
            ToHttp(await service.GetAccrualAsync(tenantId, accrualId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        // BILL-05 commission adjustments (#19/#20 + detail, D-174):
        // manual credit/debit creation is platform.commission.manage
        // only; reads either platform key; the service re-checks
        // in-layer and proves tenant/branch scope. Refund reversals
        // are system facts recorded by hook/sweep, never a payload.
        group.MapPost("/{tenantId:guid}/commission-adjustments",
            async (Guid tenantId, CreateCommissionAdjustmentRequest request,
                ICommissionAdjustmentService service, CancellationToken ct) =>
            ToHttp(await service.CreateManualAdjustmentAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission-adjustments",
            async (Guid tenantId, string? kind, Guid? accrualId, Guid? orderId,
                bool? shadow, bool? pending, int? page, int? pageSize,
                ICommissionAdjustmentService service, CancellationToken ct) =>
            ToHttp(await service.ListAdjustmentsAsync(
                tenantId, kind, accrualId, orderId, shadow, pending,
                page ?? 1, pageSize ?? 20, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission-adjustments/{adjustmentId:guid}",
            async (Guid tenantId, Guid adjustmentId,
                ICommissionAdjustmentService service, CancellationToken ct) =>
            ToHttp(await service.GetAdjustmentAsync(tenantId, adjustmentId, ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        // BILL-06 commission statements + preview (#13/#14/#22,
        // D-174): reads either platform key; the service
        // re-checks in-layer and proves tenant scope. Preview is
        // non-claiming (shadow rows never claimed/invoiced).
        group.MapGet("/commission/statements",
            async (Guid? tenantId, int? page, int? pageSize,
                ICommissionStatementService service, ITenantService tenants,
                CancellationToken ct) =>
            {
                var result = await service.ListStatementsAsync(
                    tenantId, page ?? 1, pageSize ?? 20, ct);
                return result.IsSuccess
                    ? Results.Ok(await TenantNameEnricher.EnrichAsync(
                        result.Value!, tenants, ct))
                    : ToHttp(result);
            })
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/commission/statements/{statementId:guid}",
            async (Guid statementId,
                ICommissionStatementService service, ITenantService tenants,
                IStoreBranchFactsReader branchFacts,
                CancellationToken ct) =>
            {
                var result = await service.GetStatementAsync(statementId, ct);
                if (!result.IsSuccess) return ToHttp(result);
                // BILL-11: band branch names composed here,
                // degrading to null on enrichment failure or a
                // deleted branch — never a 500 on the money read.
                var detail = await CommissionBranchNameEnricher
                    .EnrichPlatformStatementDetailAsync(
                        result.Value!, branchFacts, ct);
                return Results.Ok(await TenantNameEnricher.EnrichAsync(
                    detail, tenants, ct));
            })
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/{tenantId:guid}/commission/preview",
            async (Guid tenantId, string? mode,
                ICommissionStatementService service, CancellationToken ct) =>
            ToHttp(await service.PreviewAsync(
                tenantId, mode ?? "Live", ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        // BILL-07 generate-due (#15) + stranded-credit conversion
        // (#23), D-174. #15 is a platform.commission.manage write
        // under platform RLS scope (RequirePlatformScopePermission
        // sets the system scope the refund-drive marker table
        // needs); the service re-checks the key and proves tenant
        // scope. Natural dedupe: repeated/concurrent generation
        // returns the existing statements, never a second
        // statement/invoice/credit spend. #23 needs BOTH platform
        // keys (chained filters + service re-check).
        group.MapPost("/{tenantId:guid}/commission/statements/generate-due",
            async (Guid tenantId, CommissionGenerateDueRequest request,
                ICommissionStatementService service, CancellationToken ct) =>
            ToHttp(await service.GenerateDueAsync(tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.commission.manage");
        group.MapPost("/{tenantId:guid}/commission-credit/convert-to-refund",
            async (Guid tenantId, CommissionCreditConversionRequest request,
                ICommissionStatementService service, CancellationToken ct) =>
            ToHttp(await service.ConvertCommissionCreditAsync(
                tenantId, request, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.manage")
            .RequirePlatformScopePermission("platform.commission.manage");
        // CT-04/CT-06 (D-176): platform money dashboard, CSV export
        // (same server aggregates) and trial-start activation
        // readiness with the missing-rate list. Either platform
        // money key; the service re-checks. Read-only: readiness
        // never enables charging.
        group.MapGet("/commission/dashboard",
            async (ICommissionReportService service, CancellationToken ct) =>
            ToHttp(await service.GetDashboardAsync(ct)))
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/commission/dashboard/export",
            async (ICommissionReportService service, CancellationToken ct) =>
            {
                var result = await service.ExportDashboardCsvAsync(ct);
                return result.IsSuccess
                    ? Results.File(System.Text.Encoding.UTF8.GetBytes(result.Value!),
                        "text/csv", "commission-dashboard.csv")
                    : ToHttp(result);
            })
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/commission/trial-activation",
            async (ICommissionReportService service, ITenantService tenants,
                IStoreBranchFactsReader branchFacts, CancellationToken ct) =>
            {
                // Fix cycle 2: branch special-rate names composed
                // per row tenant (decoration; null on failure).
                var result = await CommissionBranchNameEnricher
                    .EnrichTrialActivationAsync(
                        await service.GetTrialActivationAsync(ct),
                        branchFacts, ct);
                if (!result.IsSuccess) return ToHttp(result);
                var rows = new List<CommissionTrialActivationRowDto>();
                foreach (var row in result.Value!.Rows)
                {
                    var tenant = await tenants.GetAsync(row.TenantId, ct);
                    rows.Add(row with
                    {
                        TenantName = tenant.IsSuccess ? tenant.Value!.Name : null,
                    });
                }
                return Results.Ok(result.Value with { Rows = rows });
            })
            .RequirePlatformScopePermissionAny(
                "platform.subscriptions.manage", "platform.commission.manage");
        group.MapGet("/audit", async (Guid? tenantId, int? page, int? pageSize, string? operation,
                ISubscriptionService service, IUserContactReader contacts, ITenantService tenants,
                CancellationToken ct) =>
            Results.Ok(await EnrichAuditAsync(
                await service.ListAuditAsync(tenantId, page ?? 1, pageSize ?? 100, operation, ct),
                contacts, tenants, ct)))
            .RequirePlatformScopePermission("platform.subscriptions.audit");
        return app;
    }

    /// <summary>D-175 default-plan card, mounted by the host inside
    /// the platform group at /platform/subscription/default-plan
    /// (singular, per the FE contract; the rest of the platform
    /// subscription surface lives under /platform/subscriptions).
    /// platform.subscriptions.manage; the service re-checks.
    /// Actor/tenant names are composed here from Identity/Tenant
    /// facts Subscription never reads.</summary>
    public static IEndpointRouteBuilder MapPlatformDefaultPlan(
        this IEndpointRouteBuilder app, string prefix = "/subscription/default-plan")
    {
        var group = app.MapGroup(prefix).WithTags("Platform.Subscriptions");
        group.MapGet("", async (ISubscriptionService service, IUserContactReader contacts,
                ITenantService tenants, CancellationToken ct) =>
            {
                var result = await service.GetDefaultPlanAsync(ct);
                return result.IsSuccess
                    ? Results.Ok(await EnrichDefaultPlanAsync(result.Value!, contacts, tenants, ct))
                    : ToHttp(result);
            })
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        group.MapPut("", async (SetDefaultPlanRequest request, ISubscriptionService service,
                IUserContactReader contacts, ITenantService tenants, CancellationToken ct) =>
            {
                var result = await service.SetDefaultPlanAsync(request, ct);
                return result.IsSuccess
                    ? Results.Ok(await EnrichDefaultPlanAsync(result.Value!, contacts, tenants, ct))
                    : ToHttp(result);
            })
            .RequirePlatformScopePermission("platform.subscriptions.manage");
        return app;
    }

    private static async Task<DefaultPlanSettingsDto> EnrichDefaultPlanAsync(
        DefaultPlanSettingsDto settings, IUserContactReader contacts,
        ITenantService tenants, CancellationToken ct)
    {
        var actorIds = new List<Guid>();
        if (settings.Current?.ChangedById is { } currentActor) actorIds.Add(currentActor);
        actorIds.AddRange(settings.History
            .Where(x => x.ChangedById is not null).Select(x => x.ChangedById!.Value));
        var actorContacts = actorIds.Count == 0
            ? new Dictionary<Guid, UserContact>()
            : new Dictionary<Guid, UserContact>(
                await contacts.GetContactsAsync(actorIds.Distinct().ToList(), ct));
        string? ActorName(Guid? id) => id is { } actorId
            && actorContacts.TryGetValue(actorId, out var contact)
                ? contact.DisplayName ?? contact.Email : null;
        var failures = new List<DefaultAssignmentFailureDto>();
        foreach (var failure in settings.Attention.AssignmentFailures)
        {
            var tenant = await tenants.GetAsync(failure.TenantId, ct);
            failures.Add(failure with
            {
                TenantName = tenant.IsSuccess ? tenant.Value!.Name : null
            });
        }
        return settings with
        {
            Current = settings.Current is null ? null : settings.Current with
            {
                ChangedByName = ActorName(settings.Current.ChangedById)
            },
            History = settings.History
                .Select(x => x with { ChangedByName = ActorName(x.ChangedById) }).ToList(),
            Attention = settings.Attention with { AssignmentFailures = failures },
        };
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

    /// <summary>Pay Bill (owner 2026-12-30): stamps who decided a
    /// payment (display name, else email) from Identity facts —
    /// Subscription carries only the verifier id. Unresolvable
    /// stays null; the client shows the decision time alone.</summary>
    private static async Task<SubscriptionResult<ManualPaymentDto>> EnrichVerifierAsync(
        SubscriptionResult<ManualPaymentDto> result, IUserContactReader contacts,
        CancellationToken ct)
    {
        if (!result.IsSuccess || result.Value?.VerifiedById is not { } verifierId)
            return result;
        var found = await contacts.GetContactsAsync(new[] { verifierId }, ct);
        return found.TryGetValue(verifierId, out var contact)
            ? SubscriptionResult<ManualPaymentDto>.Success(result.Value with
            {
                VerifiedByName = contact.DisplayName ?? contact.Email,
            })
            : result;
    }

    private static async Task<SubscriptionPage<ManualPaymentDto>> EnrichVerifiersAsync(
        SubscriptionPage<ManualPaymentDto> page, IUserContactReader contacts,
        CancellationToken ct)
    {
        var ids = page.Items.Where(x => x.VerifiedById is not null)
            .Select(x => x.VerifiedById!.Value).Distinct().ToList();
        if (ids.Count == 0) return page;
        var found = await contacts.GetContactsAsync(ids, ct);
        return page with
        {
            Items = page.Items.Select(row => row.VerifiedById is { } id
                    && found.TryGetValue(id, out var contact)
                ? row with { VerifiedByName = contact.DisplayName ?? contact.Email }
                : row).ToList()
        };
    }

    // ---- Billing details -------------------------------------------------
    // Tenant-setting keys for the optional billing fields. The key
    // shape obeys the settings service's own pattern (lowercase,
    // dot-separated); values are the trimmed field text, and an
    // absent key is the one representation of "not set".
    private const string BillingLegalNameKey = "billing.legal-name";
    private const string BillingEmailKey = "billing.email";
    private const string BillingMobileKey = "billing.mobile";
    private const string BillingAddressKey = "billing.address";
    private const string BillingTaxNumberKey = "billing.tax-number";

    private static async Task<IResult> GetBillingDetailsAsync(
        ITenantSettingsService settings, ITenantService tenants,
        ICurrentTenant tenant, CancellationToken ct)
    {
        if (!tenant.IsResolved || tenant.Id is not { } tenantId)
            return FromTenantError(TenantErrors.TenantRequired);

        var current = await tenants.GetCurrentAsync(ct);
        if (!current.IsSuccess) return FromTenantError(current.Error!);

        var listed = await settings.ListAsync(tenantId, ct);
        if (!listed.IsSuccess) return FromTenantError(listed.Error!);

        string? Value(string key) => listed.Value
            .FirstOrDefault(s => s.Key == key)?.Value is { } value
            && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;

        return Results.Ok(new BillingDetailsDto(
            Value(BillingLegalNameKey),
            current.Value!.Name,
            Value(BillingEmailKey),
            Value(BillingMobileKey),
            Value(BillingAddressKey),
            Value(BillingTaxNumberKey)));
    }

    private static async Task<IResult> UpdateBillingDetailsAsync(
        UpdateBillingDetailsRequest? request, ITenantSettingsService settings,
        ITenantService tenants, ICurrentTenant tenant, CancellationToken ct)
    {
        if (!tenant.IsResolved || tenant.Id is not { } tenantId)
            return FromTenantError(TenantErrors.TenantRequired);

        request ??= new UpdateBillingDetailsRequest();
        var legalName = Trimmed(request.LegalName);
        var billingEmail = Trimmed(request.BillingEmail);
        var billingMobile = Trimmed(request.BillingMobile);
        var address = Trimmed(request.Address);
        var taxNumber = Trimmed(request.TaxNumber);

        // Optional fields: empty never errors (it clears); a value
        // that is present must fit its plain limit/shape. Every
        // failure rides in one response (OB-09 field errors), the
        // first message as the detail.
        var errors = new List<(string Field, string Message)>();
        if (legalName is { Length: > 160 })
            errors.Add(("legalName", "Legal name is too long (max 160 characters)."));
        if (billingEmail is not null && billingEmail.Length > 254)
            errors.Add(("billingEmail", "Billing email is too long (max 254 characters)."));
        else if (billingEmail is not null && !IsEmailShape(billingEmail))
            errors.Add(("billingEmail",
                "Enter a valid billing email, for example name@example.com."));
        if (billingMobile is not null && billingMobile.Length > 20)
            errors.Add(("billingMobile", "Billing mobile is too long (max 20 characters)."));
        else if (billingMobile is not null && !IsMobileShape(billingMobile))
            errors.Add(("billingMobile",
                "Enter a valid mobile number, for example 0300 1234567."));
        if (address is { Length: > 500 })
            errors.Add(("address", "Address is too long (max 500 characters)."));
        if (taxNumber is { Length: > 40 })
            errors.Add(("taxNumber", "Tax number is too long (max 40 characters)."));
        if (errors.Count > 0)
            return CanonicalProblem.Create(
                "subscription", "subscription.billing_details_invalid",
                errors[0].Message, StatusCodes.Status400BadRequest,
                CanonicalProblem.ErrorsExtension(errors));

        // Shop name first: it proves the tenant resolves before any
        // setting is touched, and the answer carries it back.
        var current = await tenants.GetCurrentAsync(ct);
        if (!current.IsSuccess) return FromTenantError(current.Error!);

        var fields = new (string Key, string? Value)[]
        {
            (BillingLegalNameKey, legalName),
            (BillingEmailKey, billingEmail),
            (BillingMobileKey, billingMobile),
            (BillingAddressKey, address),
            (BillingTaxNumberKey, taxNumber),
        };

        // Non-empty values save all-or-nothing in one SetMany; empty
        // values remove their key. Removing a key that was never set
        // answers NotFound from the settings service — that is the
        // already-clear state, not an error (a genuinely missing
        // tenant has already failed the GetCurrentAsync above).
        var toSet = fields.Where(f => f.Value is not null)
            .ToDictionary(f => f.Key, f => f.Value!);
        if (toSet.Count > 0)
        {
            var saved = await settings.SetManyAsync(
                tenantId, new SetTenantSettingsRequest { Values = toSet }, ct);
            if (!saved.IsSuccess) return FromTenantError(saved.Error!);
        }
        foreach (var (key, _) in fields.Where(f => f.Value is null))
        {
            var removed = await settings.RemoveAsync(tenantId, key, ct);
            if (!removed.IsSuccess
                && removed.Error!.Kind != TenantErrorKind.NotFound)
                return FromTenantError(removed.Error);
        }

        return Results.Ok(new BillingDetailsDto(
            legalName, current.Value!.Name, billingEmail, billingMobile,
            address, taxNumber));
    }

    private static string? Trimmed(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Simple email shape only: one @, a non-empty local
    /// part, and a dotted domain — no spaces anywhere. Deliverability
    /// is not claimed; the field is where bills are sent, and a typo
    /// is the owner's to fix, not a verification flow.</summary>
    private static bool IsEmailShape(string value)
    {
        if (value.Any(char.IsWhiteSpace)) return false;
        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@')) return false;
        var domain = value[(at + 1)..];
        return domain.Length >= 3
            && domain.Contains('.')
            && !domain.StartsWith('.')
            && !domain.EndsWith('.')
            && !domain.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Pakistani-mobile-ish shape: digits with an optional
    /// leading +, spaces and dashes as separators, 10-15 digits in
    /// total (0300 1234567 and +92 300 1234567 both fit).</summary>
    private static bool IsMobileShape(string value)
    {
        var digits = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsAsciiDigit(c)) digits++;
            else if (c == '+' && i == 0) { /* country-code marker */ }
            else if (c is ' ' or '-') { /* separator */ }
            else return false;
        }
        return digits is >= 10 and <= 15;
    }

    /// <summary>Tenant-service failures in the canonical envelope
    /// (the EmployeeEndpointExtensions FromTenantError shape): the
    /// tenant vocabulary's own code/message, the status its kind
    /// maps to, field errors riding along — nothing internal added.</summary>
    private static IResult FromTenantError(TenantError error)
        => CanonicalProblem.Create("tenant", error.Code, error.Message, error.Kind switch
        {
            TenantErrorKind.NotFound => StatusCodes.Status404NotFound,
            TenantErrorKind.Conflict => StatusCodes.Status409Conflict,
            TenantErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            TenantErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status400BadRequest
        }, CanonicalProblem.ErrorsExtension(
            error.FieldErrors?.Select(e => (e.Field, e.Message))));

    private static IResult ToHttp<T>(SubscriptionResult<T> result)
        => result.IsSuccess ? (result.Value is null ? Results.Content("null", "application/json") : Results.Ok(result.Value)) : CanonicalProblem.Create(
            "subscription", result.Failure!.Code, result.Failure.Message, result.Failure.HttpStatus,
            CanonicalProblem.ErrorsExtension(
                result.Failure.FieldErrors?.Select(e => (e.Field, e.Message))));
}
