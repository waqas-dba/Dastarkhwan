using CoreKit.Access.Constants;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Extensions;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Identity.Endpoints;
using CoreKit.Identity.Extensions;
using CoreKit.Identity.Outbox;
using CoreKit.Identity.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Delivery.Services;
using CoreKit.Printing.Persistence;
using CoreKit.Printing.Services;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Services;
using CoreKit.Notifications.Persistence;
using CoreKit.Notifications.Services;
using CoreKit.Catalog.Services;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.Payments.Persistence;
using CoreKit.Payments.Services;
using CoreKit.Identity.Seeding;
using CoreKit.Identity.Services;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Constants;
using CoreKit.Tenant.Extensions;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Integration;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Deployment;
using Dastarkhwan.Web.Email;
using Dastarkhwan.Web.ErrorHandling;
using Dastarkhwan.Web.Media;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using System.Threading.RateLimiting;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Service-registration composition for the Web host (D-032). These methods are the
/// Program.cs registration blocks, moved unchanged and in their original order:
/// platform services, then the CoreKit modules, then rate limiting, then host
/// infrastructure, then the product permission catalog. Registration order is
/// load-bearing (for example AddTenant must precede AddDastarkhwanIntegration) —
/// do not reorder the calls in Program.cs or inside these methods.
/// </summary>
public static class ServiceComposition
{
    /// <summary>CORS, HTTPS redirection, HSTS and forwarded-headers configuration.
    /// Returns the configured CORS origins, which startup validation warns about later.</summary>
    public static string[] AddWebPlatformServices(this WebApplicationBuilder builder)
    {
        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
        // E-12: fail startup on a malformed/wildcard origin instead of
        // silently composing a credentialed CORS policy that never matches
        // (or, worse, a wildcard the browser rejects with credentials).
        foreach (var origin in allowedOrigins)
        {
            if (origin == "*" || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || !string.IsNullOrEmpty(uri.UserInfo)
                || uri.AbsolutePath != "/")
                throw new InvalidOperationException(
                    $"Cors:AllowedOrigins entry '{origin}' is not a valid origin (scheme://host[:port], no wildcard, no path).");
        }
        // PERF-01 (Phase 2): response compression for the whole API. The
        // public menu JSON is the largest customer payload and ships on
        // slow mobile links; no reverse proxy in the shipped compose
        // compresses, so the host does. Brotli first, gzip fallback,
        // fastest levels (small single host; menu JSON compresses well
        // even at Fastest). EnableForHttps is required or HTTPS responses
        // — every production response — stay uncompressed. Default MIME
        // types already cover application/json; already-compressed media
        // (images) is not in the default set and passes through.
        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(
            options => options.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(
            options => options.Level = CompressionLevel.Fastest);
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("Default", policy =>
            {
                if (builder.Environment.IsDevelopment() && allowedOrigins.Length == 0)
                {
                    // The SPA sends credentials (refresh cookie), and browsers
                    // reject credentialed responses whose Allow-Origin is the
                    // wildcard — so dev defaults to the Vite origins by name,
                    // never AllowAnyOrigin.
                    policy.WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
                        .AllowAnyMethod().AllowAnyHeader().AllowCredentials()
                        .WithExposedHeaders("X-Delivery-Board-Total-Active", "X-Delivery-Board-Truncated", "X-Cod-List-Total", "X-Cod-List-Truncated", "Retry-After")
                        .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
                }
                else
                {
                    foreach (var origin in allowedOrigins)
                        policy.WithOrigins(origin);
                    policy.AllowAnyMethod().AllowAnyHeader().AllowCredentials()
                        .WithExposedHeaders("X-Delivery-Board-Total-Active", "X-Delivery-Board-Truncated", "X-Cod-List-Total", "X-Cod-List-Truncated", "Retry-After")
                        .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
                }
            });
        });

        builder.Services.AddHttpsRedirection(options =>
        {
            options.RedirectStatusCode = StatusCodes.Status307TemporaryRedirect;
            options.HttpsPort = null;
        });
        builder.Services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(90);
            options.IncludeSubDomains = true;
        });

        var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>();
        // A-16/E-11: a garbage proxy entry must fail startup, never be
        // silently ignored (the operator believes a proxy is trusted when
        // it is not, or vice versa). When proxies ARE configured, the
        // ASP.NET loopback defaults are cleared so only the configured
        // proxies can supply X-Forwarded-* (custom-domain host spoofing
        // depends on this). With none configured, defaults stay and
        // forwarded headers from non-loopback peers are ignored.
        var parsedProxies = new List<System.Net.IPAddress>();
        var parsedNetworks = new List<System.Net.IPNetwork>();
        foreach (var proxy in knownProxies)
        {
            if (System.Net.IPAddress.TryParse(proxy, out var address))
                parsedProxies.Add(address);
            else if (System.Net.IPNetwork.TryParse(proxy, out var network))
                parsedNetworks.Add(network);
            else
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownProxies entry '{proxy}' is neither an IP address nor a CIDR network.");
        }
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            if (parsedProxies.Count > 0 || parsedNetworks.Count > 0)
            {
                options.KnownProxies.Clear();
                options.KnownIPNetworks.Clear();
                foreach (var address in parsedProxies) options.KnownProxies.Add(address);
                foreach (var network in parsedNetworks) options.KnownIPNetworks.Add(network);
            }
        });

        return allowedOrigins;
    }

    /// <summary>The CoreKit modules and the Integration composition, in dependency order.</summary>
    public static WebApplicationBuilder AddCoreKitModules(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpClient();
        // FA-MON-01: monitoring exception sender, OFF unless
        // Monitoring__IngestUrl + Monitoring__IngestKey are configured.
        builder.Services.AddMonitoringExceptionReporter(builder.Configuration);
        builder.Services.AddIdentity(builder.Configuration);
        builder.Services.AddIdentityRegistration(builder.Configuration);

        builder.Services.AddProblemDetails();

        builder.Services.AddIdentitySeeding(builder.Configuration);
        builder.Services.AddHostedService<IdentityTokenRetentionService>();
        builder.Services.AddIdentityOutboxRetention();
        builder.Services.AddTenant(builder.Configuration);
        builder.Services.AddAccess(builder.Configuration);

        // RLS wiring: context, system-scope seam, session-sync interceptors and
        // the request leg (RlsMiddleware via UseRls) are unconditional (policies
        // bind the restricted role once migrated, flag or not — startup writers
        // 42501'd and platform/branch membership read as absent otherwise,
        // 2026-12-21). Access:Rls:Enabled gates only the §9 activation probe.
        builder.Services.AddAccessRls(builder.Configuration, rls => rls
            .On<IdentityDbContext>()
            .On<TenantDbContext>()
            .On<AccessDbContext>()
            .On<SubscriptionDbContext>()
            .On<DeliveryDbContext>()
            .On<PrintingDbContext>()
            .On<FeatureFlagsDbContext>()
            .On<NotificationsDbContext>()
            .On<StoreDbContext>()
            .On<CatalogDbContext>()
            .On<OrdersDbContext>()
            .On<PaymentsDbContext>());

        // Subscription registers FIRST-CLASS from the composition root (D-058,
        // ARCH-1) — it previously arrived only as a side effect of
        // AddDastarkhwanIntegration, and only when a configuration was passed.
        // Placement: after Tenant and Access (SubscriptionService resolves
        // Tenant's ICurrentTenant at runtime; its permission checker is the
        // Access-backed bridge Integration contributes) and immediately before
        // Integration — the same relative position its registrations occupied
        // when Integration performed them, so the composed container is
        // unchanged. This is the ONLY AddSubscription call in production code.
        builder.Services.AddSubscription(builder.Configuration);
        builder.Services.AddDastarkhwanIntegration(builder.Configuration);
        builder.Services.AddDastarkhwanOnboarding();

        // Store registers FIRST-CLASS from the composition root (D-048) — not from
        // inside Integration, the shape Subscription grew into and the Full-App Review
        // flagged. Integration contributes Store's permission bridge, catalog
        // declarations and endpoint mapping only.
        // Delivery registers FIRST-CLASS before Store/Orders, which compose
        // its settings/jobs at runtime; its ports are Integration adapters
        // over Store/Orders facts readers (no DI cycle).
        builder.Services.AddDelivery(builder.Configuration);
        // D-173: Printing registers FIRST-CLASS before Store (its
        // Initial migration backfills from the Store print columns
        // the later Store migration drops); its ports are Integration
        // adapters over Store/Orders contracts (no DI cycle).
        builder.Services.AddPrinting(builder.Configuration);
        builder.Services.AddStore(builder.Configuration);

        // Catalog registers FIRST-CLASS from the composition root (D-076), on the
        // same terms as Store: Integration contributes Catalog's permission bridge,
        // catalog declarations and endpoint mapping only.
        builder.Services.AddCatalog(builder.Configuration);

        // Orders registers FIRST-CLASS from the composition root, on the same
        // terms as Store and Catalog: Integration contributes Orders'
        // permission bridge and endpoint mapping only. Placement after Catalog
        // is load-bearing in the other direction too — Orders consumes
        // Catalog's ICatalogOrderValidator and Store's availability contracts
        // at runtime.
        builder.Services.AddOrders(builder.Configuration);
        // D-149: Payments (COD lifecycle) registers first-class like
        // Delivery; its order port is the Integration adapter over Orders'
        // payment-facts reader (no DI cycle).
        builder.Services.AddPayments(builder.Configuration);
        // VER-02: FeatureFlags registers FIRST-CLASS like Printing;
        // the host environment name is evaluation's environment leg.
        builder.Services.AddFeatureFlags(builder.Configuration, builder.Environment.EnvironmentName);
        // Notifications registers FIRST-CLASS like Printing/FeatureFlags;
        // its ports are Integration bridges over Orders/Subscription/
        // Store contracts (no DI cycle). Provider config-gated off
        // until owner Firebase custody exists.
        builder.Services.AddNotifications(builder.Configuration);
        return builder;
    }

    /// <summary>Tenant, Access and platform rate limiting.</summary>
    public static WebApplicationBuilder AddRateLimiting(this WebApplicationBuilder builder)
    {
        builder.Services.AddTenantRateLimiting(builder.Configuration);
        builder.Services.AddStorePublicRateLimiting(builder.Configuration);
        // R1-04/R3-13: tls-ask gets its own per-domain partition, never
        // the shared store.public IP bucket (all asks share Caddy's IP).
        builder.Services.AddTlsAskRateLimiting();
        // A-02 (D-134): the PublicStorefront:BaseUrl singleton the QR
        // endpoint layer composes minted payloads from.
        builder.Services.AddPublicStorefrontOptions(builder.Configuration);
        builder.Services.AddAccessRateLimiting();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Audit E-05: 429s carry Retry-After from the lease metadata so
            // clients can back off correctly. The canonical envelope body
            // is filled by FrameworkErrorEnvelopeMiddleware.
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(
                            System.Globalization.CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };
            // E-07: a generous global ceiling so no authenticated read
            // surface is literally unlimited; normal FE polling (board,
            // inbox, operations-entitled) sits far below it. Per-actor
            // when authenticated, per-IP otherwise.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var actor = context.User.FindFirst("sub")?.Value
                    ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    $"global:{actor}", _ => new FixedWindowRateLimiterOptions
                    { PermitLimit = 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
            options.AddPolicy("platform.auth", context => RateLimitPartition.GetFixedWindowLimiter(
                $"platform-auth:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}", _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // API-8(iv) (D-066): the platform group applies this one policy to
            // EVERY platform route, reads included, so the single 20/min write
            // ceiling used to throttle ordinary platform browsing too. Rate-limit
            // metadata is fixed per endpoint at mapping time and the module
            // mappings own the endpoints, so the separation lives in the
            // partition: GET/HEAD requests get their own platform-read partition
            // at a higher limit (120/min per actor), writes keep the
            // platform-write partition at 20/min.
            options.AddPolicy("platform.write", context =>
            {
                // AUTH-BE-04: platform refresh is governed by its own
                // higher identity-refresh limit (cookie possession, not
                // guessing); the platform.write ceiling must not stack
                // on top of it and re-impose the strict limit.
                // REV-A-05: trailing-slash normalization — routing treats
                // /platform/auth/refresh/ as the same endpoint, so the
                // exemption must too, or the slash form stacks the 20/min
                // platform.write ceiling back on top of refresh.
                if (string.Equals(
                        (context.Request.Path.Value ?? string.Empty).TrimEnd('/'),
                        "/platform/auth/refresh", StringComparison.OrdinalIgnoreCase))
                    return RateLimitPartition.GetNoLimiter("platform-refresh-exempt");
                var actor = context.User.FindFirst("sub")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        $"platform-read:{actor}", _ => new FixedWindowRateLimiterOptions
                        { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                    : RateLimitPartition.GetFixedWindowLimiter(
                        $"platform-write:{actor}", _ => new FixedWindowRateLimiterOptions
                        { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });
        return builder;
    }

    /// <summary>Host-level infrastructure: proxy startup check and email delivery.</summary>
    public static WebApplicationBuilder AddHostInfrastructure(this WebApplicationBuilder builder)
    {
        builder.Services.AddPublicRuntimeConfig(builder.Configuration);
        builder.Services.AddHostedService<ForwardedHeadersStartupCheck>();
        builder.Services.AddEmailSender(builder.Environment.IsDevelopment());
        // Media (D-1xx, completion A1): local-disk file storage behind IFileStorage.
        builder.Services.AddMediaStorage(builder.Configuration);

        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddSingleton<DevEmailInbox>();
        }

        return builder;
    }

    /// <summary>
    /// The product permission catalog and role templates the host contributes on top of the
    /// modules' own permissions (future Orders/Kitchen/Billing permissions are registered
    /// TenantOnly now so tenant owners can tailor roles ahead of those modules).
    /// </summary>
    public static IServiceCollection AddProductPermissions(this IServiceCollection services)
    {
        services.AddAccessPermissions(p =>
        {
            // D-146A: sales.create/sales.refund are legacy pre-Orders names.
            // No product endpoint enforces them (only the Development demo
            // routes do); the enforced permissions are orders.create (ring
            // up a sale) and payments.confirm (record payment / refund).
            // They stay in the catalogue so existing custom roles that hold
            // them keep resolving, but no stock template grants them.
            // isEnforced: false — the catalogue DTO carries the flag so
            // role editors hide/label these instead of offering toggles
            // that change nothing (01 §4.1). Declarations and existing
            // assignments are untouched.
            p.Add("sales.create", "Ring up a sale (legacy, not used - use orders.create)", AccessPermissionScope.TenantOnly, isEnforced: false);
            p.Add("sales.refund", "Refund a sale (legacy, not used - use payments.confirm)", AccessPermissionScope.TenantOnly, isEnforced: false);
            p.Add("products.view", "See products (not used - use catalog.view)", AccessPermissionScope.Both, platformAdministratorGrant: true, isEnforced: false);
            p.Add("products.manage", "Create and edit products (not used - use catalog.manage)", AccessPermissionScope.TenantOnly, isEnforced: false);
            // E-16 disposition (2026-12-12): orders.*/kitchen.*/tables.*/
            // discounts.approve/payments.confirm ARE enforced (Orders,
            // Store tables, discount threshold). products.view/manage
            // remain declared-but-unenforced intent (catalog.* is the
            // enforced equivalent, flagged isEnforced:false above); they
            // stay in the catalogue so existing custom roles keep
            // resolving and stock templates keep granting them, but FE
            // must not gate on them. Retiring them is an owner-visible
            // migration, not a silent removal. billing.view WAS in that
            // set; it is now enforced as one leg of the Customers/Reports
            // gate (orders.view AND (billing.view OR
            // tenants.members.read) — the FE narrowing, enforced
            // server-side so contract and UI agree).
            p.Add("orders.view", "See orders", AccessPermissionScope.TenantOnly);
            p.Add("orders.create", "Create orders", AccessPermissionScope.TenantOnly);
            p.Add("orders.update", "Change orders", AccessPermissionScope.TenantOnly);
            // D-118 (F1): the APPLYING permission for order-level discounts.
            // discounts.approve below IS enforced in Orders when a discount
            // exceeds the store approval threshold.
            p.Add("orders.discount", "Apply an order discount", AccessPermissionScope.TenantOnly);
            p.Add("kitchen.view", "See the kitchen queue", AccessPermissionScope.TenantOnly);
            p.Add("kitchen.update", "Update kitchen item status", AccessPermissionScope.TenantOnly);
            p.Add("tables.view", "See tables", AccessPermissionScope.TenantOnly);
            p.Add("tables.manage", "Create and edit tables", AccessPermissionScope.TenantOnly);
            p.Add("billing.view", "See customers and sales reports", AccessPermissionScope.TenantOnly);
            p.Add("discounts.approve", "Approve discounts above the standard limit", AccessPermissionScope.TenantOnly);
            p.Add("payments.confirm", "Confirm a payment was received", AccessPermissionScope.TenantOnly);
            p.Add("branches.manage", "Change own branch basics, hours, channels and delivery", AccessPermissionScope.TenantOnly);
            p.AddRoleTemplate(
                "Manager", "Runs the shop day to day",
                "products.view", "products.manage",
                // D-123 (B-02): the Manager is the day-to-day operator (PRD §5) —
                // without orders.create/orders.update/payments.confirm a
                // Manager-only user could not create or move an order, assign
                // a rider, close a table session, or record cash, so the core
                // operations workflow was blocked out of the box.
                "orders.view", "orders.create", "orders.update", "orders.discount",
                "payments.confirm", "tables.view", "tables.manage", "discounts.approve",
                // Overhaul 2026-12-10: the tables page reads branches/tables
                // under store.view and the default menu under catalog.view —
                // without both, a Manager-only login got an empty branch
                // picker and no add-food menu (table writes enforce
                // tables.manage OR store.manage; store.manage deliberately
                // NOT granted here — it also carries slug, lifecycle and
                // domains).
                "store.view", "branches.manage", "catalog.view",
                // Owner directive 2026-12-10 (lane D2): each branch manager
                // handles the menu and other settings — the owner hires
                // employees for that, it is not essential the owner does it.
                // Menu writes/publish/import enforce catalog.manage, so the
                // Manager template gains it. The menu is store-wide in the
                // model (no per-branch menu, no branch-scoped RBAC), so a
                // tenant-wide catalog.manage grant matches the model.
                // store.manage stays ungranted (owner decision pending): it
                // would also expose store close/slug/domains/theme to every
                // manager. products.manage above stays as unenforced intent.
                "catalog.manage",
                // B7 (2026-12-11): the Manager runs the shop day to day,
                // kitchen included — without kitchen.* a Manager-only login
                // could not open the kitchen queue or move an order to
                // Preparing/Ready.
                "kitchen.view", "kitchen.update",
                // D-154: the Business/Store Manager manages employees
                // (create/update/activate/deactivate/remove branch
                // staff) — that needs tenants.members.manage beside
                // assignments.manage. members.manage also unlocks
                // lookup/add-member/remove-member, but owner grant and
                // owner removal stay owner-or-platform guarded in the
                // Tenant service, so a Manager cannot mint/remove an
                // owner. Existing tenants are provision-once: run
                // docs/database/sql/role-template-refresh-d154.sql
                // (owner-applied, idempotent) for their Manager role.
                "tenants.members.read", "tenants.members.manage", "tenants.settings.read",
                // Customers/Reports gate: billing.view is one leg (the
                // Manager also holds tenants.members.read). It must be
                // here for the subset rule too — the Cashier template
                // grants billing.view, so a Manager without it could not
                // assign the Cashier job (the B-05 staffing block that
                // originally removed billing.view from Cashier).
                "billing.view",
                AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);
            p.AddRoleTemplate("Cashier", "Rings up sales",
                // D-123 (B-02): orders.view joins the set — a cashier must be
                // able to open an order to take its payment.
                // D-146A: the cashier job is ring up a counter sale, take
                // payment, refund. The enforced permissions for that are
                // orders.create (POST /orders), payments.confirm (record
                // payment AND refund) and orders.view; the new-order page
                // also reads branches (store.view) and the menu
                // (catalog.view). sales.create enforced nothing, so a
                // cashier could never save the order the UI offered.
                "orders.create", "orders.view", "store.view", "catalog.view",
                // B7 (2026-12-11): tables.view — a cashier takes payment
                // for table bills, so the table floor must be visible
                // (read only; tables.manage stays with Manager/Owner).
                "tables.view",
                "products.view", "payments.confirm",
                // billing.view returns now that it is enforced (the
                // Customers/Reports gate leg a cashier passes); Manager
                // holds it too, so subset-rule staffing is not blocked
                // (the B-05 reason for its D-153 removal).
                "billing.view");
            p.AddRoleTemplate(
                "Waiter", "Serves tables and takes orders",
                // D-123 (B-02): payments.confirm joins the set — PRD §5/§8's
                // authorized waiter cash collection was impossible without it.
                // Overhaul 2026-12-10: store.view + catalog.view join for the
                // same reason — the tables page's branch/table reads enforce
                // store.view and its add-food menu read enforces catalog.view,
                // so a Waiter-only login could not use the page its
                // tables.view nav entry opens. Both are tenant-scoped reads;
                // no write permission is widened.
                "orders.view", "orders.create", "orders.update", "tables.view", "products.view",
                "store.view", "catalog.view",
                "payments.confirm");
            p.AddRoleTemplate(
                "Kitchen", "Works the kitchen queue",
                // D-146A: store.view joins — the kitchen queue is per-branch
                // and the only branch list is GET /store/branches under
                // store.view, so a kitchen-only login got a permanently
                // empty queue screen.
                // catalog.view joins for parity with branch Kitchen
                // (01 §4.15): without it a tenant-Kitchen-only login
                // cannot read the published menu its queue items come
                // from. Read-only; Owner already holds it (superset
                // invariant preserved).
                "kitchen.view", "kitchen.update", "orders.view", "products.view",
                "store.view", "catalog.view");
            // The ONE canonical "Owner" template (D-045): the full owner set — business
            // permissions, Access role/assignment management, tenant management and the
            // subscription permissions — is defined here and nowhere else. Integration
            // declares the tenant/subscription/store permissions but contributes no
            // template, so the effective template no longer depends on contribution
            // order. The store permissions joined the set in the Store round (D-048);
            // adding permissions affects future provisionings only (D-023).
            p.AddRoleTemplate(
                "Owner", "Tenant owner with full tenant management and business access",
                "products.view", "products.manage",
                AccessPermissionNames.RolesRead, AccessPermissionNames.RolesManage,
                AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage,
                AccessPermissionNames.AuditRead,
                TenantPermissionNames.Read, TenantPermissionNames.Update,
                TenantPermissionNames.SettingsRead, TenantPermissionNames.SettingsUpdate,
                TenantPermissionNames.MembersRead, TenantPermissionNames.MembersManage,
                TenantPermissionNames.AuditRead,
                "subscription.view", "subscription.manage", "subscription.payments.submit",
                "store.view", "store.manage", "branches.manage",
                "catalog.view", "catalog.manage",
                "billing.view", "payments.confirm",
                "orders.view", "orders.create", "orders.update", "orders.discount",
                // Integration lane 2026-12-10 (live-found): assignment is
                // subset-checked against the assigner's own permissions, and
                // Manager holds discounts.approve — without it here the Owner
                // could not give anyone the Manager job at all ("You can only
                // give or change permissions that you hold yourself"). The
                // Owner set must stay a superset of every stock template;
                // RoleTemplateCompositionTests pins that invariant.
                "discounts.approve",
                "tables.view", "tables.manage",
                "kitchen.view", "kitchen.update");
            // D-153 branch-scope templates: provisioned per branch as role
            // rows (ScopeType=branch). Only branch-allowable permissions;
            // Business Manager is the tenant Manager template above.
            p.AddRoleTemplateForScope("Branch Manager", "Runs one branch day to day", AccessScope.BranchType,
                "orders.view", "orders.create", "orders.update", "orders.discount",
                "payments.confirm", "tables.view", "tables.manage", "discounts.approve",
                "store.view", "branches.manage", "catalog.view", "catalog.manage",
                "kitchen.view", "kitchen.update",
                "tenants.members.read",
                AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead,
                AccessPermissionNames.AssignmentsManage);
            p.AddRoleTemplateForScope("Cashier", "Rings up sales at one branch", AccessScope.BranchType,
                "orders.create", "orders.view", "store.view", "catalog.view",
                "tables.view", "payments.confirm");
            p.AddRoleTemplateForScope("Waiter", "Serves tables at one branch", AccessScope.BranchType,
                "orders.view", "orders.create", "orders.update", "tables.view",
                "store.view", "catalog.view", "payments.confirm");
            p.AddRoleTemplateForScope("Kitchen", "Works one branch's kitchen queue", AccessScope.BranchType,
                "kitchen.view", "kitchen.update", "orders.view", "store.view", "catalog.view");
        });
        return services;
    }
}
