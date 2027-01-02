using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Validation;
using CoreKit.Subscription.Contracts;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CoreKit.Store.Services;

public static class StoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Store module FIRST-CLASS (D-048): the Web host's composition root
    /// calls this directly, the same way it registers Identity, Tenant and Access —
    /// Store is deliberately NOT registered from inside Integration (the shape
    /// Subscription grew into and the Full-App Review flagged). Integration contributes
    /// only the permission bridge, the catalog declarations and the endpoint mapping.
    /// </summary>
    public static IServiceCollection AddStore(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default is required for the Store module.");
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        // Stable table-QR derivation key (2027-01-02), the DeliveryOptions
        // pattern: bound here from "Store:TableQr". Deliberately NO
        // ValidateOnStart — a missing/short key fails closed at
        // issue/reprint/replace time (503 store.qr_key_not_configured),
        // never at startup, and legacy QR validation needs no key.
        services.AddOptions<TableQrOptions>()
            .Bind(configuration.GetSection(TableQrOptions.SectionName));
        var pooledConnection = ApplyDatabaseOptions(connection, configuration, out var retryOnFailure, out var maxRetryAttempts);
        services.AddDbContext<StoreDbContext>(options => options.UseNpgsql(pooledConnection, npgsql =>
        {
            npgsql.MigrationsHistoryTable(StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema);
            if (retryOnFailure)
                npgsql.EnableRetryOnFailure(maxRetryCount: maxRetryAttempts, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        // Request-shape validators (FluentValidation Stage 4), executed at the
        // service boundary by StoreService — mirroring Identity's registration.
        services.AddValidatorsFromAssemblyContaining<CreateStoreRequestValidator>();
        services.AddScoped<StoreService>();
        services.AddScoped<IStoreService>(sp => sp.GetRequiredService<StoreService>());
        services.AddScoped<IStoreBrandingMediaReferences>(sp => sp.GetRequiredService<StoreService>());
        services.AddScoped<CoreKit.Store.Contracts.ITenantDataPurge>(sp => sp.GetRequiredService<StoreService>());
        services.AddScoped<StoreResolver>();
        services.AddScoped<StoreBranchFactsReader>();
        services.AddScoped<IStoreBranchFactsReader>(sp => sp.GetRequiredService<StoreBranchFactsReader>());
        services.AddScoped<IStoreBranchScopeReader>(sp => sp.GetRequiredService<StoreBranchFactsReader>());
        // Business tab unified activity: trusted shop-activity feed read.
        services.AddScoped<IStoreActivityReader, StoreActivityReader>();
        services.AddScoped<IStoreResolver>(sp => sp.GetRequiredService<StoreResolver>());
        services.AddScoped<IBranchResolver>(sp => sp.GetRequiredService<StoreResolver>());
        // Public-ordering program: the branch-table name read Orders
        // composes the dine-in WhatsApp handoff from — its own scoped
        // interface, like the resolvers beside it.
        services.AddScoped<IBranchTableResolver>(sp => sp.GetRequiredService<StoreResolver>());
        services.AddScoped<IStoreAvailability>(sp => sp.GetRequiredService<StoreResolver>());
        // D-118: the ordering-settings read port Orders prices placements
        // with — its own scoped interface, like the resolvers beside it.
        services.AddScoped<IBranchOrderingSettingsReader>(sp => sp.GetRequiredService<StoreResolver>());
        // ST-08: registered as its OWN scoped interface so an anonymous handler
        // can be handed only this surface — never the cross-tenant id-based
        // resolvers beside it (STR-SEC-017).
        services.AddScoped<ITableContextResolver>(sp => sp.GetRequiredService<StoreResolver>());
        // A-02: the same discipline for store/branch QR resolution — its
        // own scoped interface, the only Store surface the anonymous
        // resolve handler may be handed.
        services.AddScoped<IStoreQrResolver>(sp => sp.GetRequiredService<StoreResolver>());
        // ST-09: the same discipline for the public profile — its own scoped
        // interface, the only Store surface an anonymous storefront handler
        // may be handed (its inputs are the public slug/code, its outputs are
        // the §D.10 allow-listed DTOs).
        services.AddScoped<IStorePublicProfile>(sp => sp.GetRequiredService<StoreResolver>());
        services.AddScoped<IStorePublishedOrderingTermsReader>(sp => sp.GetRequiredService<StoreResolver>());
        // Catalog Phase 4: the composition lookup beside the public profile —
        // same visibility gate, internal identities for trusted composition
        // code (never projected into an anonymous response).
        services.AddScoped<IStorePublicLookup>(sp => sp.GetRequiredService<StoreResolver>());
        // A5b: custom-domain resolution — its own scoped interface, the
        // only Store surface the anonymous resolve handler may be handed;
        // and the platform oversight reader, composed by the platform
        // support surface.
        services.AddScoped<IStoreDomainResolver>(sp => sp.GetRequiredService<StoreResolver>());
        services.AddScoped<IPlatformStoreDomainReader>(sp => sp.GetRequiredService<StoreResolver>());
        services.AddScoped<IStoreUsageReader>(sp => sp.GetRequiredService<StoreResolver>());
        // OB-01: onboarding readiness composition reads store/branch
        // completeness through its own narrow interface, like the
        // resolvers beside it.
        services.AddScoped<IStoreReadinessReader>(sp => sp.GetRequiredService<StoreResolver>());
        // A5b: the DNS TXT port for domain verification — a singleton
        // (the DnsClient LookupClient is thread-safe and stateless);
        // tests and alternate hosts may replace it with a scripted
        // resolver (TryAdd, so a prior registration wins).
        services.TryAddSingleton<IDomainTxtResolver, DnsTxtResolver>();
        // D-101 entitlement generations: SINGLETON on purpose — the counters are
        // the freshness state every scoped gate instance reads and the one
        // IEntitlementChangeNotifier Subscription signals after a committed
        // entitlement change, so both sides must see the same instance. The
        // concrete registration lets the gate inject the tracker directly; the
        // interface registration is the same instance for SubscriptionService.
        services.AddSingleton<EntitlementGenerationTracker>();
        services.AddSingleton<IEntitlementChangeNotifier>(
            sp => sp.GetRequiredService<EntitlementGenerationTracker>());
        // ST-02 entitlement gate: SCOPED on purpose — its field-level cache is the
        // request-scoped memoisation STR-NFR-003 permits, so the lifetime is part of
        // the contract. Its ISubscriptionEntitlementReader dependency is optional:
        // unwired, the gate fails closed (limit 0) rather than failing composition.
        services.AddScoped<StoreEntitlementGate>();
        services.AddScoped<IStoreEmployeeLimitReader>(sp => sp.GetRequiredService<StoreEntitlementGate>());
        return services;
    }
    /// <summary>FA-DB-08: honours the shared "Database" options
    /// (MaxPoolSize / CommandTimeoutSeconds / EnableRetryOnFailure) like
    /// Identity/Tenant/Access always did — previously this context ignored
    /// them and, with a differently-shaped connection string, opened its
    /// own uncapped Npgsql pool. The rule is identical in all ten
    /// contexts (explicit config wins, explicit non-default connection
    /// string pool kept, otherwise cap 50 = half of PostgreSQL's default
    /// max_connections, reserving the rest for backup/monitoring/admin),
    /// so all ten share ONE bounded pool.</summary>
    internal static string ApplyDatabaseOptions(string connection, IConfiguration configuration, out bool retry, out int retryAttempts)
    {
        // Single-owner decision: CoreKit.Shared.DatabasePoolPolicy.
        var section = configuration.GetSection(CoreKit.Shared.DatabaseOptions.SectionName);
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        // Refuse Pooling=false / Multiplexing=true / unlimited timeouts
        // smuggled in the connection string (DB lifecycle audit A-2/C-2).
        CoreKit.Shared.DatabasePoolPolicy.ValidateConnectionStringParameters(
            builder.Pooling, builder.Multiplexing, builder.Timeout, builder.CommandTimeout);
        var (pool, timeout, retryOnFailure, attempts) = CoreKit.Shared.DatabasePoolPolicy.Resolve(
            CoreKit.Shared.DatabasePoolPolicy.FromValues(
                section.GetValue<int?>("MaxPoolSize"),
                section.GetValue<int?>("CommandTimeoutSeconds"),
                section.GetValue<bool>("EnableRetryOnFailure"),
                section.GetValue<int?>("MaxRetryAttempts")),
            builder.MaxPoolSize);
        builder.MaxPoolSize = pool;
        if (timeout is > 0) builder.CommandTimeout = timeout.Value;
        retry = retryOnFailure;
        retryAttempts = attempts;
        return builder.ConnectionString;
    }

}
