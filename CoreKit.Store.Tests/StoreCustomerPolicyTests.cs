using System.Text.Json;
using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Customer policies completion: CurrentVersionId publication pointer
/// (unpublish/restore/history), draft concurrency stamps, server-side
/// placeholder + bidi/zero-width guards, identical-publish no-op, audit
/// rows, tenant-only writes, multi-store isolation across states
/// S0 (nothing) → S1 (draft) → S2 (v1) → S3 (v1+newer draft) → S4 (v2)
/// → S5 (unpublished) → S6 (restored v1), DB check backstops and the
/// migration backfill shape. Same harness shape as
/// StoreStorefrontConfigTests (TestDb, D-062).
/// </summary>
public sealed class StoreCustomerPolicyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StoreCustomerPolicyTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service(IBranchAccessGuard? branchGuard = null) => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus,
        branchGuard: branchGuard);

    private IStorePublicProfile Public() => new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));
    private IStorePublishedOrderingTermsReader Reader() =>
        new StoreResolver(_db, _tenantStatus, new StoreEntitlementGate(_entitlements));

    private static readonly DateTime Instant = new(2026, 12, 21, 4, 0, 0, DateTimeKind.Utc);
    private const CustomerPolicyKind Terms = CustomerPolicyKind.OrderingTerms;
    private const CustomerPolicyKind Privacy = CustomerPolicyKind.PrivacyPolicy;

    private async Task<(Guid TenantId, string Slug)> SetupStoreAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _db.ChangeTracker.Clear();
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var slug = $"policy-store-{++_setupCount}";
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Policy Kitchen", slug));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Policy Kitchen", null, null, "+92 300 1234567", null, null, null,
            "PKR", "en-PK", true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        return (tenantId, slug);
    }

    private void SwitchTenant(Guid tenantId)
    {
        _tenant.Id = tenantId;
        _db.ChangeTracker.Clear();
    }

    private async Task<CustomerPolicyDocumentDto> DocAsync(CustomerPolicyKind kind = Terms)
    {
        var result = await Service().GetCustomerPoliciesAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return kind == Terms ? result.Value!.OrderingTerms : result.Value!.PrivacyPolicy;
    }

    private async Task SaveAndPublishAsync(string text, CustomerPolicyKind kind = Terms)
    {
        var saved = await Service().SaveCustomerPolicyDraftAsync(kind, new SaveCustomerPolicyDraftRequest(text));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        var published = await Service().PublishCustomerPolicyAsync(kind,
            new PublishCustomerPolicyRequest(saved.Value!.DraftConcurrencyStamp));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.False(published.Value!.Unchanged);
    }

    [Fact]
    public async Task Lifecycle_S0_to_S6_pointer_history_flags_and_audit()
    {
        var (tenantId, slug) = await SetupStoreAsync();
        var store = await _db.Stores.SingleAsync();

        // S0: nothing at all.
        var doc = await DocAsync();
        Assert.Null(doc.DraftContent);
        Assert.Null(doc.Published);
        Assert.Empty(doc.History);
        Assert.False(doc.HasDraftChanges);
        Assert.Equal(Guid.Empty.ToString(), doc.DraftConcurrencyStamp);
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        Assert.False((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);

        // S1: draft only — never public, hasDraftChanges true.
        var saved = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("  Terms v1. Cash on delivery.  ",
                ExpectedConcurrencyStamp: Guid.Empty.ToString()));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal("Terms v1. Cash on delivery.", saved.Value!.DraftContent); // trimmed on save
        Assert.True(saved.Value.HasDraftChanges);
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantId, store.Id));

        // S2: published v1.
        var published = await Service().PublishCustomerPolicyAsync(Terms,
            new PublishCustomerPolicyRequest(saved.Value.DraftConcurrencyStamp));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.Equal(1, published.Value!.Version);
        Assert.False(published.Value.Unchanged);
        doc = await DocAsync();
        Assert.Equal(1, doc.Published!.Version);
        Assert.False(doc.HasDraftChanges);
        Assert.Single(doc.History);
        Assert.True(doc.History[0].IsCurrent);
        Assert.Equal("Terms v1. Cash on delivery.",
            (await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant))!.Content);
        Assert.True((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);

        // S3: newer draft over live v1 — public still v1.
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Terms v2. Cash at counter."))).IsSuccess);
        doc = await DocAsync();
        Assert.True(doc.HasDraftChanges);
        Assert.Equal(1, doc.Published!.Version);
        Assert.Equal("Terms v1. Cash on delivery.",
            (await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant))!.Content);

        // S4: published v2 supersedes; history newest first.
        Assert.True((await Service().PublishCustomerPolicyAsync(Terms)).IsSuccess);
        doc = await DocAsync();
        Assert.Equal(2, doc.Published!.Version);
        Assert.Equal(new[] { 2, 1 }, doc.History.Select(h => h.Version).ToArray());
        Assert.True(doc.History[0].IsCurrent);
        Assert.False(doc.History[1].IsCurrent);
        var v1 = await Service().GetCustomerPolicyVersionAsync(Terms, 1);
        Assert.True(v1.IsSuccess, v1.Failure?.Message);
        Assert.Equal("Terms v1. Cash on delivery.", v1.Value!.Content);
        Assert.False(v1.Value.IsCurrent);

        // S5: unpublish — public/profile/reader flip off, history retained.
        var unpublished = await Service().UnpublishCustomerPolicyAsync(Terms);
        Assert.True(unpublished.IsSuccess, unpublished.Failure?.Message);
        Assert.Null(unpublished.Value!.Published);
        Assert.Equal(2, unpublished.Value.History.Count);
        Assert.All(unpublished.Value.History, h => Assert.False(h.IsCurrent));
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        Assert.False((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantId, store.Id));

        // Already unpublished: documented 409.
        var again = await Service().UnpublishCustomerPolicyAsync(Terms);
        Assert.False(again.IsSuccess);
        Assert.Equal(409, again.Failure!.HttpStatus);
        Assert.Equal("store.policy_not_published", again.Failure.Code);

        // S6: restore v1 — pointer moves, no new version minted.
        var restored = await Service().RestoreCustomerPolicyAsync(Terms, new RestoreCustomerPolicyRequest(1));
        Assert.True(restored.IsSuccess, restored.Failure?.Message);
        Assert.Equal(1, restored.Value!.Published!.Version);
        Assert.Equal(2, restored.Value.History.Count);
        Assert.Equal("Terms v1. Cash on delivery.",
            (await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant))!.Content);
        Assert.True((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);
        Assert.Equal(1, (await Reader().GetPublishedOrderingTermsAsync(tenantId, store.Id))!.Version);
        Assert.Equal(2, await _db.CustomerPolicyVersions.CountAsync());

        // Restore already-current: 200 no-op, stamp unchanged.
        var stampBefore = (await DocAsync()).DraftConcurrencyStamp;
        var noop = await Service().RestoreCustomerPolicyAsync(Terms, new RestoreCustomerPolicyRequest(1));
        Assert.True(noop.IsSuccess, noop.Failure?.Message);
        Assert.Equal(stampBefore, noop.Value!.DraftConcurrencyStamp);

        // Unknown version restore/read: 404.
        var badRestore = await Service().RestoreCustomerPolicyAsync(Terms, new RestoreCustomerPolicyRequest(99));
        Assert.Equal(404, badRestore.Failure!.HttpStatus);
        Assert.Equal("store.policy_version_not_found", badRestore.Failure.Code);
        Assert.Equal(404, (await Service().GetCustomerPolicyVersionAsync(Terms, 99)).Failure!.HttpStatus);

        // Audit rows for draft-save/publish/unpublish/restore with actor.
        var audits = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation.StartsWith("store.customer_policy_"))
            .OrderBy(x => x.OccurredAtUtc).ToListAsync();
        Assert.Contains(audits, a => a.Operation == "store.customer_policy_draft_saved");
        Assert.Equal(2, audits.Count(a => a.Operation == "store.customer_policy_published"));
        Assert.Single(audits, a => a.Operation == "store.customer_policy_unpublished");
        Assert.Single(audits, a => a.Operation == "store.customer_policy_restored");
        Assert.All(audits, a => Assert.Equal(_actor, a.ActorId));
    }

    [Fact]
    public async Task Identical_publish_is_a_noop_without_new_version()
    {
        await SetupStoreAsync();
        await SaveAndPublishAsync("Same terms.");
        var doc = await DocAsync();
        var republish = await Service().PublishCustomerPolicyAsync(Terms,
            new PublishCustomerPolicyRequest(doc.DraftConcurrencyStamp));
        Assert.True(republish.IsSuccess, republish.Failure?.Message);
        Assert.True(republish.Value!.Unchanged);
        Assert.Equal(1, republish.Value.Version);
        Assert.Equal(doc.DraftConcurrencyStamp, republish.Value.DraftConcurrencyStamp);
        Assert.Equal(1, await _db.CustomerPolicyVersions.CountAsync());
    }

    [Theory]
    [InlineData("Terms. [Add your shop name] pays cash.")]
    [InlineData("Terms for {{shop_name}}. Cash only.")]
    [InlineData("Terms }} leftover marker.")]
    public async Task Placeholder_publish_is_refused_server_side(string text)
    {
        await SetupStoreAsync();
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest(text))).IsSuccess); // draft may hold prompts
        var publish = await Service().PublishCustomerPolicyAsync(Terms);
        Assert.False(publish.IsSuccess);
        Assert.Equal(400, publish.Failure!.HttpStatus);
        Assert.Equal("store.policy_placeholder", publish.Failure.Code);
        Assert.Equal(0, await _db.CustomerPolicyVersions.CountAsync());
    }

    [Theory]
    [InlineData("Terms \u202Ereversed\u202C text.")]
    [InlineData("Terms \u2066isolated\u2069 text.")]
    [InlineData("Terms zero\u200Bwidth text.")]
    [InlineData("Terms \uFEFFbom text.")]
    [InlineData("Terms mark\u200F text.")]
    [InlineData("Terms \u061Carabic letter mark text.")]
    [InlineData("Terms word\u2060joiner text.")]
    [InlineData("Terms soft\u00ADhyphen text.")]
    public async Task Bidi_and_zero_width_drafts_are_rejected(string text)
    {
        await SetupStoreAsync();
        var saved = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest(text));
        Assert.False(saved.IsSuccess);
        Assert.Equal(400, saved.Failure!.HttpStatus);
        Assert.Equal(0, await _db.CustomerPolicies.CountAsync());
    }

[Fact]
    public async Task Corrupt_pointer_fails_closed_on_flags_public_reader_and_management()
    {
        // Review F-4: the pointer FK binds tenant only, so a corrupt /
        // direct write can point a policy at another kind's or another
        // store's version. Every read must fail closed: profile flags
        // (footer + SharePreview) false, public/reader null, management
        // published null — never "published" for a policy that 404s.
        var (tenantId, slug) = await SetupStoreAsync();
        var store = await _db.Stores.SingleAsync();
        await SaveAndPublishAsync("Terms v1.");
        await SaveAndPublishAsync("Privacy v1.", Privacy);
        Assert.True((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedOrderingTerms);
        Assert.True((await Public().GetPublicProfileAsync(slug, Instant))!.HasPublishedPrivacyPolicy);

        // Leg 1 — kind mismatch: Terms pointer -> Privacy version
        // (same tenant/store, so the tenant-only FK permits it).
        var privacyVersion = await _db.CustomerPolicyVersions.SingleAsync(x => x.Kind == Privacy);
        var termsPolicy = await _db.CustomerPolicies.SingleAsync(x => x.Kind == Terms);
        termsPolicy.CurrentVersionId = privacyVersion.Id;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var profile = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.False(profile!.HasPublishedOrderingTerms);
        Assert.True(profile.HasPublishedPrivacyPolicy); // untouched kind stays true
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantId, store.Id));
        var doc = await DocAsync();
        Assert.Null(doc.Published);
        Assert.All(doc.History, h => Assert.False(h.IsCurrent));

        // Leg 2 — policy mismatch: fabricated Terms version owned by
        // the PRIVACY policy row (same tenant/store, so every FK is
        // satisfied — the corrupt direct write the tenant-only pointer
        // FK cannot prevent), Terms pointer aimed at it. Provider-
        // portable: no FK-disable pragma, so this runs identically on
        // the CI PostgreSQL harness and local SQLite.
        var privacyPolicy = await _db.CustomerPolicies.SingleAsync(x => x.Kind == Privacy);
        var foreignVersion = new StoreCustomerPolicyVersion
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id,
            PolicyId = privacyPolicy.Id, Kind = Terms, Version = 99,
            Content = "Foreign terms.", ContentSha256 = new string('a', 64),
            PublishedAtUtc = Instant,
        };
        _db.CustomerPolicyVersions.Add(foreignVersion);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        termsPolicy = await _db.CustomerPolicies.SingleAsync(x => x.Kind == Terms);
        termsPolicy.CurrentVersionId = foreignVersion.Id;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        profile = await Public().GetPublicProfileAsync(slug, Instant);
        Assert.False(profile!.HasPublishedOrderingTerms);
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantId, store.Id));
        Assert.Null((await DocAsync()).Published);

        // Unpublish is the repair path: it clears even a corrupt
        // pointer (and the audit reason must not claim version 99).
        var unpublished = await Service().UnpublishCustomerPolicyAsync(Terms);
        Assert.True(unpublished.IsSuccess, unpublished.Failure?.Message);
        Assert.Null(unpublished.Value!.Published);
        _db.ChangeTracker.Clear();
        Assert.Null((await _db.CustomerPolicies.SingleAsync(x => x.Kind == Terms)).CurrentVersionId);
        var audit = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "store.customer_policy_unpublished")
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.DoesNotContain("99", audit.Reason ?? string.Empty);
    }

    [Fact]
    public async Task Stale_stamp_conflicts_on_draft_save_and_publish()
    {
        await SetupStoreAsync();
        // First draft with a non-empty expected stamp: someone else created it.
        var first = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Terms.", Guid.NewGuid().ToString()));
        Assert.Equal(409, first.Failure!.HttpStatus);
        Assert.Equal("store.policy_conflict", first.Failure.Code);

        var saved = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Terms v1.", Guid.Empty.ToString()));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        var stamp1 = saved.Value!.DraftConcurrencyStamp;

        // Another manager saves; the first manager's stamp is now stale.
        var saved2 = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Terms v2.", stamp1));
        Assert.True(saved2.IsSuccess, saved2.Failure?.Message);

        var staleSave = await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Overwrite.", stamp1));
        Assert.Equal(409, staleSave.Failure!.HttpStatus);
        Assert.Equal("store.policy_conflict", staleSave.Failure.Code);

        var stalePublish = await Service().PublishCustomerPolicyAsync(Terms,
            new PublishCustomerPolicyRequest(stamp1));
        Assert.Equal(409, stalePublish.Failure!.HttpStatus);
        Assert.Equal("store.policy_conflict", stalePublish.Failure.Code);
        Assert.Equal(0, await _db.CustomerPolicyVersions.CountAsync());

        // Current stamp publishes the second manager's text.
        var publish = await Service().PublishCustomerPolicyAsync(Terms,
            new PublishCustomerPolicyRequest(saved2.Value!.DraftConcurrencyStamp));
        Assert.True(publish.IsSuccess, publish.Failure?.Message);
        Assert.Equal("Terms v2.", publish.Value!.Content);
    }

    [Fact]
    public async Task Two_stores_are_isolated_in_every_state()
    {
        var (tenantA, slugA) = await SetupStoreAsync();
        await SaveAndPublishAsync("A terms v1.");
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(Privacy,
            new SaveCustomerPolicyDraftRequest("A privacy draft secret."))).IsSuccess);

        var (tenantB, slugB) = await SetupStoreAsync();
        // B: draft only. B's management/public/reader never see A's text.
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("B draft secret."))).IsSuccess);
        var docB = await DocAsync();
        Assert.Equal("B draft secret.", docB.DraftContent);
        Assert.Null(docB.Published);
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slugB, Terms, Instant));
        Assert.Equal("A terms v1.",
            (await Public().GetPublishedCustomerPolicyAsync(slugA, Terms, Instant))!.Content);
        // B cannot read A's historical version (B has none) nor A's privacy draft.
        Assert.Equal(404, (await Service().GetCustomerPolicyVersionAsync(Terms, 1)).Failure!.HttpStatus);
        Assert.Null((await DocAsync(Privacy)).DraftContent);

        // B publishes its own v1; each store keeps its own.
        Assert.True((await Service().PublishCustomerPolicyAsync(Terms)).IsSuccess);
        Assert.Equal("B draft secret.",
            (await Public().GetPublishedCustomerPolicyAsync(slugB, Terms, Instant))!.Content);
        Assert.Equal("A terms v1.",
            (await Public().GetPublishedCustomerPolicyAsync(slugA, Terms, Instant))!.Content);

        // Trusted reader: cross-tenant/store pairs answer null.
        SwitchTenant(tenantA);
        var storeA = await _db.Stores.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantA);
        var storeB = await _db.Stores.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantB);
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantB, storeA.Id));
        Assert.Null(await Reader().GetPublishedOrderingTermsAsync(tenantA, storeB.Id));
        Assert.Equal("A terms v1.",
            (await Reader().GetPublishedOrderingTermsAsync(tenantA, storeA.Id))!.Content);
    }

    private sealed class BranchOnlyGuard : IBranchAccessGuard
    {
        public Task<bool> HasPermissionForBranchAsync(Guid branchId, string permission,
            bool fresh = false, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasTenantPermissionAsync(string permission,
            bool fresh = false, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(string permission,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>?>(new[] { Guid.NewGuid() });
    }

    [Fact]
    public async Task Branch_only_holder_is_denied_every_policy_operation()
    {
        await SetupStoreAsync();
        await SaveAndPublishAsync("Terms v1.");
        var service = Service(new BranchOnlyGuard());
        Assert.Equal(403, (await service.GetCustomerPoliciesAsync()).Failure!.HttpStatus);
        Assert.Equal(403, (await service.SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Hijack."))).Failure!.HttpStatus);
        Assert.Equal(403, (await service.PublishCustomerPolicyAsync(Terms)).Failure!.HttpStatus);
        Assert.Equal(403, (await service.UnpublishCustomerPolicyAsync(Terms)).Failure!.HttpStatus);
        Assert.Equal(403, (await service.RestoreCustomerPolicyAsync(Terms,
            new RestoreCustomerPolicyRequest(1))).Failure!.HttpStatus);
        Assert.Equal(403, (await service.GetCustomerPolicyVersionAsync(Terms, 1)).Failure!.HttpStatus);
    }

    [Fact]
    public async Task Db_checks_reject_bad_hash_and_non_positive_version()
    {
        var (tenantId, _) = await SetupStoreAsync();
        await SaveAndPublishAsync("Terms v1.");
        var policy = await _db.CustomerPolicies.SingleAsync();
        var store = await _db.Stores.SingleAsync();

        StoreCustomerPolicyVersion Bad(string hash, int version) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, PolicyId = policy.Id,
            Kind = Terms, Version = version, Content = "Bad.", ContentSha256 = hash,
            PublishedAtUtc = Instant,
        };

        _db.CustomerPolicyVersions.Add(Bad(new string('z', 64), 2)); // 64 chars, not hex
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        _db.CustomerPolicyVersions.Add(Bad(new string('A', 64), 2)); // uppercase hex
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        _db.CustomerPolicyVersions.Add(Bad(new string('a', 64), 0)); // version not > 0
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Migration_backfill_points_at_latest_legacy_version()
    {
        // The migration file carries the backfill UPDATE (PostgreSQL);
        // the same statement shape against legacy-shaped rows (versions
        // present, pointer null) must point at the latest version.
        var migration = FindMigrationFile();
        var sql = await File.ReadAllTextAsync(migration);
        Assert.Contains("SET \"\"CurrentVersionId\"\"", sql, StringComparison.Ordinal);
        Assert.Contains("MAX(v2.\"\"Version\"\")", sql, StringComparison.Ordinal);

        var (tenantId, slug) = await SetupStoreAsync();
        await SaveAndPublishAsync("Legacy v1.");
        Assert.True((await Service().SaveCustomerPolicyDraftAsync(Terms,
            new SaveCustomerPolicyDraftRequest("Legacy v2."))).IsSuccess);
        Assert.True((await Service().PublishCustomerPolicyAsync(Terms)).IsSuccess);

        // Simulate pre-pointer data, then run the backfill logic.
        // Schema-qualified on PostgreSQL (the CI harness, where the
        // tables live in the store schema exactly as the migration
        // writes them); SQLite has no schemas.
        var schema = _testDb.IsPostgres ? "store." : string.Empty;
        await _db.Database.ExecuteSqlRawAsync(
            $"UPDATE {schema}\"STO_CustomerPolicies\" SET \"CurrentVersionId\" = NULL");
        _db.ChangeTracker.Clear();
        Assert.Null(await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant));
        await _db.Database.ExecuteSqlRawAsync($@"
            UPDATE {schema}""STO_CustomerPolicies"" AS p
            SET ""CurrentVersionId"" = v.""Id""
            FROM {schema}""STO_CustomerPolicyVersions"" AS v
            WHERE v.""PolicyId"" = p.""Id""
              AND v.""Version"" = (
                  SELECT MAX(v2.""Version"")
                  FROM {schema}""STO_CustomerPolicyVersions"" AS v2
                  WHERE v2.""PolicyId"" = p.""Id"")");
        _db.ChangeTracker.Clear();
        Assert.Equal("Legacy v2.",
            (await Public().GetPublishedCustomerPolicyAsync(slug, Terms, Instant))!.Content);
        _ = tenantId;
    }

    private static string FindMigrationFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName,
                "CoreKit.Store", "Persistence", "Migrations");
            if (Directory.Exists(candidate))
            {
                var file = Directory.EnumerateFiles(candidate,
                    "*_AddCustomerPolicyCurrentVersionPointer.cs").FirstOrDefault();
                if (file is not null) return file;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Migration file not found above the test output directory.");
    }

    [Fact]
    public async Task Parallel_publish_with_same_stamp_one_wins_one_conflicts()
    {
        // Two contexts over one file database (SQLite writer arbitration;
        // PostgreSQL serializes on the advisory lock instead).
        var path = Path.Combine(Path.GetTempPath(), $"policy-parallel-{Guid.NewGuid():N}.db");
        try
        {
            StoreService BuildService(StoreDbContext db, TestTenant tenant) => new(
                db, tenant, new TestHttpContextAccessor(_actor), _time,
                new FakeTenantIdLookup(_knownTenants),
                new FakeStorePermissionChecker(allowAll: true),
                new StoreEntitlementGate(_entitlements), _tenantStatus);

            SqliteConnection OpenConnection()
            {
                var connection = new SqliteConnection($"Data Source={path};Cache=Shared");
                connection.Open();
                using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA busy_timeout=10000; PRAGMA journal_mode=WAL;";
                pragma.ExecuteNonQuery();
                return connection;
            }

            var tenantId = Guid.NewGuid();
            _knownTenants.Add(tenantId);
            _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
            string stamp;
            using (var setupConnection = OpenConnection())
            {
                var tenant = new TestTenant { Id = tenantId };
                await using var db = new StoreDbContext(
                    new DbContextOptionsBuilder<StoreDbContext>().UseSqlite(setupConnection).Options, tenant);
                await db.Database.EnsureCreatedAsync();
                var service = BuildService(db, tenant);
                var created = await service.CreateStoreAsync(
                    new CreateStoreRequest("Parallel Kitchen", "parallel-kitchen"));
                Assert.True(created.IsSuccess, created.Failure?.Message);
                var profile = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
                    "Parallel Kitchen", null, null, "+92 300 1234567", null, null, null,
                    "PKR", "en-PK", true, StoreBusinessType.Restaurant));
                Assert.True(profile.IsSuccess, profile.Failure?.Message);
                var activated = await service.ActivateAsync(new ChangeStoreStatusRequest());
                Assert.True(activated.IsSuccess, activated.Failure?.Message);
                var saved = await service.SaveCustomerPolicyDraftAsync(Terms,
                    new SaveCustomerPolicyDraftRequest("Parallel terms."));
                Assert.True(saved.IsSuccess, saved.Failure?.Message);
                stamp = saved.Value!.DraftConcurrencyStamp;
            }

            async Task<StoreResult<PublishCustomerPolicyResultDto>> PublishAsync()
            {
                using var connection = OpenConnection();
                var tenant = new TestTenant { Id = tenantId };
                await using var db = new StoreDbContext(
                    new DbContextOptionsBuilder<StoreDbContext>().UseSqlite(connection).Options, tenant);
                return await BuildService(db, tenant).PublishCustomerPolicyAsync(Terms,
                    new PublishCustomerPolicyRequest(stamp));
            }

            var results = await Task.WhenAll(Task.Run(PublishAsync), Task.Run(PublishAsync));
            Assert.Single(results, r => r.IsSuccess);
            var loser = Assert.Single(results, r => !r.IsSuccess);
            Assert.Equal(409, loser.Failure!.HttpStatus);
            Assert.Equal("store.policy_conflict", loser.Failure.Code);

            using var verifyConnection = OpenConnection();
            var verifyTenant = new TestTenant { Id = tenantId };
            await using var verifyDb = new StoreDbContext(
                new DbContextOptionsBuilder<StoreDbContext>().UseSqlite(verifyConnection).Options, verifyTenant);
            Assert.Equal(1, await verifyDb.CustomerPolicyVersions.CountAsync());
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Management_json_shape_and_public_dto_has_no_version_id()
    {
        await SetupStoreAsync();
        await SaveAndPublishAsync("Terms v1.");
        var doc = await DocAsync();
        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        foreach (var field in new[]
        {
            "kind", "draftContent", "draftUpdatedAtUtc", "published",
            "draftConcurrencyStamp", "hasDraftChanges", "history",
        })
            Assert.True(root.TryGetProperty(field, out _), $"missing {field} in {json}");
        var published = root.GetProperty("published");
        foreach (var field in new[] { "version", "content", "contentSha256", "publishedAtUtc" })
            Assert.True(published.TryGetProperty(field, out _), $"missing published.{field}");
        Assert.False(published.TryGetProperty("versionId", out _));
        var history = root.GetProperty("history")[0];
        foreach (var field in new[] { "version", "contentSha256", "publishedAtUtc", "isCurrent" })
            Assert.True(history.TryGetProperty(field, out _), $"missing history.{field}");

        Assert.Null(typeof(PublicCustomerPolicyDto).GetProperty("VersionId"));
    }
}
