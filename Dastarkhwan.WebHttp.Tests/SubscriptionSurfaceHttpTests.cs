using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Lane D (2026-12-10) subscription-surface recheck over the REAL HTTP
/// pipeline, using the exact payload shapes the frontend sends
/// (planContract.ts / platform api.ts / subscription api.ts). One sequential
/// scenario walks the whole surface the owner uses: feature catalogue
/// (create/edit/activate/deactivate), plan lifecycle (draft, future-dated
/// publish, publish now, pause, archive, bring back), public pricing,
/// tenant subscribe → pay → reject → resubmit → verify, plan change,
/// renewal of a paused plan, platform assign/overrides/suspend/reactivate/
/// trial+grace extension, cash recording, dues, instructions, alerts,
/// history and audit. Assertions state the behaviour the UI words promise;
/// a failure here is a UI/backend mismatch, not a test bug. Feature keys
/// are real registry keys (T6-01 refuses custom keys) and plan codes are
/// system-generated from the name (T7; the code sent is ignored).
/// </summary>
public sealed class SubscriptionSurfaceHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _platform = string.Empty;

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _platform = await LoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task SubscriptionSurface_EndToEnd()
    {
        var tenantA = _fx.TenantAToken;

        // ---- Feature catalogue -------------------------------------------
        await CreateFeature("ordering.delivery", "Delivery by rider", type: 0, publiclyDisplayed: true);
        await CreateFeature("store.max_branches", "Branch limit", type: 1, unit: "branches",
            publiclyDisplayed: true, unlimitedAllowed: true);
        await CreateFeature("ordering.whatsapp", "Internal only", type: 0, publiclyDisplayed: false);
        await CreateFeature("store.max_employees_per_branch", "Staff seats", type: 1, unit: "people");

        var (status, body) = await Post("/platform/subscriptions/features", _platform,
            FeatureBody("ordering.delivery", "Duplicate", 0));
        Assert.Equal(HttpStatusCode.Conflict, status);

        // A feature can be edited after creation (name, description, unit,
        // pricing visibility, unlimited) — key and kind stay fixed.
        (status, body) = await Send(HttpMethod.Put, "/platform/subscriptions/features/ordering.delivery", _platform,
            new
            {
                name = "Rider delivery",
                description = "Orders delivered by your riders",
                unit = (string?)null,
                publiclyDisplayed = true,
                unlimitedAllowed = false,
            });
        Assert.True(status == HttpStatusCode.OK, $"edit feature: {(int)status} {body}");
        Assert.Contains("Rider delivery", body);

        // Oversized unit/description are refused cleanly, never a 500 from
        // the database column limits (unit 40, description 1000).
        (status, body) = await Post("/platform/subscriptions/features", _platform,
            FeatureBody("ordering.longunit", "Long unit", 1, unit: new string('x', 60)));
        Assert.True(status == HttpStatusCode.BadRequest, $"long unit: {(int)status} {body}");
        (status, body) = await Post("/platform/subscriptions/features", _platform,
            FeatureBody("ordering.longdesc", "Long description", 0, description: new string('x', 1500)));
        Assert.True(status == HttpStatusCode.BadRequest, $"long description: {(int)status} {body}");

        // Keys with spaces/symbols cannot work as entitlement keys or in
        // routes, so they are refused at creation.
        (status, body) = await Post("/platform/subscriptions/features", _platform,
            FeatureBody("bad key!", "Bad key", 0));
        Assert.True(status == HttpStatusCode.BadRequest, $"bad key: {(int)status} {body}");

        // ---- Plan draft + future-dated publish ----------------------------
        await _fx.SeedRegistryFeaturesAsync();
        var growthId = await CreatePlan("GROWTH_D", "Growth D", visibility: 0, monthly: 3000m,
            annual: 30000m, trialDays: 14, graceDays: 7, entitlements: PlanFixtureHttp.Complete(
                ("ordering.delivery", true, null),
                ("store.max_branches", null, 3m),
                ("ordering.whatsapp", true, null)));

        (status, body) = await Get("/subscription/plans", null);
        Assert.True(status == HttpStatusCode.OK, $"public plans: {(int)status} {body}");
        Assert.DoesNotContain("GROWTH-D", body); // draft is not public (code auto-generated from name, T7)

        // Publish effective in 3 days: the plan is Published but not yet
        // buyable — public pricing must not offer it at a price, and
        // neither tenant choice nor platform assignment may use it yet.
        (status, body) = await Post($"/platform/subscriptions/plans/{growthId}/publish", _platform,
            new { effectiveAtUtc = DateTime.UtcNow.AddDays(3).ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"future publish: {(int)status} {body}");
        string growthVersionId;
        using (var doc = JsonDocument.Parse(body))
        {
            growthVersionId = doc.RootElement.GetProperty("publishedVersionId").GetString()!;
            // The platform DTO tells the UI when the published version
            // actually goes live, so "live now" wording can be truthful.
            Assert.True(doc.RootElement.TryGetProperty("publishedVersionEffectiveAtUtc", out var eff)
                        && eff.ValueKind != JsonValueKind.Null,
                $"publishedVersionEffectiveAtUtc missing: {body}");
        }

        (status, body) = await Get("/subscription/plans", null);
        using (var doc = JsonDocument.Parse(body))
        {
            var growth = doc.RootElement.GetProperty("items").EnumerateArray()
                .FirstOrDefault(p => p.GetProperty("code").GetString() == "GROWTH-D");
            if (growth.ValueKind != JsonValueKind.Undefined)
                Assert.Equal(JsonValueKind.Null, growth.GetProperty("monthlyPrice").ValueKind);
        }

        // D-175: merchant self-selection retired — always refused.
        (status, body) = await Post("/subscription/plans", tenantA,
            new { planVersionId = growthVersionId, billingCycle = 0, startTrial = true });
        Assert.True(status == HttpStatusCode.Conflict, $"choose plan refused: {(int)status} {body}");
        Assert.Contains("subscription.plan_assigned_by_platform", body);

        // ---- A buyable plan + public pricing truth ------------------------
        var basicId = await CreatePlan("BASIC_D", "Basic D", visibility: 0, monthly: 1000m,
            annual: 10000m, trialDays: 0, graceDays: 5, entitlements: PlanFixtureHttp.Complete(
                ("ordering.delivery", true, null),
                ("store.max_branches", null, 1m),
                ("ordering.whatsapp", true, null)));
        (status, body) = await Post($"/platform/subscriptions/plans/{basicId}/publish", _platform,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"publish basic: {(int)status} {body}");
        string basicVersionId;
        using (var doc = JsonDocument.Parse(body))
            basicVersionId = doc.RootElement.GetProperty("publishedVersionId").GetString()!;

        (status, body) = await Get("/subscription/plans", null);
        Assert.Contains("BASIC-D", body);
        // Internal (not publicly displayed) features never reach pricing…
        Assert.DoesNotContain("ordering.whatsapp", body);
        // …and the feature's own name travels with the entitlement, so the
        // pricing page can show the words the owner typed, not the key.
        Assert.Contains("Rider delivery", body);

        // ---- Default assignment → pay → reject → resubmit → verify -------
        (status, body) = await Get("/subscription/current", tenantA);
        Assert.Equal(HttpStatusCode.NotFound, status); // no plan yet = setup pending

        // Platform sets the default plan VERSION; the owner heals
        // via the retry (business creation predates the default).
        (status, body) = await Send(HttpMethod.Put, "/platform/subscription/default-plan",
            _platform, new
            {
                planId = basicId, versionId = basicVersionId,
                reason = "launch default", concurrencyToken = (string?)null,
            });
        Assert.True(status == HttpStatusCode.OK, $"set default: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            var current = doc.RootElement.GetProperty("current");
            Assert.Equal(basicVersionId, current.GetProperty("versionId").GetString());
            Assert.True(current.GetProperty("eligible").GetBoolean());
            Assert.True(current.GetProperty("isCurrentVersion").GetBoolean());
            Assert.True(current.GetProperty("isCurrentPublishedVersion").GetBoolean());
            Assert.Equal(basicVersionId,
                current.GetProperty("currentPublishedVersionId").GetString());
            Assert.Equal(0, current.GetProperty("billingCycle").GetInt32()); // Monthly enum
        }
        (status, body) = await Post("/subscription/default-assignment/retry", tenantA, new { });
        Assert.True(status == HttpStatusCode.OK, $"assign default: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("assigned", doc.RootElement.GetProperty("assignmentState").GetString());
            Assert.Equal("Pending", doc.RootElement.GetProperty("subscriptionStatus").GetString());
            Assert.Equal(1000m, doc.RootElement.GetProperty("amountDue").GetDecimal());
        }
        // Kitchen verdict without subscription.view facts: Pending = paused.
        (status, body) = await Get("/subscription/kitchen-board-access", tenantA);
        Assert.True(status == HttpStatusCode.OK, $"kitchen verdict: {(int)status} {body}");
        Assert.Contains("\"paused\"", body);

        (status, body) = await Get("/subscription/invoices?page=1&pageSize=50", tenantA);
        string invoiceId;
        using (var doc = JsonDocument.Parse(body))
        {
            var invoice = doc.RootElement.GetProperty("items")[0];
            invoiceId = invoice.GetProperty("id").GetString()!;
            Assert.Equal(1000m, invoice.GetProperty("outstanding").GetDecimal());
        }

        // Payment instructions: one row per method, Cash included.
        foreach (var method in new[] { "JazzCash", "Cash" })
        {
            (status, body) = await Send(HttpMethod.Put, "/platform/subscriptions/payment-instructions",
                _platform, new
                {
                    method,
                    accountTitle = "Dastarkhwan",
                    accountNumber = "0300-0000000",
                    instructions = (string?)null,
                    active = true,
                });
            Assert.True(status == HttpStatusCode.OK, $"instruction {method}: {(int)status} {body}");
        }
        (status, body) = await Get("/subscription/payment-instructions", tenantA);
        Assert.Contains("JazzCash", body);
        Assert.Contains("Cash", body);

        // Tenant payment refusals the UI must mirror: cash is operator-only,
        // amount must be positive (MVP-05: part/overpayments are accepted
        // for review), CASH- references are reserved.
        (status, _) = await SubmitPayment(tenantA, invoiceId, "Cash", "REF-1", 1000m);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await SubmitPayment(tenantA, invoiceId, "JazzCash", "REF-2", 0m);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await SubmitPayment(tenantA, invoiceId, "JazzCash", "CASH-9", 1000m);
        Assert.Equal(HttpStatusCode.BadRequest, status);

        (status, body) = await SubmitPayment(tenantA, invoiceId, "JazzCash", "REF-100", 1000m);
        Assert.True(status == HttpStatusCode.OK, $"submit payment: {(int)status} {body}");
        string paymentId;
        using (var doc = JsonDocument.Parse(body))
            paymentId = doc.RootElement.GetProperty("id").GetString()!;

        // One pending payment per invoice; cash cannot jump the queue.
        (status, _) = await SubmitPayment(tenantA, invoiceId, "JazzCash", "REF-101", 1000m);
        Assert.Equal(HttpStatusCode.Conflict, status);
        (status, body) = await Get("/platform/subscriptions/payments/pending?page=1&pageSize=50", _platform);
        Assert.Contains(paymentId, body);
        (status, body) = await Get("/platform/subscriptions/payments/due?page=1&pageSize=50", _platform);
        Assert.Contains(invoiceId, body);
        (status, _) = await Post($"/platform/subscriptions/{_fx.PublicTenantId}/payments/record-cash",
            _platform, new { invoiceId, amount = 1000m, note = (string?)null });
        Assert.Equal(HttpStatusCode.Conflict, status);

        // Reject with a reason the tenant can read, then resubmit + verify.
        (status, body) = await Post($"/platform/subscriptions/payments/{paymentId}/reject", _platform,
            new { reason = "Reference does not match our records" });
        Assert.True(status == HttpStatusCode.OK, $"reject: {(int)status} {body}");
        (status, body) = await Get("/subscription/payments?page=1&pageSize=50", tenantA);
        Assert.Contains("Reference does not match", body);

        (status, body) = await SubmitPayment(tenantA, invoiceId, "JazzCash", "REF-102", 1000m);
        Assert.True(status == HttpStatusCode.OK, $"resubmit: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            paymentId = doc.RootElement.GetProperty("id").GetString()!;
        (status, body) = await Post($"/platform/subscriptions/payments/{paymentId}/verify", _platform,
            new { reason = (string?)null });
        Assert.True(status == HttpStatusCode.OK, $"verify: {(int)status} {body}");
        (status, body) = await Get("/subscription/current", tenantA);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(2, doc.RootElement.GetProperty("status").GetInt32()); // Active

        // ---- Cycle change refused (D-175) + monthly renewal ---------------
        (status, body) = await Post("/subscription/plan-change", tenantA,
            new { planVersionId = basicVersionId, billingCycle = 1, atNextRenewal = true, reason = (string?)null });
        Assert.True(status == HttpStatusCode.Conflict, $"cycle-only change refused: {(int)status} {body}");
        Assert.Contains("subscription.cycle_change_not_allowed", body);

        (status, body) = await Post("/subscription/renewals", tenantA, null);
        Assert.True(status == HttpStatusCode.OK, $"renewal bill: {(int)status} {body}");
        string renewalInvoiceId;
        using (var doc = JsonDocument.Parse(body))
        {
            renewalInvoiceId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(1000m, doc.RootElement.GetProperty("outstanding").GetDecimal()); // monthly preserved
        }
        // Cash recording settles it exactly.
        (status, body) = await Post($"/platform/subscriptions/{_fx.PublicTenantId}/payments/record-cash",
            _platform, new { invoiceId = renewalInvoiceId, amount = 1000m, note = "Paid at office" });
        Assert.True(status == HttpStatusCode.OK, $"record cash: {(int)status} {body}");

        // ---- Pausing the current default is refused (D-175) ---------------
        (status, body) = await Send(HttpMethod.Put,
            $"/platform/subscriptions/plans/{basicId}/status/Inactive", _platform, new { });
        Assert.True(status == HttpStatusCode.Conflict, $"pause default refused: {(int)status} {body}");
        Assert.Contains("subscription.default_plan_in_use", body);
        // Re-point the default to another eligible version, then pause.
        var otherId = await CreatePlan("OTHER_D", "Other D", visibility: 0, monthly: 500m,
            annual: 5000m, trialDays: 0, graceDays: 5, entitlements: PlanFixtureHttp.Complete(
                ("ordering.delivery", true, null)));
        (status, body) = await Post($"/platform/subscriptions/plans/{otherId}/publish", _platform,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.True(status == HttpStatusCode.OK, $"publish other: {(int)status} {body}");
        string otherVersionId;
        using (var doc = JsonDocument.Parse(body))
            otherVersionId = doc.RootElement.GetProperty("publishedVersionId").GetString()!;
        (status, body) = await Get("/platform/subscription/default-plan", _platform);
        Assert.True(status == HttpStatusCode.OK, $"get default: {(int)status} {body}");
        string token;
        using (var doc = JsonDocument.Parse(body))
            token = doc.RootElement.GetProperty("current")
                .GetProperty("concurrencyToken").GetString()!;
        (status, body) = await Send(HttpMethod.Put, "/platform/subscription/default-plan",
            _platform, new
            {
                planId = otherId, versionId = otherVersionId,
                reason = "move default", concurrencyToken = token,
            });
        Assert.True(status == HttpStatusCode.OK, $"re-point default: {(int)status} {body}");

        // ---- Pausing a plan must not break existing subscribers -----------
        (status, body) = await Send(HttpMethod.Put,
            $"/platform/subscriptions/plans/{basicId}/status/Inactive", _platform, new { });
        Assert.True(status == HttpStatusCode.OK, $"pause basic: {(int)status} {body}");
        (status, body) = await Get("/subscription/plans", null);
        Assert.DoesNotContain("BASIC-D", body); // new shops cannot choose it
        (status, body) = await Post("/subscription/renewals", tenantA, null);
        Assert.True(status == HttpStatusCode.OK,
            $"renewal of paused plan still bills existing subscriber: {(int)status} {body}");

        // ---- Platform assign / overrides / suspend / reactivate -----------
        var privateId = await CreatePlan("PRIVATE_D", "Private D", visibility: 1, monthly: 2000m,
            annual: 20000m, trialDays: 7, graceDays: 3, entitlements: PlanFixtureHttp.Complete(
                ("ordering.delivery", false, null)));
        (status, body) = await Post($"/platform/subscriptions/plans/{privateId}/publish", _platform,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        string privateVersionId;
        using (var doc = JsonDocument.Parse(body))
            privateVersionId = doc.RootElement.GetProperty("publishedVersionId").GetString()!;

        // Tenant B's id comes from the platform tenant list.
        (status, body) = await Get("/platform/tenants?page=1&pageSize=50", _platform);
        Assert.True(status == HttpStatusCode.OK, $"tenants: {(int)status} {body}");
        Guid tenantBId;
        using (var doc = JsonDocument.Parse(body))
        {
            var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
            tenantBId = items.Select(i => i.GetProperty("id").GetGuid())
                .First(id => id != _fx.PublicTenantId);
        }

        (status, body) = await Post($"/platform/subscriptions/{tenantBId}/assign", _platform, new
        {
            planVersionId = privateVersionId,
            billingCycle = 0,
            startsAtUtc = (string?)null,
            trialDays = 10,
            agreedPrice = 500m,
            reason = "Negotiated",
            overrides = new object[]
            {
                new { featureKey = "store.max_branches", numericValue = 9m, unlimited = false },
            },
        });
        Assert.True(status == HttpStatusCode.OK, $"assign: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("status").GetInt32()); // Trialing
            Assert.Equal(500m, doc.RootElement.GetProperty("agreedPrice").GetDecimal());
        }

        // Replace-all overrides.
        (status, body) = await Send(HttpMethod.Put, $"/platform/subscriptions/{tenantBId}/overrides",
            _platform, new
            {
                overrides = new object[]
                {
                    new { featureKey = "ordering.delivery", booleanValue = true, numericValue = (decimal?)null, unlimited = false },
                },
                reason = "Support grant",
            });
        Assert.True(status == HttpStatusCode.OK, $"overrides: {(int)status} {body}");

        // Extend trial, suspend, reactivate — reactivation returns the
        // tenant to its trial, it does not silently convert to paid Active.
        (status, body) = await Post($"/platform/subscriptions/{tenantBId}/extend-trial?additionalDays=5",
            _platform, new { reason = (string?)null });
        Assert.True(status == HttpStatusCode.OK, $"extend trial: {(int)status} {body}");
        (status, body) = await Post($"/platform/subscriptions/{tenantBId}/suspend", _platform,
            new { reason = "Check" });
        Assert.True(status == HttpStatusCode.OK, $"suspend: {(int)status} {body}");
        (status, body) = await Post($"/platform/subscriptions/{tenantBId}/reactivate", _platform,
            new { reason = (string?)null });
        Assert.True(status == HttpStatusCode.OK, $"reactivate: {(int)status} {body}");
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(1, doc.RootElement.GetProperty("status").GetInt32()); // back to Trialing

        // Grace extension needs Active/PastDue/Expired + a reason.
        (status, _) = await Post($"/platform/subscriptions/{tenantBId}/grace-extension", _platform,
            new { additionalDays = 5, reason = "Goodwill" });
        Assert.Equal(HttpStatusCode.Conflict, status); // still trialing

        // Archive is refused while a current subscription uses the plan.
        (status, _) = await Send(HttpMethod.Put,
            $"/platform/subscriptions/plans/{privateId}/status/Archived", _platform, new { });
        Assert.Equal(HttpStatusCode.Conflict, status);

        // ---- Feature deactivation rules -----------------------------------
        (status, _) = await Send(HttpMethod.Put,
            "/platform/subscriptions/features/ordering.delivery/active?active=false", _platform, new { });
        Assert.Equal(HttpStatusCode.Conflict, status); // used by published plans

        // J-07: every published plan states every registry key, so the
        // employees feature is in use by published plans and cannot be
        // deactivated; and a partial draft cannot publish at all —
        // there is no acknowledgement bypass.
        (status, _) = await Send(HttpMethod.Put,
            "/platform/subscriptions/features/store.max_employees_per_branch/active?active=false", _platform, new { });
        Assert.Equal(HttpStatusCode.Conflict, status); // used by published plans
        var draftOnlyId = await CreatePlan("DRAFTONLY_D", "Draft only D", visibility: 0, monthly: 100m,
            annual: 1000m, trialDays: 0, graceDays: 0, entitlements: new object[]
            {
                new { featureKey = "store.max_employees_per_branch", numericValue = 2m, unlimited = false },
            });
        (status, body) = await Post($"/platform/subscriptions/plans/{draftOnlyId}/publish", _platform,
            new { effectiveAtUtc = DateTime.UtcNow.ToString("o") });
        Assert.Equal(HttpStatusCode.Conflict, status); // incomplete entitlements
        Assert.Contains("catalog.deals", body);

        // ---- Tenant alerts / history / audit ------------------------------
        foreach (var path in new[] { "/subscription/alerts", "/subscription/history", "/subscription/audit" })
        {
            (status, body) = await Get(path, tenantA);
            Assert.True(status == HttpStatusCode.OK, $"{path}: {(int)status} {body}");
        }
        (status, body) = await Get("/subscription/alerts/unread-count", tenantA);
        Assert.True(status == HttpStatusCode.OK, $"unread: {(int)status} {body}");

        // Platform subscription list is every episode, not one per business.
        (status, body) = await Get("/platform/subscriptions/?page=1&pageSize=50", _platform);
        Assert.True(status == HttpStatusCode.OK, $"subscriptions list: {(int)status} {body}");
    }

    [Fact]
    public async Task PlanAndFeature_InvalidPayloadsRefused()
    {
        // Price with 3 decimals, bad currency, trial/grace out of range.
        foreach (var bad in new object[]
        {
            PlanBody("BAD1", monthly: 10.999m),
            PlanBody("BAD2", currency: "PK"),
            PlanBody("BAD3", trialDays: 366),
            PlanBody("BAD4", graceDays: 91),
        })
        {
            var (status, body) = await Post("/platform/subscriptions/plans", _platform, bad);
            Assert.True(status == HttpStatusCode.BadRequest, $"bad plan: {(int)status} {body}");
        }

        await CreateFeature("ordering.delivery", "Bool two", type: 0);
        await CreateFeature("store.max_branches", "Num two", type: 1); // unlimited not allowed
        foreach (var entitlements in new[]
        {
            new object[] { new { featureKey = "ordering.delivery", numericValue = 1m, unlimited = false } },
            new object[] { new { featureKey = "store.max_branches", unlimited = true } },
            new object[] { new { featureKey = "store.max_branches", numericValue = -1m, unlimited = false } },
            new object[]
            {
                new { featureKey = "ordering.delivery", booleanValue = true, unlimited = false },
                new { featureKey = "ordering.delivery", booleanValue = true, unlimited = false },
            },
        })
        {
            var (status, body) = await Post("/platform/subscriptions/plans", _platform,
                PlanBody("BADENT", entitlements: entitlements));
            Assert.True(status == HttpStatusCode.BadRequest, $"bad entitlements: {(int)status} {body}");
        }
    }

    // ---- helpers -----------------------------------------------------------

    private static object FeatureBody(string key, string name, int type, string? unit = null,
        bool publiclyDisplayed = true, bool unlimitedAllowed = false, string? description = null) => new
    {
        feature = new { key, name, description, type, unit, publiclyDisplayed, unlimitedAllowed },
        // T6-01: only registry keys application code reads can be created;
        // unknown/custom keys are refused unconditionally (no
        // acknowledgement path), so this scenario uses real keys only.
    };

    private async Task CreateFeature(string key, string name, int type, string? unit = null,
        bool publiclyDisplayed = true, bool unlimitedAllowed = false)
    {
        var (status, body) = await Post("/platform/subscriptions/features", _platform,
            FeatureBody(key, name, type, unit, publiclyDisplayed, unlimitedAllowed));
        Assert.True(status == HttpStatusCode.OK, $"create feature {key}: {(int)status} {body}");
    }

    private static object PlanBody(string code, decimal monthly = 1000m, string currency = "PKR",
        int trialDays = 0, int graceDays = 0, string category = "Restaurant",
        object[]? entitlements = null) => new
    {
        code,
        name = code,
        description = (string?)null,
        category,
        visibility = 0,
        displayOrder = 0,
        recommended = false,
        monthlyPrice = monthly,
        annualPrice = monthly * 10,
        currency,
        trialDays,
        gracePeriodDays = graceDays,
        entitlements = entitlements ?? Array.Empty<object>(),
    };

    private async Task<string> CreatePlan(string code, string name, int visibility, decimal monthly,
        decimal annual, int trialDays, int graceDays, object[] entitlements)
    {
        var (status, body) = await Post("/platform/subscriptions/plans", _platform, new
        {
            code,
            name,
            description = (string?)null,
            category = "Restaurant",
            visibility,
            displayOrder = 0,
            recommended = false,
            monthlyPrice = monthly,
            annualPrice = annual,
            currency = "PKR",
            trialDays,
            gracePeriodDays = graceDays,
            entitlements,
        });
        Assert.True(status == HttpStatusCode.OK, $"create plan {code}: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private Task<(HttpStatusCode, string)> SubmitPayment(string token, string invoiceId,
        string method, string reference, decimal amount) =>
        Post("/subscription/payments", token, new
        {
            invoiceId,
            method,
            reference,
            paidAtUtc = DateTime.UtcNow.ToString("o"),
            amount,
            remarks = (string?)null,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            proofUrl = (string?)null,
            senderName = "Test Sender",
            senderMobile = "03001234567",
        });

    // Platform writes are rate-limited to 20/min per actor by design; this
    // scenario legitimately makes more, so a 429 waits for the window
    // instead of failing the flow under test.
    private async Task<(HttpStatusCode, string)> Send(HttpMethod method, string url, string? token, object? body)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await _fx.SendAsync(method, url, token, body);
            if (result.Status != HttpStatusCode.TooManyRequests || attempt >= 15) return result;
            await Task.Delay(5000);
        }
    }

    private Task<(HttpStatusCode, string)> Get(string url, string? token) =>
        Send(HttpMethod.Get, url, token, null);

    private Task<(HttpStatusCode, string)> Post(string url, string? token, object? body) =>
        Send(HttpMethod.Post, url, token, body);

    private async Task<string> LoginPlatformAdminAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            Credentials());
        if (status != HttpStatusCode.OK)
        {
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup", null,
                Credentials());
            Assert.True(status == HttpStatusCode.OK, $"mfa setup: {(int)status} {body}");
            string enrollmentUri;
            using (var doc = JsonDocument.Parse(body))
                enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
            var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 0)));
            Assert.True(status == HttpStatusCode.OK, $"mfa confirm: {(int)status} {body}");
            (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
                Credentials(Totp.ComputeCode(secret, stepOffset: 1)));
        }
        Assert.True(status == HttpStatusCode.OK, $"platform login: {(int)status} {body}");
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static object Credentials(string? code = null) => code is null
        ? new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword }
        : new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, code };
}
